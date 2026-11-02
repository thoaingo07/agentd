using System.Globalization;
using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using static Agentd.Infrastructure.AzureDevOps.AdoHttp;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>Pull requests on the repository's own organization/project (any registered repo).</summary>
public sealed class AzureDevOpsPullRequests(HttpClient http) : IPullRequestService
{
    private const int MaxDescriptionLength = 4000;

    public async Task<PullRequestRef?> FindOpenAsync(Repository repository, BranchName source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var url = $"{Base(repository)}/pullrequests?searchCriteria.sourceRefName={Esc("refs/heads/" + source.Value)}&searchCriteria.status=active&api-version={ApiVersion}";
        var result = await AdoHttp.GetAsync(http, url, cancellationToken).ConfigureAwait(false);
        var first = result?["value"]?.AsArray().FirstOrDefault();
        return first is null ? null : Ref(repository, first["pullRequestId"]!.GetValue<int>());
    }

    public async Task<PullRequestRef> CreateAsync(Repository repository, BranchName source, string target, string title, string description, WorkItemId workItem, bool draft, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(description);
        var body = new JsonObject
        {
            ["sourceRefName"] = "refs/heads/" + source.Value,
            ["targetRefName"] = "refs/heads/" + target,
            ["title"] = title,
            ["description"] = description.Length > MaxDescriptionLength ? description[..MaxDescriptionLength] : description,
            ["workItemRefs"] = new JsonArray(new JsonObject { ["id"] = workItem.Value.ToString(CultureInfo.InvariantCulture) }),
            ["isDraft"] = draft,
        };
        var created = await SendAsync(http, HttpMethod.Post, $"{Base(repository)}/pullrequests?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false)
            ?? throw new AdoException("Creating the pull request returned no body.");
        return Ref(repository, created["pullRequestId"]!.GetValue<int>());
    }

    public async Task PublishDraftAsync(Repository repository, int pullRequestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await SendAsync(http, HttpMethod.Patch, $"{Base(repository)}/pullrequests/{pullRequestId}?api-version={ApiVersion}", new JsonObject { ["isDraft"] = false }, "application/json", cancellationToken).ConfigureAwait(false);
    }

    public async Task<PullRequestStatus> GetStatusAsync(Repository repository, int pullRequestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var pr = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}?api-version={ApiVersion}", cancellationToken).ConfigureAwait(false)
            ?? throw new AdoException($"Pull request {pullRequestId} was not found.", 404);
        return pr["status"]?.GetValue<string>() switch
        {
            "completed" => PullRequestStatus.Completed,
            "abandoned" => PullRequestStatus.Abandoned,
            _ => PullRequestStatus.Active,
        };
    }

    public async Task<IReadOnlyList<PullRequestComment>> ListCommentsAsync(Repository repository, int pullRequestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var result = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}/threads?api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
        var comments = new List<PullRequestComment>();
        foreach (var thread in result?["value"]?.AsArray().OfType<JsonNode>() ?? [])
        {
            if (thread["isDeleted"]?.GetValue<bool>() == true)
            {
                continue;
            }

            var context = thread["threadContext"];
            var line = context?["rightFileStart"]?["line"]?.GetValue<int>() ?? context?["leftFileStart"]?["line"]?.GetValue<int>();
            foreach (var comment in thread["comments"]?.AsArray().OfType<JsonNode>() ?? [])
            {
                var content = comment["content"]?.GetValue<string>();
                if (comment["commentType"]?.GetValue<string>() != "text" || comment["isDeleted"]?.GetValue<bool>() == true
                    || string.IsNullOrWhiteSpace(content) || content.StartsWith(PullRequestComment.AgentdMarker, StringComparison.Ordinal))
                {
                    continue;
                }

                comments.Add(new PullRequestComment(
                    thread["id"]!.GetValue<int>(),
                    comment["id"]!.GetValue<int>(),
                    comment["author"]?["displayName"]?.GetValue<string>() ?? "someone",
                    content,
                    context?["filePath"]?.GetValue<string>(),
                    line,
                    thread["status"]?.GetValue<string>() ?? "active",
                    comment["publishedDate"] is { } at ? DateTimeOffset.Parse(at.GetValue<string>(), CultureInfo.InvariantCulture) : DateTimeOffset.MinValue,
                    comment["author"]?["uniqueName"]?.GetValue<string>()));
            }
        }

        return comments.OrderBy(c => c.PublishedAt).ThenBy(c => c.CommentId).ToList();
    }

    public async Task ReplyAsync(Repository repository, int pullRequestId, int threadId, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var body = new JsonObject { ["content"] = $"{PullRequestComment.AgentdMarker} {text}", ["parentCommentId"] = 1, ["commentType"] = 1 };
        await SendAsync(http, HttpMethod.Post, $"{Base(repository)}/pullrequests/{pullRequestId}/threads/{threadId}/comments?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PullRequestSummary>> ListActiveAsync(Repository repository, int top, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var list = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests?searchCriteria.status=active&$top={Math.Clamp(top, 1, 200)}&api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
        return [.. (list?["value"]?.AsArray().OfType<JsonNode>() ?? [])
            .Select(pr => (pr, id: pr["pullRequestId"]?.GetValue<int>() ?? 0))
            .Where(p => p.id > 0)
            .Select(p => new PullRequestSummary(
                p.id,
                p.pr["title"]?.GetValue<string>() ?? $"PR {p.id}",
                p.pr["createdBy"]?["displayName"]?.GetValue<string>() ?? "someone",
                Branch(p.pr["sourceRefName"]),
                Branch(p.pr["targetRefName"]),
                p.pr["isDraft"]?.GetValue<bool>() ?? false,
                p.pr["creationDate"]?.GetValue<DateTimeOffset>() ?? DateTimeOffset.MinValue,
                Ref(repository, p.id).Url))
            .OrderByDescending(p => p.CreatedAt)];
    }

    private static string Branch(JsonNode? name) => (name?.GetValue<string>() ?? string.Empty).Replace("refs/heads/", string.Empty, StringComparison.Ordinal);

    public async Task<PullRequestDetails?> GetAsync(Repository repository, int pullRequestId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        JsonNode? pr;
        try
        {
            pr = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}?api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
        }
        catch (AdoException ex) when (ex.StatusCode == 404)
        {
            return null;
        }

        if (pr is null)
        {
            return null;
        }

        return new PullRequestDetails(
            pullRequestId,
            pr["title"]?.GetValue<string>() ?? $"PR {pullRequestId}",
            pr["description"]?.GetValue<string>(),
            pr["createdBy"]?["displayName"]?.GetValue<string>() ?? "someone",
            Branch(pr["sourceRefName"]),
            Branch(pr["targetRefName"]),
            await HeadAsync(repository, pullRequestId, pr, cancellationToken).ConfigureAwait(false),
            pr["status"]?.GetValue<string>() switch { "completed" => PullRequestStatus.Completed, "abandoned" => PullRequestStatus.Abandoned, _ => PullRequestStatus.Active },
            pr["isDraft"]?.GetValue<bool>() ?? false,
            Ref(repository, pullRequestId).Url,
            await LinkedWorkItemsAsync(repository, pullRequestId, cancellationToken).ConfigureAwait(false),
            pr["mergeStatus"]?.GetValue<string>());
    }

    /// <summary>
    /// The PR's head: the source commit of its latest push (iteration). <c>lastMergeSourceCommit</c> is the head of the last
    /// merge Azure DevOps computed, and while the PR has conflicts it stops recomputing, so that commit stays behind every push
    /// after it. It's the fallback when the iterations can't be read.
    /// </summary>
    private async Task<string> HeadAsync(Repository repository, int pullRequestId, JsonNode pr, CancellationToken ct)
    {
        try
        {
            var iterations = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}/iterations?api-version={ApiVersion}", ct).ConfigureAwait(false);
            if ((iterations?["value"] as JsonArray ?? []).OfType<JsonNode>().MaxBy(i => i["id"]?.GetValue<int>() ?? 0)?["sourceRefCommit"]?["commitId"]?.GetValue<string>() is { Length: > 0 } head)
            {
                return head;
            }
        }
        catch (AdoException)
        {
            // The merge's source commit below.
        }

        return pr["lastMergeSourceCommit"]?["commitId"]?.GetValue<string>() ?? throw new AdoException($"Pull request {pullRequestId} has no source commit.");
    }

    /// <summary>The PR's linked work items; best effort (a review works without them).</summary>
    private async Task<IReadOnlyList<int>> LinkedWorkItemsAsync(Repository repository, int pullRequestId, CancellationToken ct)
    {
        try
        {
            var linked = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}/workitems?api-version={ApiVersion}", ct).ConfigureAwait(false);
            return [.. linked?["value"]?.AsArray().OfType<JsonNode>()
                .Select(w => int.TryParse(w["id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0)
                .Where(id => id > 0) ?? []];
        }
        catch (AdoException)
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<ReviewRequest>> ListReviewRequestsAsync(string organization, Guid reviewerId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organization);
        var list = await AdoHttp.GetAsync(http,
            $"{Esc(organization.Trim())}/_apis/git/pullrequests?searchCriteria.reviewerId={reviewerId}&searchCriteria.status=active&$top={MaxReviewRequests}&api-version={ApiVersion}",
            cancellationToken).ConfigureAwait(false);
        return [.. (list?["value"]?.AsArray() ?? []).OfType<JsonNode>().Select(pr => new ReviewRequest(
            organization.Trim().ToLowerInvariant(),
            pr["repository"]?["project"]?["name"]?.GetValue<string>() ?? string.Empty,
            pr["repository"]?["name"]?.GetValue<string>() ?? string.Empty,
            pr["pullRequestId"]!.GetValue<int>(),
            pr["title"]?.GetValue<string>() ?? string.Empty,
            pr["lastMergeSourceCommit"]?["commitId"]?.GetValue<string>(),
            pr["isDraft"]?.GetValue<bool>() ?? false))];
    }

    /// <summary>The PRs read per organization and pass; a reviewer added to more waits for the next passes.</summary>
    public const int MaxReviewRequests = 100;

    public async Task SetVoteAsync(Repository repository, int pullRequestId, Guid reviewerId, PullRequestVote vote, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await SendAsync(http, HttpMethod.Put, $"{Base(repository)}/pullrequests/{pullRequestId}/reviewers/{reviewerId}?api-version={ApiVersion}",
            new JsonObject { ["vote"] = (int)vote }, "application/json", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The status a "Status check" policy names: genre <c>agentd</c>, name <c>review</c>.</summary>
    public const string ReviewStatusGenre = "agentd";
    public const string ReviewStatusName = "review";

    public async Task SetReviewStatusAsync(Repository repository, int pullRequestId, string? head, PullRequestReviewState state, string description, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var body = new JsonObject
        {
            ["state"] = state == PullRequestReviewState.Succeeded ? "succeeded" : "failed",
            ["description"] = description,
            ["context"] = new JsonObject { ["genre"] = ReviewStatusGenre, ["name"] = ReviewStatusName },
        };
        if (!string.IsNullOrWhiteSpace(head))
        {
            // On the reviewed push's iteration, so a policy that resets on new changes waits for the next review.
            var iterations = await AdoHttp.GetAsync(http, $"{Base(repository)}/pullrequests/{pullRequestId}/iterations?api-version={ApiVersion}", cancellationToken).ConfigureAwait(false);
            if ((iterations?["value"]?.AsArray() ?? []).LastOrDefault(i => string.Equals(i?["sourceRefCommit"]?["commitId"]?.GetValue<string>(), head, StringComparison.OrdinalIgnoreCase))?["id"] is { } iteration)
            {
                body["iterationId"] = iteration.GetValue<int>();
            }
        }

        await SendAsync(http, HttpMethod.Post, $"{Base(repository)}/pullrequests/{pullRequestId}/statuses?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CreateThreadAsync(Repository repository, int pullRequestId, string text, string? filePath, int? line, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(text);
        var body = new JsonObject
        {
            ["comments"] = new JsonArray(new JsonObject { ["parentCommentId"] = 0, ["content"] = $"{PullRequestComment.AgentdMarker} {text}", ["commentType"] = 1 }),
            ["status"] = 1,   // active
        };
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            // ADO paths start with '/'; the line is on the PR's new (right) side.
            var context = new JsonObject { ["filePath"] = "/" + filePath.TrimStart('/') };
            if (line is > 0 and var at)
            {
                context["rightFileStart"] = new JsonObject { ["line"] = at, ["offset"] = 1 };
                context["rightFileEnd"] = new JsonObject { ["line"] = at, ["offset"] = 1 };
            }

            body["threadContext"] = context;
        }

        var created = await SendAsync(http, HttpMethod.Post, $"{Base(repository)}/pullrequests/{pullRequestId}/threads?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false)
            ?? throw new AdoException("Creating the thread returned no body.");
        return created["id"]!.GetValue<int>();
    }

    public async Task UpdateThreadTextAsync(Repository repository, int pullRequestId, int threadId, string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(text);
        // The thread's first comment (id 1) is the one agentd opened it with.
        var body = new JsonObject { ["content"] = $"{PullRequestComment.AgentdMarker} {text}" };
        await SendAsync(http, HttpMethod.Patch, $"{Base(repository)}/pullrequests/{pullRequestId}/threads/{threadId}/comments/1?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
    }

    public async Task SetThreadStatusAsync(Repository repository, int pullRequestId, int threadId, PullRequestThreadStatus status, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var body = new JsonObject { ["status"] = (int)status };
        await SendAsync(http, HttpMethod.Patch, $"{Base(repository)}/pullrequests/{pullRequestId}/threads/{threadId}?api-version={ApiVersion}", body, "application/json", cancellationToken).ConfigureAwait(false);
    }

    private static string Base(Repository r) =>
        $"{Esc(r.AzureDevOps.Organization)}/{Esc(r.AzureDevOps.Project)}/_apis/git/repositories/{Esc(r.AzureDevOps.Name)}";

    private PullRequestRef Ref(Repository r, int id) =>
        new(id, new Uri(http.BaseAddress!, $"{Esc(r.AzureDevOps.Organization)}/{Esc(r.AzureDevOps.Project)}/_git/{Esc(r.AzureDevOps.Name)}/pullrequest/{id}"));
}
