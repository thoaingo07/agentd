using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Agentd.Application.Jobs;
using Agentd.Application.Messaging;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs;
using Agentd.Domain.Repositories;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Reviews;

/// <summary>One finding after merging the reviewers' (same file, area and nearby line), with every reviewer who reported it.</summary>
public sealed record CrossCheckFinding(SessionFinding Finding, IReadOnlyList<string> Reviewers);

/// <summary>What <c>finish</c> does after the cross-check.</summary>
/// <param name="Blocked">Sent back to the coder (the blockers to fix, then finish again); null: open the PR.</param>
/// <param name="Summary">The PR description's "Cross-check" section.</param>
public sealed record CrossCheckOutcome(string? Blocked, string Summary);

/// <summary>
/// The cross-check (docs/architect/review-sessions.md §10): when a job calls <c>finish</c> for its first PR, reviewers on
/// other models (<see cref="CrossCheckOptions.Reviewers"/>) review its committed work in parallel, each a review session of
/// its own (on the Reviews page, with the rubric and the target branch's rules). agentd merges their findings without a model.
/// Blockers go back to the coder, at most <see cref="CrossCheckOptions.MaxRounds"/> times; then the PR opens with the open
/// ones listed, and the developer decides.
/// </summary>
public sealed class CrossCheck(
    IOptions<JobOptions> options,
    IRepositoryRegistry repositories,
    IWorktreeManager worktrees,
    IReviewSessionStore store,
    ReviewSessionService sessions,
    ReviewSessionReviewer reviewer,
    IOutbox outbox,
    IOptions<WebLinkOptions>? web = null)
{
    /// <summary>Two findings this many lines apart (same file and area) are the same one.</summary>
    public const int NearLines = 3;

    /// <summary>Who reviews agentd's own cross-check sessions.</summary>
    public const string CreatedBy = "agentd";

    // Rounds per job in this process: a restart can only give a job extra rounds, never fewer checks.
    private readonly ConcurrentDictionary<long, int> _rounds = new();

    /// <summary>Null when the cross-check doesn't apply: off, no reviewers, or not the job's first PR (a fix round, the hand-off).</summary>
    public async Task<CrossCheckOutcome?> RunAsync(Job job, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        var o = options.Value.CrossCheck;
        if (!o.Enabled || o.Reviewers.Count == 0 || job.PullRequest is not null || job.Handoff != HandoffStatus.None || job.Worktree is not { } worktree
            || await repositories.GetAsync(job.Repository, cancellationToken).ConfigureAwait(false) is not { } repo)
        {
            return null;
        }

        var head = await worktrees.HeadCommitAsync(worktree, cancellationToken).ConfigureAwait(false);
        var baseTip = await worktrees.ResolveCommitAsync(repo, repo.BaseBranch, cancellationToken).ConfigureAwait(false);
        if ((baseTip is null ? null : await worktrees.MergeBaseAsync(repo, baseTip, head, cancellationToken).ConfigureAwait(false)) is not { } from)
        {
            return new(null, $"## Cross-check\n\n⚠️ It didn't run: `{repo.BaseBranch}` and this branch have no common commit.");
        }

        var round = _rounds.AddOrUpdate(job.Id.Value, 1, (_, r) => r + 1);
        await outbox.TryEnqueueAsync(job.Id, new OutboundMessage(MessageKind.Info,
            $"🔎 **Cross-check** (round {round}): {string.Join(", ", o.Reviewers.Select(Label))} review the branch before its PR."), cancellationToken).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(o.Timeout);
        var reviews = await Task.WhenAll(o.Reviewers.Select(r => ReviewAsync(repo, job, r, from, head, timeout.Token, cancellationToken))).ConfigureAwait(false);
        var merged = Merge(reviews.Where(r => r.Findings is not null).Select(r => (r.Reviewer, r.Findings!)));
        var blockers = merged.Where(f => ReviewFindings.IsBlocker(f.Finding.Severity)).ToList();
        if (reviews.Any(r => r.Findings is not null) && blockers.Count > 0 && round <= o.MaxRounds)
        {
            await outbox.TryEnqueueAsync(job.Id, new OutboundMessage(MessageKind.Info,
                $"🔁 **Cross-check:** {blockers.Count} blocker(s) back to the coder (round {round} of {o.MaxRounds})."), cancellationToken).ConfigureAwait(false);
            return new(Blocked(blockers, round, o.MaxRounds), Summary(reviews, merged, round, open: false));
        }

        _rounds.TryRemove(job.Id.Value, out _);
        return new(null, Summary(reviews, merged, round, open: blockers.Count > 0));
    }

    /// <summary>The reviewers' findings as one list, blockers first: the same file, area and a line within <see cref="NearLines"/> is one finding.</summary>
    public static IReadOnlyList<CrossCheckFinding> Merge(IEnumerable<(string Reviewer, IReadOnlyList<SessionFinding> Findings)> reviews)
    {
        ArgumentNullException.ThrowIfNull(reviews);
        var merged = new List<(SessionFinding Finding, List<string> By)>();
        foreach (var (by, findings) in reviews)
        {
            foreach (var f in findings)
            {
                var i = merged.FindIndex(m => Same(m.Finding, f));
                if (i < 0)
                {
                    merged.Add((f, [by]));
                    continue;
                }

                var (kept, who) = merged[i];
                if (!who.Contains(by))
                {
                    who.Add(by);
                }

                merged[i] = (Rank(f.Severity) < Rank(kept.Severity) ? f : kept, who);   // the worst severity of the two
            }
        }

        return [.. merged
            .Select(m => new CrossCheckFinding(m.By.Count > 1 ? m.Finding with { Confidence = ReviewRubric.High } : m.Finding, m.By))
            .OrderBy(m => Rank(m.Finding.Severity)).ThenByDescending(m => m.Reviewers.Count)];
    }

    private async Task<(string Reviewer, long? Id, IReadOnlyList<SessionFinding>? Findings, string? Error)> ReviewAsync(
        Repository repo, Job job, StepModel r, string from, string head, CancellationToken timeout, CancellationToken cancellationToken)
    {
        var label = Label(r);
        var started = await sessions.StartAsync(new StartReview(repo.Name.Value, Base: from, Head: head, Model: r.Model, Effort: r.Effort, Profile: r.Profile,
            Instructions: $"This is agentd's work on work item #{job.WorkItemId.Value} \"{job.Title}\", before its pull request into {repo.BaseBranch}: review it as that PR."),
            CreatedBy, cancellationToken).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            return (label, null, null, started.Error!.Message);
        }

        var id = started.Value!.Id;
        try
        {
            await reviewer.Start(id).WaitAsync(timeout).ConfigureAwait(false);   // the run StartAsync began, or a no-op once it's done
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (label, id, null, "didn't finish in time");
        }

        return await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is { Status: ReviewSessionStatus.Ready } done
            ? (label, id, done.Findings, null)
            : (label, id, null, (await store.GetAsync(id, cancellationToken).ConfigureAwait(false))?.Error ?? "it failed");
    }

    private static string Blocked(List<CrossCheckFinding> blockers, int round, int maxRounds)
    {
        var sb = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $"Not finished: the cross-check (reviewers on other models, round {round} of {maxRounds}) found {blockers.Count} blocker(s) in your committed work. ");
        sb.AppendLine("Fix each one in the code and commit, then call finish again. If one is wrong, leave the code as it is and say why in the PR description, under a \"Cross-check\" heading.");
        for (var i = 0; i < blockers.Count; i++)
        {
            var (f, by) = (blockers[i].Finding, blockers[i].Reviewers);
            sb.AppendLine().Append(CultureInfo.InvariantCulture, $"{i + 1}. [{f.Area ?? ReviewRubric.Correctness}] {Where(f)}{f.Title} ({by.Count} reviewer(s))");
            foreach (var (name, text) in new[] { (string.Empty, f.Detail), ("Fix: ", f.Suggestion), ("Rule: ", f.Rule) })
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    sb.AppendLine().Append(CultureInfo.InvariantCulture, $"   {name}{text.ReplaceLineEndings(" ").Trim()}");
                }
            }
        }

        return sb.ToString();
    }

    private string Summary(IReadOnlyList<(string Reviewer, long? Id, IReadOnlyList<SessionFinding>? Findings, string? Error)> reviews,
        IReadOnlyList<CrossCheckFinding> merged, int round, bool open)
    {
        var links = (web?.Value ?? new WebLinkOptions());
        var sb = new StringBuilder("## Cross-check\n\n");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Reviewed before this PR by {string.Join(", ", reviews.Select(r => r.Id is { } id ? $"[{r.Reviewer}]({links.Link($"/reviews/{id}")})" : r.Reviewer))} (round {round}).");
        foreach (var failed in reviews.Where(r => r.Findings is null))
        {
            sb.AppendLine().Append(CultureInfo.InvariantCulture, $"⚠️ {failed.Reviewer} didn't review it: {failed.Error}.").AppendLine();
        }

        if (reviews.All(r => r.Findings is null))
        {
            return sb.AppendLine().AppendLine("⚠️ **The cross-check didn't run.**").ToString();
        }

        if (merged.Count == 0)
        {
            return sb.AppendLine().AppendLine("No findings.").ToString();
        }

        if (open)
        {
            sb.AppendLine().AppendLine(CultureInfo.InvariantCulture, $"⚠️ **{merged.Count(f => ReviewFindings.IsBlocker(f.Finding.Severity))} blocker(s) are still open after the fix rounds: the developer decides.**");
        }

        sb.AppendLine().AppendLine("| Severity | Area | Finding | Where | Reviewers |").AppendLine("|---|---|---|---|---|");
        foreach (var (f, by) in merged)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {ReviewFindings.Label(f.Severity)} | {f.Area} | {Cell(f.Title)} | {(f.File is null ? string.Empty : $"`{f.File}{(f.Line is { } l ? $":{l}" : string.Empty)}`")} | {by.Count} |");
        }

        return sb.ToString();
    }

    /// <summary>A reviewer's name: its profile (or Claude) and model.</summary>
    public static string Label(StepModel reviewer)
    {
        ArgumentNullException.ThrowIfNull(reviewer);
        return $"{(string.IsNullOrWhiteSpace(reviewer.Profile) ? "Claude" : reviewer.Profile.Trim())}{(string.IsNullOrWhiteSpace(reviewer.Model) ? string.Empty : $" {reviewer.Model.Trim()}")}";
    }

    private static bool Same(SessionFinding a, SessionFinding b) =>
        a.File == b.File && string.Equals(a.Area ?? ReviewRubric.Correctness, b.Area ?? ReviewRubric.Correctness, StringComparison.Ordinal)
        && (a.Line, b.Line) switch { (null, null) => true, ({ } x, { } y) => Math.Abs(x - y) <= NearLines, _ => false };

    private static int Rank(string severity) => ReviewFindings.IsBlocker(severity) ? 0 : severity is ReviewFindings.Minor ? 2 : 1;

    private static string Where(SessionFinding f) =>
        f.File is null ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"`{f.File}{(f.Line is { } l ? $":{l}" : string.Empty)}` ");

    private static string Cell(string text) => text.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal).Trim();
}
