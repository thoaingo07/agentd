using System.Collections.Concurrent;
using Agentd.Application.Artifacts;
using Agentd.Application.AzureDevOps;
using Agentd.Application.Ideas;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Reviews;

/// <summary>
/// Re-checks a review page's Send after pushes (review-sessions.md §4), like a chat <c>!review</c>: on each review monitor pass,
/// a Send whose PR has a new head, or new replies on a finding's thread, while findings are open, gets one agent turn on a
/// checkout of the new head (<see cref="PostedRechecks"/>); then the PR's threads and main message are updated under the
/// reviewer's own Azure DevOps identity when they connected it. A completed or abandoned PR ends it. The reviewer account's
/// reviews (review-sessions.md §11) wait for pushes to settle (<see cref="Jobs.JobOptions.ReviewQuietPeriod"/>), keep reviewing new
/// commits after every finding is resolved, and get a closing summary when the PR completes.
/// </summary>
public sealed partial class ReviewSessionRechecker(
    IReviewSessionStore sessions,
    IReviewSessionPosts posts,
    IRepositoryRegistry repositories,
    IPullRequestService pullRequests,
    IWorktreeManager worktrees,
    IBrainstormAgent agent,
    ILogger<ReviewSessionRechecker>? logger = null,
    IMcpTokenIssuer? tokens = null,
    AdoOnBehalf? onBehalf = null,
    AdoActor? actor = null,
    AdoReviewer? reviewer = null,
    IReviewerAccounts? accounts = null,
    IClock? clock = null,
    IOptions<JobOptions>? options = null)
{
    private readonly ConcurrentDictionary<long, Task> _running = new();
    private readonly ConcurrentDictionary<long, (string Head, DateTimeOffset Since)> _pushes = new();
    private readonly ConcurrentDictionary<long, (int Tries, DateTimeOffset At)> _postRetries = new();
    private readonly ILogger _logger = logger ?? NullLogger<ReviewSessionRechecker>.Instance;

    /// <summary>How long a re-check whose PR updates failed waits before its next try: each try is a whole agent turn.</summary>
    public static readonly TimeSpan PostRetryDelay = TimeSpan.FromMinutes(15);

    /// <summary>The tries a re-check gets at one head when the PR can't be updated; then it moves on, as the history says.</summary>
    public const int MaxPostTries = 3;

    /// <summary>One pass over the open Sends: done when their PR closed, a re-check when something changed (one at a time per Send).</summary>
    public async Task MonitorAsync(CancellationToken ct)
    {
        foreach (var post in await posts.ListOpenAsync(ct).ConfigureAwait(false))
        {
            if (_running.ContainsKey(post.SessionId))
            {
                continue;
            }

            if (await sessions.GetAsync(post.SessionId, ct).ConfigureAwait(false) is not { PullRequestReviewId: null } session
                || RepositoryName.Create(session.Repository) is not { IsSuccess: true } name
                || await repositories.GetAsync(name.Value, ct).ConfigureAwait(false) is not { } repo)
            {
                continue;   // a chat review's session is re-checked in its thread
            }

            var own = session.CreatedBy == ReviewOnRequest.CreatedBy && reviewer is not null;
            var pr = await pullRequests.GetAsync(repo, post.PullRequestId, ct).ConfigureAwait(false);
            if (pr is null || pr.Status != PullRequestStatus.Active)
            {
                if (own && pr is { Status: PullRequestStatus.Completed })
                {
                    await FinishAsync(repo, post, ct).ConfigureAwait(false);
                }

                await posts.DoneAsync(post.SessionId, ct).ConfigureAwait(false);
                _pushes.TryRemove(post.SessionId, out _);
                _postRetries.TryRemove(post.SessionId, out _);
                continue;
            }

            // The reviewer account reviews a push once it has settled, and keeps reviewing new commits once everything's resolved.
            var moved = pr.SourceCommit != post.Head && (!own || Settled(post.SessionId, pr.SourceCommit));
            if (ReviewFindings.AllResolved(post.Posted) && !own)
            {
                continue;
            }

            // Replies on a finding's thread or on the main message (the account answers those even once everything's resolved).
            var threads = post.Posted.Findings.Select(f => f.Thread).OfType<int>().ToHashSet();
            if (post.Posted.MainThread is { } main)
            {
                threads.Add(main);
            }

            var comments = await pullRequests.ListCommentsAsync(repo, post.PullRequestId, ct).ConfigureAwait(false);
            var fresh = comments.Where(c => threads.Contains(c.ThreadId) && (post.Posted.RepliesSeenUntil is not { } seen || c.PublishedAt > seen)).ToList();
            if ((moved || fresh.Count > 0)
                && !(_postRetries.TryGetValue(post.SessionId, out var retry) && Now < retry.At)
                && (!own || await CanSignInAsync(repo, post.SessionId, ct).ConfigureAwait(false)))
            {
                _ = Start(session, repo, post, pr.SourceCommit, comments);
            }
        }
    }

    private Task Start(ReviewSession session, Repository repo, ReviewSessionPost post, string head, IReadOnlyList<PullRequestComment> comments) =>
        _running.GetOrAdd(session.Id, key => Task.Run(async () =>
        {
            try
            {
                await RecheckAsync(session, repo, post, head, comments, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // a re-check that fails is tried again after the next push; the monitor keeps going
            catch (Exception ex)
#pragma warning restore CA1031
            {
                LogFailed(_logger, ex, key);
            }
            finally
            {
                _running.TryRemove(key, out _);
            }
        }));

    /// <summary>The turn and the PR's update. Waited on by tests; the monitor starts it in the background.</summary>
    internal async Task RecheckAsync(ReviewSession session, Repository repo, ReviewSessionPost post, string head, IReadOnlyList<PullRequestComment> comments, CancellationToken ct)
    {
        var fresh = comments.Where(c => post.Posted.RepliesSeenUntil is not { } seen || c.PublishedAt > seen).ToList();
        var posted = comments.Count == 0 ? post.Posted : post.Posted with { RepliesSeenUntil = comments.Max(c => c.PublishedAt) };
        // The reviewer account says it's on new commits, in its main message's thread (a reply alone needs no notice).
        var own = session.CreatedBy == ReviewOnRequest.CreatedBy && reviewer is not null && post.Posted.MainThread is not null && head != post.Head
            && !_postRetries.ContainsKey(session.Id);
        if (own)
        {
            await NoticeAsync(repo, post, $"🔄 **New commits**: re-checking at `{ReviewOnRequest.Short(head)}` (last checked at `{ReviewOnRequest.Short(post.Head)}`).", ct).ConfigureAwait(false);
        }

        var worktree = await worktrees.CheckoutCommitAsync(repo, $"review-session-{session.Id}", head, ct).ConfigureAwait(false);
        var prompt = PostedRechecks.Prompt(post.Head, post.Posted, fresh, withDetail: true)
            + $"\n\nYou reviewed this PR earlier (your summary: {session.Summary}); the checkout is now at its head {head}."
            + (ReviewFindings.AllResolved(post.Posted) ? "\nEvery finding is resolved (or there were none): review what the new commits change, and put any problem they bring under \"new\"." : string.Empty);
        var reply = await ArtifactTurn.RunAsync(agent, tokens, ArtifactSources.ReviewSession, session.Id,
            new BrainstormTurn(session.Id, worktree, Guid.NewGuid(), false, prompt, session.Model, session.Effort, ThreadTurnKind.ReviewSession, Profile: session.Profile), ct).ConfigureAwait(false);
        var (_, recheck, problem) = ReviewFindings.ExtractRecheck(reply.Text ?? string.Empty, post.Posted.Findings.Count);
        if (recheck is null)
        {
            // Not again until the next push or reply: the head and replies seen move on, the history says why.
            var why = reply.UsageLimitedUntil is { } until ? $"the Claude usage limit is reached until {until:HH:mm} UTC" : reply.Error ?? problem ?? "the reply had no review-recheck block";
            await posts.UpdateAsync(session.Id, posted, head, Entry(head, posted, 0, why), ct).ConfigureAwait(false);
            if (own)
            {
                await NoticeAsync(repo, post, "⚠️ The re-check didn't finish. I'll try again on the next push or reply.", ct).ConfigureAwait(false);
            }

            return;
        }

        // The reviewer account's reviews are updated as it, and its vote and status follow the open findings (review-sessions.md §11).
        var asReviewer = session.CreatedBy == ReviewOnRequest.CreatedBy && reviewer is not null;
        var person = asReviewer || onBehalf is null || actor is null ? null : await onBehalf.ForWebLoginAsync(session.CreatedBy, ct).ConfigureAwait(false);
        (ReviewResult Result, int Added) applied;
        var failures = 0;
        using (asReviewer ? reviewer!.Begin() : actor?.Begin(person))
        {
            applied = await PostedRechecks.ApplyAsync(pullRequests, repo, post.PullRequestId, head, posted, recheck, rechecks: true,
                ex =>
                {
                    failures++;
                    LogPostFailed(_logger, ex, session.Id);
                }, ct, fresh.Select(c => c.ThreadId).ToHashSet(), await TouchedAsync(repo, post.Head, head, ct).ConfigureAwait(false)).ConfigureAwait(false);
        }

        var problemPosting = failures > 0 ? $"{failures} update(s) to the PR failed" : null;
        if (failures > 0)
        {
            var tries = (_postRetries.TryGetValue(session.Id, out var last) ? last.Tries : 0) + 1;
            if (tries < MaxPostTries)
            {
                // Not done: the head stays, so the next try sees this push and these replies again, and the findings that reached the PR keep their status.
                _postRetries[session.Id] = (tries, Now + PostRetryDelay);
                await posts.UpdateAsync(session.Id, applied.Result with { RepliesSeenUntil = post.Posted.RepliesSeenUntil }, post.Head, Entry(head, applied.Result, applied.Added, problemPosting), ct).ConfigureAwait(false);
                return;
            }
        }

        _postRetries.TryRemove(session.Id, out _);
        await posts.UpdateAsync(session.Id, applied.Result, head, Entry(head, applied.Result, applied.Added, problemPosting), ct).ConfigureAwait(false);
        if (asReviewer && accounts is not null)
        {
            var who = await accounts.WhoAsync(repo.AzureDevOps.Organization, ct).ConfigureAwait(false);
            await ReviewOnRequest.VoteAsync(pullRequests, reviewer!, repo, post.PullRequestId, who.Id, head, applied.Result.Findings, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The files changed from <paramref name="from"/> to <paramref name="to"/> (none when the head didn't move; null when git can't tell).</summary>
    private async Task<IReadOnlyCollection<string>?> TouchedAsync(Repository repo, string? from, string to, CancellationToken ct)
    {
        if (from is null || from == to)
        {
            return from is null ? null : [];
        }

        try
        {
            return (await worktrees.DiffCommitsAsync(repo, from, to, 0, ct).ConfigureAwait(false)).Files;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;   // can't tell: the agent's reply goes up as before
        }
    }

    /// <summary>A reply on the main message's thread as the reviewer account; a failure is logged and the re-check goes on.</summary>
    private async Task NoticeAsync(Repository repo, ReviewSessionPost post, string text, CancellationToken ct)
    {
        try
        {
            using (reviewer!.Begin())
            {
                await pullRequests.ReplyAsync(repo, post.PullRequestId, post.Posted.MainThread!.Value, text, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPostFailed(_logger, ex, post.SessionId);
        }
    }

    /// <summary>Whether the reviewer account can sign in: a turn that can't post its result would only be spent. Tried again next pass.</summary>
    private async Task<bool> CanSignInAsync(Repository repo, long sessionId, CancellationToken ct)
    {
        if (accounts is null)
        {
            return true;
        }

        try
        {
            await accounts.WhoAsync(repo.AzureDevOps.Organization, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPostFailed(_logger, ex, sessionId);
            return false;
        }
    }

    private DateTimeOffset Now => clock?.UtcNow ?? DateTimeOffset.UtcNow;

    /// <summary>Whether <paramref name="head"/> has been the PR's head for the quiet period (the first time it's seen starts it).</summary>
    private bool Settled(long sessionId, string head)
    {
        var now = Now;
        var seen = _pushes.AddOrUpdate(sessionId, (head, now), (_, s) => s.Head == head ? s : (head, now));
        return now - seen.Since >= (options?.Value.ReviewQuietPeriod ?? ReviewOnRequest.QuietPeriod);
    }

    /// <summary>The reviewer account's closing summary on a completed PR, as it: a closed thread, so it's on the record only.</summary>
    private async Task FinishAsync(Repository repo, ReviewSessionPost post, CancellationToken ct)
    {
        try
        {
            using (reviewer!.Begin())
            {
                var thread = await pullRequests.CreateThreadAsync(repo, post.PullRequestId, ClosingSummary(post), null, null, ct).ConfigureAwait(false);
                await pullRequests.SetThreadStatusAsync(repo, post.PullRequestId, thread, PullRequestThreadStatus.Closed, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPostFailed(_logger, ex, post.SessionId);   // the review still ends
        }
    }

    /// <summary>"🏁 **Review finished** · the PR completed with 3 finding(s): 2 fixed, 1 closed, none open · re-checked 4 time(s), last at abc1234."</summary>
    internal static string ClosingSummary(ReviewSessionPost post)
    {
        ArgumentNullException.ThrowIfNull(post);
        var findings = post.Posted.Findings;
        var open = findings.Count(f => (f.Status ?? ReviewFindings.Open) == ReviewFindings.Open);
        var counts = findings.Count == 0 ? "no findings"
            : $"{findings.Count} finding(s): {findings.Count(f => f.Status == ReviewFindings.Fixed)} fixed, {findings.Count(f => f.Status == ReviewFindings.Closed)} closed, {(open == 0 ? "none" : open)} open";
        var head = post.Head is { Length: > 0 } h ? h[..Math.Min(7, h.Length)] : null;
        return $"🏁 **Review finished** · the PR completed with {counts}" +
            $"{(post.Rechecks.Count > 0 ? $" · re-checked {post.Rechecks.Count} time(s)" : string.Empty)}{(head is null ? string.Empty : $", last at {head}")}.";
    }

    private static SessionRecheck Entry(string head, ReviewResult result, int added, string? problem) => new(
        DateTimeOffset.UtcNow, head,
        result.Findings.Count(f => f.Status == ReviewFindings.Fixed),
        result.Findings.Count(f => (f.Status ?? ReviewFindings.Open) == ReviewFindings.Open),
        result.Findings.Count(f => f.Status == ReviewFindings.Closed),
        added, problem);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Review {SessionId}: re-checking the Send failed; tried again after the next push")]
    private static partial void LogFailed(ILogger logger, Exception exception, long sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Review {SessionId}: updating the PR after a re-check failed")]
    private static partial void LogPostFailed(ILogger logger, Exception exception, long sessionId);
}
