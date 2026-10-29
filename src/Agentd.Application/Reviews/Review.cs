using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Agentd.Application.Ideas;
using Agentd.Domain.Messaging;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Reviews;

/// <summary>Reviewing → Reviewed → Posted | Kept | Discarded → Closed.</summary>
public static class ReviewStatus
{
    public const string Reviewing = "Reviewing";
    public const string Reviewed = "Reviewed";
    public const string Posted = "Posted";
    public const string Kept = "Kept";
    public const string Discarded = "Discarded";
    public const string Closed = "Closed";
}

/// <summary>
/// A pull request reviewed in a chat thread (<c>!review</c>): a read-only agent session on a detached checkout of the
/// PR head, whose findings stay in the thread until a person chooses to post them to the PR.
/// </summary>
public sealed record Review(
    long Id,
    string Repository,
    int PullRequestId,
    string Title,
    string Author,
    ProviderKey Provider,
    string ThreadId,
    string? SpaceId,
    string Status,
    string? HeadCommit,
    string? Focus,
    Guid? Session,
    string? Model,
    string? Effort,
    string? Worktree,
    ReviewResult? Result,
    IReadOnlyList<int> PostedThreads,
    string? Profile = null);

/// <summary>
/// The agent's latest findings and its summary of the PR. Once posted, <paramref name="MainThread"/> is the PR thread
/// with the main message (every finding and its status), edited in place.
/// </summary>
public sealed record ReviewResult(
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("findings")] IReadOnlyList<ReviewFinding> Findings,
    [property: JsonPropertyName("mainThread")] int? MainThread = null,
    [property: JsonPropertyName("repliesSeenUntil")] DateTimeOffset? RepliesSeenUntil = null);

/// <summary>One posted finding after a re-check: <paramref name="Number"/> is its 1-based place, <paramref name="Reply"/> what to say on its thread (null: nothing new).</summary>
public sealed record RecheckItem(
    [property: JsonPropertyName("n")] int Number,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("reply")] string? Reply);

/// <summary>A re-check of posted findings against the PR's new head, plus problems the new commits introduce.</summary>
public sealed record Recheck(
    [property: JsonPropertyName("findings")] IReadOnlyList<RecheckItem> Findings,
    [property: JsonPropertyName("new")] IReadOnlyList<ReviewFinding>? New,
    [property: JsonPropertyName("answer")] string? Answer = null);

/// <summary>
/// One finding: its <paramref name="Area"/>, <paramref name="Severity"/> and <paramref name="Confidence"/> (<see cref="ReviewRubric"/>),
/// where (<paramref name="File"/> relative to the repo root, optional line on the PR's side), what's wrong and how to fix it, and
/// the repository <paramref name="Rule"/> it breaks, if any. Once posted, <paramref name="Thread"/> is its PR thread and <paramref name="Status"/>
/// is <see cref="ReviewFindings.Open"/>, <see cref="ReviewFindings.Fixed"/> or <see cref="ReviewFindings.Closed"/>.
/// </summary>
public sealed record ReviewFinding(
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("file")] string? File,
    [property: JsonPropertyName("line")] int? Line,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("suggestion")] string? Suggestion,
    [property: JsonPropertyName("thread")] int? Thread = null,
    [property: JsonPropertyName("status")] string? Status = null,
    [property: JsonPropertyName("area")] string? Area = null,
    [property: JsonPropertyName("confidence")] string? Confidence = null,
    [property: JsonPropertyName("rule")] string? Rule = null);

/// <summary>Reviews and their conversation (PostgreSQL routines).</summary>
public interface IReviewStore
{
    Task<long> InsertAsync(string repository, int pullRequestId, string title, string author, ProviderKey provider, string threadId, string? spaceId, CancellationToken cancellationToken);

    Task<Review?> GetAsync(long id, CancellationToken cancellationToken);

    Task<Review?> FindByThreadAsync(ProviderKey provider, string threadId, CancellationToken cancellationToken);

    /// <summary>Reviews posted to their PR (re-checked after pushes until the PR closes).</summary>
    Task<IReadOnlyList<Review>> ListPostedAsync(CancellationToken cancellationToken);

    /// <summary>The reviews in <paramref name="status"/>, oldest first.</summary>
    Task<IReadOnlyList<Review>> ListByStatusAsync(string status, CancellationToken cancellationToken);

    /// <summary>The PR's latest review, or null.</summary>
    Task<Review?> FindLatestAsync(string repository, int pullRequestId, CancellationToken cancellationToken);

    Task SaveAsync(Review review, CancellationToken cancellationToken);

    Task AddMessageAsync(long reviewId, string direction, string author, string text, CancellationToken cancellationToken);

    Task<IReadOnlyList<IdeaMessage>> ListMessagesAsync(long reviewId, CancellationToken cancellationToken);

    /// <summary>The thread ids of a provider's reviews that aren't closed: the chat poller reads them.</summary>
    Task<IReadOnlyList<string>> ListOpenThreadsAsync(ProviderKey provider, CancellationToken cancellationToken);
}

/// <summary>
/// The agent ends a message with a fenced <c>review-findings</c> block holding <c>{ "summary": …, "findings": [ … ] }</c>
/// when it has (new) findings. This finds it, validates it, and returns the message without it.
/// </summary>
public static partial class ReviewFindings
{
    public const int MaxFindings = 15;

    /// <summary>Must be fixed before merging: it breaks the app, is a security hole, loses data or breaks a stated rule.</summary>
    public const string Blocker = "blocker";

    /// <summary>A real problem that doesn't break the app today.</summary>
    public const string Major = "major";

    /// <summary>A small fix the author would still want.</summary>
    public const string Minor = "minor";

    public static readonly string[] Severities = [Blocker, Major, Minor];

    /// <summary>Older reviews' severities (before the rubric's areas): breaks reads as a blocker, performance as major.</summary>
    public const string Breaks = "breaks";
    public const string Performance = "performance";

    public const int MaxRule = 300;

    public const string Open = "open";
    public const string Fixed = "fixed";
    public const string Closed = "closed";
    private static readonly JsonSerializerOptions s_json = new() { PropertyNameCaseInsensitive = true };

    public static (string Text, ReviewResult? Result, string? Problem) Extract(string reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var match = Block().Match(reply);
        if (!match.Success)
        {
            return (reply.Trim(), null, null);
        }

        var text = (reply[..match.Index] + reply[(match.Index + match.Length)..]).Trim();
        try
        {
            var result = JsonSerializer.Deserialize<ReviewResult>(match.Groups["json"].Value, s_json);
            var findings = result?.Findings ?? [];
            var problem = result is null || string.IsNullOrWhiteSpace(result.Summary) ? "it needs a summary" : Problem(findings);
            return problem is null
                ? (text, result! with { Findings = Normalize(findings) }, null)
                : (text, null, problem);
        }
        catch (JsonException ex)
        {
            return (text, null, "the review-findings block isn't valid JSON: " + ex.Message);
        }
    }

    /// <summary>Why <paramref name="findings"/> can't be used, or null.</summary>
    public static string? Problem(IReadOnlyList<ReviewFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);
        return findings.Count > MaxFindings ? $"more than {MaxFindings} findings (keep the important ones)"
            : findings.FirstOrDefault(f => string.IsNullOrWhiteSpace(f.Title)) is not null ? "every finding needs a title"
            : findings.FirstOrDefault(f => !Severities.Contains(f.Severity?.ToLowerInvariant()) && f.Severity?.ToLowerInvariant() is not (Breaks or Performance)) is { } bad ? $"\"{bad.Title}\" has severity \"{bad.Severity}\" (use {string.Join(", ", Severities)})"
            : findings.FirstOrDefault(f => f.Area is { } a && !ReviewRubric.Areas.Contains(a.ToLowerInvariant())) is { } area ? $"\"{area.Title}\" has area \"{area.Area}\" (use {string.Join(", ", ReviewRubric.Areas)})"
            : findings.FirstOrDefault(f => f.Confidence is { } c && !ReviewRubric.Confidences.Contains(c.ToLowerInvariant())) is { } sure ? $"\"{sure.Title}\" has confidence \"{sure.Confidence}\" (use {string.Join(", ", ReviewRubric.Confidences)})"
            : findings.FirstOrDefault(f => f.Rule is { Length: > MaxRule }) is { } rule ? $"\"{rule.Title}\": keep rule under {MaxRule} characters"
            : findings.FirstOrDefault(f => f.File is { } path && !IsRelativePath(path)) is { } outside ? $"\"{outside.Title}\": the file must be a path inside the repository"
            : findings.FirstOrDefault(f => f.Line is < 1) is { } line ? $"\"{line.Title}\": the line must be 1 or more"
            : null;
    }

    /// <summary>Lower-case values, and the rubric's defaults: an older severity becomes blocker or major, a missing area correctness.</summary>
    public static IReadOnlyList<ReviewFinding> Normalize(IReadOnlyList<ReviewFinding> findings) =>
        [.. findings.Select(f =>
        {
            var severity = f.Severity.ToLowerInvariant();
            return f with
            {
                Severity = severity switch { Breaks => Blocker, Performance => Major, _ => severity },
                Area = f.Area?.ToLowerInvariant() ?? (severity == Performance ? ReviewRubric.Performance : ReviewRubric.Correctness),
                Confidence = f.Confidence?.ToLowerInvariant() ?? ReviewRubric.Medium,
                Rule = string.IsNullOrWhiteSpace(f.Rule) ? null : f.Rule.Trim(),
                File = f.File?.TrimStart('/'),
            };
        })];

    /// <summary>A blocker (or an older review's breaks): it must be fixed before merging.</summary>
    public static bool IsBlocker(string? severity) => severity is Blocker or Breaks;

    /// <summary>The <c>review-recheck</c> block of a re-check turn: the statuses of <paramref name="posted"/> findings, and new ones.</summary>
    public static (string Text, Recheck? Recheck, string? Problem) ExtractRecheck(string reply, int posted)
    {
        ArgumentNullException.ThrowIfNull(reply);
        var match = RecheckBlock().Match(reply);
        if (!match.Success)
        {
            return (reply.Trim(), null, null);
        }

        var text = (reply[..match.Index] + reply[(match.Index + match.Length)..]).Trim();
        try
        {
            var recheck = JsonSerializer.Deserialize<Recheck>(match.Groups["json"].Value, s_json);
            var items = recheck?.Findings ?? [];
            var problem = recheck is null ? "it's empty"
                : items.FirstOrDefault(i => i.Number < 1 || i.Number > posted) is { } outside ? $"#{outside.Number} isn't one of the {posted} posted findings"
                : items.FirstOrDefault(i => i.Status?.ToLowerInvariant() is not (Open or Fixed or Closed)) is { } bad ? $"#{bad.Number} has status \"{bad.Status}\" (use open, fixed or closed)"
                : Problem(recheck.New ?? []);
            return problem is null
                ? (text, recheck! with { Findings = [.. items.Select(i => i with { Status = i.Status.ToLowerInvariant() })], New = Normalize(recheck.New ?? []) }, null)
                : (text, null, problem);
        }
        catch (JsonException ex)
        {
            return (text, null, "the review-recheck block isn't valid JSON: " + ex.Message);
        }
    }

    /// <summary>The findings in chat: numbered, worst first in the agent's order, each with where, why and the fix.</summary>
    public static string Render(ReviewResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var lines = new List<string> { $"🔍 **Review:** {result.Summary.Trim()}" };
        if (result.Findings.Count == 0)
        {
            lines.Add("Nothing to report.");
            return string.Join('\n', lines);
        }

        lines.Add(string.Empty);
        for (var i = 0; i < result.Findings.Count; i++)
        {
            var f = result.Findings[i];
            lines.Add($"**{i + 1}.** {Mark(f)} **{f.Title.Trim()}**{Tag(f)}{Where(f, " · ")}");
            lines.AddRange(Body(f).Select(l => $"   {l}"));
        }

        lines.Add(string.Empty);
        lines.Add(Legend);
        return string.Join('\n', lines);
    }

    /// <summary>A finding's own PR thread, at its line: the title, why, and the fix. Short on purpose.</summary>
    public static string ThreadText(ReviewFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return string.Join('\n', [$"{Icon(finding.Severity)} **{finding.Title.Trim()}**{Tag(finding)}", .. Body(finding)]);
    }

    /// <summary>
    /// The PR's main review message: every posted finding with its status (✅ once fixed), edited in place after each
    /// re-check. <paramref name="checkedAt"/> is the commit the statuses are about.
    /// </summary>
    /// <param name="result">The posted findings.</param>
    /// <param name="checkedAt">The commit the statuses are about.</param>
    /// <param name="rechecks">agentd re-checks after pushes (<c>!review</c>); a review page's post doesn't.</param>
    /// <param name="pullRequest">The PR's web page (<see cref="PullRequestUrl"/>): each finding's file links to its thread in the PR's Files tab.</param>
    public static string MainMessage(ReviewResult result, string? checkedAt, bool rechecks = true, Uri? pullRequest = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        var open = result.Findings.Count(f => (f.Status ?? Open) == Open);
        var fixedCount = result.Findings.Count(f => f.Status == Fixed);
        var lines = new List<string>
        {
            $"**Review** · {result.Findings.Count} finding(s): {open} open, {fixedCount} fixed{(checkedAt is { Length: > 0 } c ? $" · checked at {c[..Math.Min(7, c.Length)]}" : string.Empty)}{(AllResolved(result) ? " · all resolved ✅" : string.Empty)}",
            string.Empty,
            result.Summary.Trim(),
        };
        if (result.Findings.Count > 0)
        {
            lines.AddRange([string.Empty, "| | Finding | Where | What to do |", "|---|---|---|---|"]);
            lines.AddRange(result.Findings.Select(f => $"| {Mark(f)} | {Cell(f.Title)} | {Link(f, pullRequest)} | {Cell(Short(f.Suggestion))} |"));
        }

        if (result.Findings.Count > 0)
        {
            lines.AddRange([string.Empty, Legend, rechecks ? "Reply on a finding's thread if you disagree. agentd checks again after every push." : "Reply on a finding's thread if you disagree."]);
        }

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Nothing left to do on the PR: no findings, or every one fixed or closed. The main message's thread is then resolved
    /// (Fixed, "Resolved" in Azure DevOps), and set active again if a later re-check opens one.
    /// </summary>
    public static bool AllResolved(ReviewResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.Findings.All(f => (f.Status ?? Open) != Open);
    }

    public const string Legend = "🔴 blocker · 🟠 major · 🟡 minor · ✅ fixed · ⚪ closed";

    /// <summary>The severity's icon (older reviews' breaks, performance and nit included).</summary>
    public static string Icon(string severity) => severity switch
    {
        Major or Performance => "🟠",
        Minor or "nit" => "🟡",
        _ => "🔴",
    };

    /// <summary>The area, and the confidence when it isn't high: <c> · security</c>, <c> · tests · medium confidence</c>.</summary>
    private static string Tag(ReviewFinding f) =>
        (f.Area is { Length: > 0 } a ? $" · {a}" : string.Empty) + (f.Confidence is ReviewRubric.Medium or ReviewRubric.Low ? $" · {f.Confidence} confidence" : string.Empty);

    /// <summary>The status icon once there is one, otherwise the severity's.</summary>
    public static string Mark(ReviewFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return finding.Status switch
        {
            Fixed => "✅",
            Closed => "⚪",
            _ => Icon(finding.Severity),
        };
    }

    private static IEnumerable<string> Body(ReviewFinding f)
    {
        if (!string.IsNullOrWhiteSpace(f.Detail))
        {
            yield return OneLine(f.Detail);
        }

        if (!string.IsNullOrWhiteSpace(f.Suggestion))
        {
            yield return $"**Fix:** {OneLine(f.Suggestion)}";
        }

        if (!string.IsNullOrWhiteSpace(f.Rule))
        {
            yield return $"**Rule:** {f.Rule.ReplaceLineEndings(" ").Trim()}";
        }
    }

    /// <summary>The text on one line, unless it holds a fenced code block: that keeps its lines so the block still renders.</summary>
    private static string OneLine(string text) =>
        text.Contains("```", StringComparison.Ordinal) ? text.Trim() : text.ReplaceLineEndings(" ").Trim();

    private static string Where(ReviewFinding f, string prefix) =>
        f.File is null ? string.Empty : $"{prefix}`{f.File}{(f.Line is { } l ? $":{l}" : string.Empty)}`";

    /// <summary>The PR's web page, <c>https://dev.azure.com/{org}/{project}/_git/{repo}/pullrequest/{id}</c>.</summary>
    public static Uri PullRequestUrl(AzureDevOpsRepo repo, int pullRequestId)
    {
        ArgumentNullException.ThrowIfNull(repo);
        return new($"https://dev.azure.com/{Uri.EscapeDataString(repo.Organization)}/{Uri.EscapeDataString(repo.Project)}/_git/{Uri.EscapeDataString(repo.Name)}/pullrequest/{pullRequestId}");
    }

    /// <summary>The finding's <c>file:line</c>, linked to its file (and thread, once posted) in the PR's Files tab.</summary>
    private static string Link(ReviewFinding f, Uri? pullRequest)
    {
        var where = Where(f, string.Empty);
        if (pullRequest is null || f.File is null || where.Length == 0)
        {
            return where;
        }

        var path = Uri.EscapeDataString("/" + f.File.TrimStart('/'));
        return $"[{where}]({pullRequest.AbsoluteUri}?_a=files&path={path}{(f.Thread is { } t ? $"&discussionId={t}" : string.Empty)})";
    }

    /// <summary>The fix, cut to one table cell's worth; the finding's thread has all of it.</summary>
    private static string Short(string? suggestion)
    {
        // A fenced block can't live in a table cell: its code goes inline.
        var text = Fence().Replace(suggestion ?? string.Empty, "`$1`").ReplaceLineEndings(" ").Trim();
        if (text.Length <= MaxFixInTable)
        {
            return text;
        }

        var space = text.LastIndexOf(' ', MaxFixInTable - 1);
        return text[..(space > 40 ? space : MaxFixInTable - 1)].TrimEnd() + "…";
    }

    private const int MaxFixInTable = 160;

    private static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal).Trim();

    private static bool IsRelativePath(string path) =>
        path.Length is > 0 and <= 400 && !path.Contains("..", StringComparison.Ordinal) && !path.Contains('\\', StringComparison.Ordinal)
        && !Path.IsPathRooted(path.TrimStart('/')) && !path.Contains(':', StringComparison.Ordinal);

    [GeneratedRegex(@"```[\w+#-]*\s*([\s\S]*?)\s*```")]
    private static partial Regex Fence();

    [GeneratedRegex(@"```review-findings\s*\n(?<json>[\s\S]*?)\n```", RegexOptions.IgnoreCase)]
    private static partial Regex Block();

    [GeneratedRegex(@"```review-recheck\s*\n(?<json>[\s\S]*?)\n```", RegexOptions.IgnoreCase)]
    private static partial Regex RecheckBlock();
}
