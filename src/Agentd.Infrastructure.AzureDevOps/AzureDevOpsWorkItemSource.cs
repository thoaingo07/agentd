using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using Microsoft.Extensions.Options;
using static Agentd.Infrastructure.AzureDevOps.AdoHttp;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>
/// Work items via the Azure DevOps REST API (7.1), in the organization each call names (null: the configured one); the auth
/// handler signs in as that organization.
/// </summary>
public sealed class AzureDevOpsWorkItemSource(HttpClient http, IOptions<AzureDevOpsOptions> options) : IWorkItemSource
{
    private const int BatchSize = 200;
    private const int MaxProjects = 2000;
    private const string JsonPatch = "application/json-patch+json";

    /// <summary>Each work item's project (the comments API needs it), learned when it's read: (organization, id) → project.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, int), string> s_projects = new();

    public IReadOnlyList<WorkItemScope> Scopes
    {
        get
        {
            var o = options.Value;
            var scopes = new List<WorkItemScope>();
            if (!string.IsNullOrWhiteSpace(o.Organization) && !string.IsNullOrWhiteSpace(o.Project))
            {
                scopes.Add(new(o.Organization.Trim(), o.Project.Trim()));
            }

            foreach (var (organization, own) in o.Organizations.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                scopes.AddRange(own.Projects.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new WorkItemScope(organization.Trim(), p.Trim())));
            }

            return [.. scopes.DistinctBy(s => (s.Organization.ToUpperInvariant(), s.Project.ToUpperInvariant()))];
        }
    }

    private string Org(string? organization) => Esc(string.IsNullOrWhiteSpace(organization) ? options.Value.Organization : organization.Trim());

    public async Task<IReadOnlyList<WorkItemRef>> QueryTaggedAsync(WorkItemScope scope, string tag, string excludeTag, IReadOnlyList<string> states, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(states);
        var org = Org(scope.Organization);
        var wiql = new JsonObject { ["query"] = BuildWiql(tag, excludeTag, states) };
        var result = await SendAsync(http, HttpMethod.Post, $"{org}/{Esc(scope.Project)}/_apis/wit/wiql?api-version={ApiVersion}", wiql, "application/json", cancellationToken).ConfigureAwait(false);
        var ids = result?["workItems"]?.AsArray().Select(w => w!["id"]!.GetValue<int>()).ToList() ?? [];

        var refs = new List<WorkItemRef>(ids.Count);
        foreach (var chunk in ids.Chunk(BatchSize))
        {
            var batch = new JsonObject
            {
                ["ids"] = new JsonArray(chunk.Select(i => (JsonNode)i).ToArray()),
                ["fields"] = new JsonArray("System.Id", "System.Rev"),
            };
            var items = await SendAsync(http, HttpMethod.Post, $"{org}/_apis/wit/workitemsbatch?api-version={ApiVersion}", batch, "application/json", cancellationToken).ConfigureAwait(false);
            refs.AddRange(items?["value"]?.AsArray().Select(w => new WorkItemRef(w!["id"]!.GetValue<int>(), w["rev"]!.GetValue<int>())) ?? []);
        }

        return refs;
    }

    public async Task<WorkItemDetails?> GetAsync(string? organization, int id, CancellationToken cancellationToken)
    {
        var org = Org(organization);
        var item = await AdoHttp.GetAsync(http, $"{org}/_apis/wit/workitems/{id}?$expand=all&api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        var fields = item["fields"]!;
        var project = Str(fields, "System.TeamProject") ?? options.Value.Project;
        Remember(org, id, project);
        var comments = await AdoHttp.GetAsync(http, $"{org}/{Esc(project)}/_apis/wit/workItems/{id}/comments?api-version={CommentsApiVersion}", cancellationToken).ConfigureAwait(false);

        return new WorkItemDetails(
            id,
            item["rev"]!.GetValue<int>(),
            Str(fields, "System.Title") ?? string.Empty,
            Str(fields, "System.State") ?? string.Empty,
            Str(fields, "System.AreaPath") ?? string.Empty,
            SplitTags(Str(fields, "System.Tags")),
            HtmlText.ToText(Str(fields, "System.Description")),
            HtmlText.ToText(Str(fields, "Microsoft.VSTS.Common.AcceptanceCriteria")),
            HtmlText.ToText(Str(fields, "Microsoft.VSTS.TCM.ReproSteps")),
            comments?["comments"]?.AsArray()
                .Select(c => new WorkItemComment(
                    c!["createdBy"]?["displayName"]?.GetValue<string>() ?? "unknown",
                    DateTimeOffset.Parse(c["createdDate"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                    HtmlText.ToText(c["text"]?.GetValue<string>()) ?? string.Empty))
                .ToList() ?? [],
            item["_links"]?["html"]?["href"]?.GetValue<string>() is { } href ? new Uri(href) : null,
            Guid.TryParse(fields["System.AssignedTo"]?["id"]?.GetValue<string>(), out var assignee) ? assignee : null,
            fields["System.AssignedTo"]?["displayName"]?.GetValue<string>(),
            Str(fields, "System.WorkItemType"),
            fields["System.Parent"] is JsonValue parent && parent.TryGetValue<int>(out var parentId) ? parentId : null,
            project);
    }

    /// <summary>The work item's project: remembered from a read, else asked for (the comments API needs it).</summary>
    private async Task<string> ProjectAsync(string org, int id, CancellationToken ct)
    {
        if (s_projects.TryGetValue((org.ToUpperInvariant(), id), out var known))
        {
            return known;
        }

        var item = await AdoHttp.GetAsync(http, $"{org}/_apis/wit/workitems/{id}?fields=System.TeamProject&api-version={ApiVersion}", ct).ConfigureAwait(false);
        var project = item?["fields"] is { } fields ? Str(fields, "System.TeamProject") : null;
        project ??= options.Value.Project;
        Remember(org, id, project);
        return project;
    }

    private static void Remember(string org, int id, string project)
    {
        if (s_projects.Count >= MaxProjects)
        {
            s_projects.Clear();
        }

        s_projects[(org.ToUpperInvariant(), id)] = project;
    }

    public async Task<CreatedWorkItem> CreateAsync(NewWorkItem item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var patch = new JsonArray();
        void Field(string name, JsonNode? value)
        {
            if (value is not null)
            {
                patch.Add(new JsonObject { ["op"] = "add", ["path"] = "/fields/" + name, ["value"] = value });
            }
        }

        Field("System.Title", item.Title);
        Field("System.Description", HtmlText.FromText(item.Description));
        if (item.Type == "Bug")
        {
            Field("Microsoft.VSTS.TCM.ReproSteps", HtmlText.FromText(item.Description));   // what a Bug's form shows
        }

        Field("Microsoft.VSTS.Common.AcceptanceCriteria", HtmlText.FromText(item.AcceptanceCriteria));
        Field("System.Tags", item.Tags.Count > 0 ? string.Join("; ", item.Tags) : null);
        Field("System.AreaPath", item.AreaPath);
        if (item.Estimate is { } estimate)
        {
            if (item.Type == "Task")
            {
                Field("Microsoft.VSTS.Scheduling.OriginalEstimate", estimate);
                Field("Microsoft.VSTS.Scheduling.RemainingWork", estimate);
            }
            else
            {
                Field("Microsoft.VSTS.Scheduling.StoryPoints", estimate);
            }
        }

        if (item.ParentId is { } parent)
        {
            patch.Add(new JsonObject
            {
                ["op"] = "add",
                ["path"] = "/relations/-",
                ["value"] = new JsonObject { ["rel"] = "System.LinkTypes.Hierarchy-Reverse", ["url"] = new Uri(http.BaseAddress!, $"{Org(item.Organization)}/_apis/wit/workItems/{parent}").ToString() },
            });
        }

        var project = Esc(string.IsNullOrWhiteSpace(item.Project) ? options.Value.Project : item.Project.Trim());
        var created = await SendAsync(http, HttpMethod.Post, $"{Org(item.Organization)}/{project}/_apis/wit/workitems/${Uri.EscapeDataString(item.Type)}?api-version={ApiVersion}", patch, JsonPatch, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Azure DevOps returned no work item.");
        var html = created["_links"]?["html"]?["href"]?.GetValue<string>();
        return new CreatedWorkItem(created["id"]!.GetValue<int>(), html is null ? null : new Uri(html));
    }

    public async Task<bool> TryClaimAsync(string? organization, int id, int rev, string claimTag, CancellationToken cancellationToken)
    {
        var current = await GetAsync(organization, id, cancellationToken).ConfigureAwait(false);
        if (current is null || current.Rev != rev)
        {
            return false;
        }

        var tags = current.Tags.Contains(claimTag, StringComparer.OrdinalIgnoreCase) ? current.Tags : [.. current.Tags, claimTag];
        var patch = new JsonArray(
            new JsonObject { ["op"] = "test", ["path"] = "/rev", ["value"] = rev },
            new JsonObject { ["op"] = "add", ["path"] = "/fields/System.Tags", ["value"] = string.Join("; ", tags) });

        var (status, body) = await SendRawAsync(http, HttpMethod.Patch, $"{Org(organization)}/_apis/wit/workitems/{id}?api-version={ApiVersion}", patch, JsonPatch, cancellationToken).ConfigureAwait(false);
        if ((int)status is >= 200 and < 300)
        {
            return true;
        }

        // A failed /rev test (someone changed the item meanwhile) is a lost race, not an error.
        if (status is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed
            || (status == HttpStatusCode.BadRequest && body.Contains("test", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        throw new AdoException($"Claiming work item {id} failed with {(int)status}.", (int)status);
    }

    public async Task AddCommentAsync(string? organization, int id, string text, CancellationToken cancellationToken)
    {
        var org = Org(organization);
        var project = await ProjectAsync(org, id, cancellationToken).ConfigureAwait(false);
        var body = new JsonObject { ["text"] = WebUtility.HtmlEncode(text) };
        await SendAsync(http, HttpMethod.Post, $"{org}/{Esc(project)}/_apis/wit/workItems/{id}/comments?api-version={CommentsApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
    }

    internal static string BuildWiql(string tag, string excludeTag, IReadOnlyList<string> states)
    {
        static string Q(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
        var stateList = string.Join(", ", states.Select(Q));
        return "SELECT [System.Id] FROM WorkItems WHERE [System.TeamProject] = @project"
            + $" AND [System.Tags] CONTAINS {Q(tag)}"
            + $" AND NOT [System.Tags] CONTAINS {Q(excludeTag)}"
            + (states.Count > 0 ? $" AND [System.State] IN ({stateList})" : string.Empty)
            + " ORDER BY [System.ChangedDate] ASC";
    }

    private static string? Str(JsonNode fields, string name) => fields[name]?.GetValue<string>();

    private static List<string> SplitTags(string? tags) =>
        tags?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];
}
