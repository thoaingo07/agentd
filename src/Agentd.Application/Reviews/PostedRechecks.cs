using System.Globalization;
using System.Text;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Reviews;

/// <summary>
/// The re-check of findings posted to a PR, shared by a chat <c>!review</c> and a review page's Send (review-sessions.md §4):
/// the prompt, then the PR's update (replies and statuses on each finding's thread, threads for new findings, the main
/// message edited in place and resolved when nothing's open, the answer to replies on it), then the one-line summary.
/// </summary>
public static class PostedRechecks
{
    /// <summary>
    /// The re-check prompt: the posted findings, the commits since <paramref name="lastHead"/>, and replies on each
    /// finding's thread and on the main message since the last check. <paramref name="withDetail"/>: a fresh agent session needs each finding's text.
    /// </summary>
    public static string Prompt(string? lastHead, ReviewResult posted, IReadOnlyList<PullRequestComment> fresh, bool withDetail)
    {
        ArgumentNullException.ThrowIfNull(posted);
        ArgumentNullException.ThrowIfNull(fresh);
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"(agentd) Re-check your posted findings against the PR's current head (they were last checked at {lastHead}; `git diff {lastHead}..HEAD` shows what changed).");
        sb.AppendLine();
        for (var i = 0; i < posted.Findings.Count; i++)
        {
            var f = posted.Findings[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"#{i + 1} [{f.Status ?? ReviewFindings.Open}] {f.Title} ({f.File}{(f.Line is { } l ? $":{l}" : string.Empty)})");
            if (withDetail && !string.IsNullOrWhiteSpace(f.Detail))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"   {f.Detail.ReplaceLineEndings(" ").Trim()}");
            }

            foreach (var c in fresh.Where(c => c.ThreadId == f.Thread))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"   reply from {c.Author}: {c.Content.ReplaceLineEndings(" ").Trim()}");
            }
        }

        var main = posted.MainThread is { } m ? fresh.Where(c => c.ThreadId == m).ToList() : [];
        if (main.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Replies on your main review message:");
            foreach (var c in main)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"   reply from {c.Author}: {c.Content.ReplaceLineEndings(" ").Trim()}");
            }
        }

        sb.AppendLine();
        sb.Append("For each finding decide:\n" +
            "- fixed: the problem is gone in the code (check the code, not just the reply). reply: one short, encouraging sentence that thanks " +
            "the author and names what the change got right, or null.\n" +
            "- closed: the author pushed back and their reason holds. Validate it first: read the code, callers, tests and docs it relies " +
            "on; a reason you can't confirm doesn't hold. reply: thank them and say why their reasoning holds, in one or two sentences.\n" +
            "- open: still there. reply only when the author replied on its thread, or the new commits tried to fix it and it isn't done " +
            "yet: what is still wrong and where. Otherwise null: commits that don't touch a finding get no reply on its thread. When the " +
            "author pushed back and the reason doesn't hold, say respectfully why, with the evidence (`path:line`, the code), and what " +
            "would resolve it.\n" +
            "Write replies in Markdown: code identifiers, file paths, commands and config keys in `backticks`, code of more than one line " +
            "in a fenced block with its language (\\n for line breaks). " +
            "Add problems the new commits introduce under \"new\", in the review-findings shape (area, severity, confidence, file, line, title, detail, suggestion, rule). " +
            (main.Count > 0 ? "Answer the replies on your main message under \"answer\" (one short reply, or null when they need none). " : string.Empty) +
            "Then end with:\n```review-recheck\n{\"findings\":[{\"n\":1,\"status\":\"fixed\",\"reply\":null}],\"new\":[]}\n```");
        return sb.ToString();
    }

    /// <summary>
    /// Updates the PR for <paramref name="recheck"/> at <paramref name="head"/>: returns the findings with their new statuses
    /// (new ones added) and how many were new. A write that fails is reported to <paramref name="failed"/> and skipped, and its
    /// finding keeps its status, so the record never says more than the PR shows. Given the
    /// threads people replied on since the last check (<paramref name="answered"/>) and the files the new commits changed
    /// (<paramref name="touched"/>), an open finding gets a reply only when its thread or its file is among them.
    /// </summary>
    public static async Task<(ReviewResult Result, int Added)> ApplyAsync(IPullRequestService pullRequests, Repository repo, int pullRequestId, string? head,
        ReviewResult posted, Recheck recheck, bool rechecks, Action<Exception> failed, CancellationToken ct,
        IReadOnlySet<int>? answered = null, IReadOnlyCollection<string>? touched = null)
    {
        ArgumentNullException.ThrowIfNull(pullRequests);
        ArgumentNullException.ThrowIfNull(posted);
        ArgumentNullException.ThrowIfNull(recheck);
        ArgumentNullException.ThrowIfNull(failed);
        var at = head is { Length: > 0 } ? $"`{Short(head)}`" : Short(head);
        var findings = posted.Findings.ToList();
        foreach (var item in recheck.Findings)
        {
            var f = findings[item.Number - 1];
            var was = f.Status ?? ReviewFindings.Open;
            var (reply, status) = item.Status switch
            {
                ReviewFindings.Fixed when was != ReviewFindings.Fixed => ($"✅ Fixed in {at}. {(string.IsNullOrWhiteSpace(item.Reply) ? "Thanks for sorting it out!" : item.Reply.Trim())}", PullRequestThreadStatus.Fixed),
                ReviewFindings.Closed when was != ReviewFindings.Closed => (string.IsNullOrWhiteSpace(item.Reply) ? "👍 Fair point, thanks for explaining. Closing." : item.Reply.Trim().StartsWith("👍", StringComparison.Ordinal) ? item.Reply.Trim() : $"👍 {item.Reply.Trim()}", PullRequestThreadStatus.Fixed),   // accepted: resolved, like a fix
                ReviewFindings.Open => (string.IsNullOrWhiteSpace(item.Reply) || !MayReply(f, answered, touched) ? null : $"Still open in {at}: {item.Reply.Trim()}", was == ReviewFindings.Open ? (PullRequestThreadStatus?)null : PullRequestThreadStatus.Active),
                _ => (null, null),
            };
            if (f.Thread is not { } thread)
            {
                findings[item.Number - 1] = f with { Status = item.Status };
                continue;
            }

            try
            {
                if (reply is not null)
                {
                    await pullRequests.ReplyAsync(repo, pullRequestId, thread, reply, ct).ConfigureAwait(false);
                }

                if (status is { } s)
                {
                    await pullRequests.SetThreadStatusAsync(repo, pullRequestId, thread, s, ct).ConfigureAwait(false);
                }

                findings[item.Number - 1] = f with { Status = item.Status };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed(ex);
            }
        }

        var added = 0;
        foreach (var f in recheck.New ?? [])
        {
            try
            {
                var thread = await pullRequests.CreateThreadAsync(repo, pullRequestId, ReviewFindings.ThreadText(f), f.File, f.Line, ct).ConfigureAwait(false);
                findings.Add(f with { Thread = thread, Status = ReviewFindings.Open });
                added++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed(ex);
            }
        }

        var result = posted with { Findings = findings };
        if (result.MainThread is { } main)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(recheck.Answer))
                {
                    await pullRequests.ReplyAsync(repo, pullRequestId, main, recheck.Answer.Trim(), ct).ConfigureAwait(false);
                }

                await pullRequests.UpdateThreadTextAsync(repo, pullRequestId, main, ReviewFindings.MainMessage(result, head, rechecks, ReviewFindings.PullRequestUrl(repo.AzureDevOps, pullRequestId)), ct).ConfigureAwait(false);
                var (before, now) = (ReviewFindings.AllResolved(posted), ReviewFindings.AllResolved(result));
                if (before != now)
                {
                    // Everything fixed or closed: the main message is resolved too; a finding open again reopens it.
                    await pullRequests.SetThreadStatusAsync(repo, pullRequestId, main, now ? PullRequestThreadStatus.Fixed : PullRequestThreadStatus.Active, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed(ex);
            }
        }

        return (result, added);
    }

    /// <summary>"🔄 PR !12 re-checked at abc1234: 1 fixed ✅, 1 open, 1 new."</summary>
    public static string Summary(int pullRequestId, string? head, IReadOnlyList<ReviewFinding> findings, int added)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var open = findings.Count(f => (f.Status ?? ReviewFindings.Open) == ReviewFindings.Open);
        return $"🔄 **PR !{pullRequestId} re-checked at {Short(head)}:** {findings.Count(f => f.Status == ReviewFindings.Fixed)} fixed ✅, {open} open" +
            $"{(findings.Any(f => f.Status == ReviewFindings.Closed) ? $", {findings.Count(f => f.Status == ReviewFindings.Closed)} closed" : string.Empty)}" +
            $"{(added > 0 ? $", {added} new" : string.Empty)}.{(open == 0 ? " Everything is resolved 🎉" : string.Empty)}";
    }

    /// <summary>
    /// Whether an open finding's thread gets a reply: someone replied on it, or the new commits changed its file. Without either,
    /// the commits didn't try to fix it, and a "still open" on every thread would only be noise.
    /// </summary>
    private static bool MayReply(ReviewFinding f, IReadOnlySet<int>? answered, IReadOnlyCollection<string>? touched)
    {
        if (answered is null || touched is null)
        {
            return true;
        }

        return (f.Thread is { } t && answered.Contains(t))
            || (f.File is { } file
                ? touched.Any(c => string.Equals(c.TrimStart('/'), file.TrimStart('/'), StringComparison.OrdinalIgnoreCase))
                : touched.Count > 0);   // a finding about the whole change: any new commit may be the fix
    }

    private static string Short(string? head) => head is { Length: > 0 } h ? h[..Math.Min(7, h.Length)] : "the latest head";
}
