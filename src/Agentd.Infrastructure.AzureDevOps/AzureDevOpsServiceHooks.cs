using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using static Agentd.Infrastructure.AzureDevOps.AdoHttp;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>
/// Web hook subscriptions (<c>_apis/hooks/subscriptions</c>, REST 7.1). The sign-in needs "Edit subscriptions" on the project
/// (Project Administrators have it). Only agentd's own subscriptions are touched: user name <see cref="UserName"/> posting to
/// <see cref="ServiceHookEvents.Path"/>, whatever the address, so a new address replaces the old one's.
/// </summary>
public sealed class AzureDevOpsServiceHooks(HttpClient http) : IServiceHookSubscriptions
{
    /// <summary>The user name the hooks send; only the password is checked.</summary>
    public const string UserName = "agentd";

    public async Task<int> ReplaceAsync(WorkItemScope project, Uri url, string secret, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(url);
        ArgumentNullException.ThrowIfNull(eventTypes);
        var org = Esc(project.Organization);
        var projectId = (await GetAsync(http, $"{org}/_apis/projects/{Esc(project.Project)}?api-version={ApiVersion}", cancellationToken).ConfigureAwait(false))?["id"]?.GetValue<string>()
            ?? throw new AdoException($"Azure DevOps has no project {project.Project} in {project.Organization}.", 404);

        var existing = await GetAsync(http, $"{org}/_apis/hooks/subscriptions?consumerId=webHooks&api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
        foreach (var old in (existing?["value"]?.AsArray() ?? []).Select(s => s!).Where(s => Mine(s, projectId)))
        {
            using var deleted = await http.DeleteAsync(new Uri($"{org}/_apis/hooks/subscriptions/{Esc(old["id"]!.GetValue<string>())}?api-version={ApiVersion}", UriKind.Relative), cancellationToken).ConfigureAwait(false);
            if (!deleted.IsSuccessStatusCode && deleted.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                throw new AdoException($"Azure DevOps refused to remove an old service hook in {project.Project} ({(int)deleted.StatusCode}).", (int)deleted.StatusCode);
            }
        }

        foreach (var eventType in eventTypes)
        {
            var body = new JsonObject
            {
                ["publisherId"] = "tfs",
                ["eventType"] = eventType,
                ["consumerId"] = "webHooks",
                ["consumerActionId"] = "httpRequest",
                ["publisherInputs"] = new JsonObject { ["projectId"] = projectId },
                ["consumerInputs"] = new JsonObject
                {
                    ["url"] = url.AbsoluteUri,
                    ["basicAuthUsername"] = UserName,
                    ["basicAuthPassword"] = secret,
                    ["resourceDetailsToSend"] = "minimal",
                    ["messagesToSend"] = "none",
                    ["detailedMessagesToSend"] = "none",
                },
            };
            await SendAsync(http, HttpMethod.Post, $"{org}/_apis/hooks/subscriptions?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
        }

        return eventTypes.Count;
    }

    private static bool Mine(JsonNode subscription, string projectId) =>
        string.Equals(subscription["publisherInputs"]?["projectId"]?.GetValue<string>(), projectId, StringComparison.OrdinalIgnoreCase)
        && string.Equals(subscription["consumerInputs"]?["basicAuthUsername"]?.GetValue<string>(), UserName, StringComparison.Ordinal)
        && Uri.TryCreate(subscription["consumerInputs"]?["url"]?.GetValue<string>(), UriKind.Absolute, out var url)
        && string.Equals(url.AbsolutePath, ServiceHookEvents.Path, StringComparison.OrdinalIgnoreCase);
}
