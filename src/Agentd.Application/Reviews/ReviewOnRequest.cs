using System.Collections.Concurrent;
using Agentd.Application.AzureDevOps;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Application.Reviews;

/// <summary>
/// Review on request (docs/architect/review-sessions.md §11): a person adds an organization's reviewer account to a PR, and on
/// the review monitor's next pass agentd reviews it as a review session (the rubric, the target's rules, the review step's
/// model), posts the findings as that account's threads, and votes "waiting for the author" while a finding is open, then
/// approves; its <c>agentd/review</c> status says the same for a "Status check" policy. After that the Send is re-checked after each push that has settled, and after each reply, until the PR closes
/// (<see cref="ReviewSessionRechecker"/>).
/// </summary>
public sealed partial class ReviewOnRequest(
    IReviewerAccounts accounts,
    IPullRequestService pullRequests,
    IRepositoryRegistry repositories,
    IReviewSessionStore store,
    ReviewSessionService sessions,
    ReviewSessionReviewer reviewer,
    ReviewSessionSend send,
    AdoReviewer scope,
    ILogger<ReviewOnRequest>? logger = null)
{
    /// <summary>Who started the review sessions agentd runs as a reviewer account.</summary>
    public const string CreatedBy = "agentd-reviewer";

    /// <summary>The reviewer account's recent sessions read per pass, to know which PRs it already reviewed.</summary>
    public const int RecentSessions = 500;

    /// <summary>
    /// The default of <see cref="Jobs.JobOptions.ReviewQuietPeriod"/>: how long a PR's head stays put before the reviewer account
    /// reviews the push, so a burst of pushes is reviewed once.
    /// </summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _noted = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger _logger = logger ?? NullLogger<ReviewOnRequest>.Instance;

    /// <summary>One pass: each organization's PRs its reviewer account is on, and a review for each one it hasn't reviewed yet.</summary>
    public async Task MonitorAsync(CancellationToken ct)
    {
        if (accounts.Organizations.Count == 0)
        {
            return;
        }

        var repos = await repositories.ListAsync(ct).ConfigureAwait(false);
        var mine = await store.ListAsync(CreatedBy, RecentSessions, ct).ConfigureAwait(false);
        foreach (var organization in accounts.Organizations)
        {
            ReviewerIdentity who;
            IReadOnlyList<ReviewRequest> requests;
            try
            {
                who = await accounts.WhoAsync(organization, ct).ConfigureAwait(false);
                using (scope.Begin())
                {
                    requests = await pullRequests.ListReviewRequestsAsync(organization, who.Id, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogListFailed(_logger, ex, organization);   // one organization refusing must not stop the others
                continue;
            }

            foreach (var request in requests.Where(r => !r.IsDraft))
            {
                if (Find(repos, request) is not { } repo)
                {
                    if (_noted.TryAdd($"{request.Organization}/{request.Project}/{request.Repository}", 0))
                    {
                        LogUnknownRepository(_logger, request.Organization, request.Project, request.Repository, request.PullRequestId);
                    }

                    continue;
                }

                var key = $"{repo.Name}/{request.PullRequestId}";
                var latest = mine.Where(s => s.Repository == repo.Name.Value && s.PullRequestId == request.PullRequestId).MaxBy(s => s.Id);
                var ready = latest is { Status: ReviewSessionStatus.Ready } ? latest.Id : (long?)null;   // reviewed, but a restart came before the Send
                var again = latest is { Status: ReviewSessionStatus.Failed } && latest.HeadCommit != request.SourceCommit;   // failed: once more on a new push
                if ((latest is null || ready is not null || again) && !_running.ContainsKey(key))
                {
                    _ = _running.GetOrAdd(key, k => Task.Run(async () =>
                    {
                        try
                        {
                            await ReviewAsync(repo, request, who, ready, CancellationToken.None).ConfigureAwait(false);
                        }
#pragma warning disable CA1031 // a review that fails is tried again on a new push; the monitor keeps going
                        catch (Exception ex)
#pragma warning restore CA1031
                        {
                            LogReviewFailed(_logger, ex, k);
                        }
                        finally
                        {
                            _running.TryRemove(k, out _);
                        }
                    }));
                }
            }
        }
    }

    /// <summary>The reviews running in the background (tests wait on them).</summary>
    internal Task WhenIdleAsync() => Task.WhenAll(_running.Values);

    /// <summary>Reviews the PR (or takes the finished review <paramref name="ready"/>), posts it as the reviewer account and votes.</summary>
    internal async Task ReviewAsync(Repository repo, ReviewRequest request, ReviewerIdentity who, long? ready, CancellationToken ct)
    {
        var id = ready;
        int? notice = null;
        if (id is null)
        {
            var started = await sessions.StartAsync(new StartReview(repo.Name.Value, PullRequestId: request.PullRequestId), CreatedBy, ct).ConfigureAwait(false);
            if (!started.IsSuccess)
            {
                LogNotStarted(_logger, repo.Name.Value, request.PullRequestId, started.Error!.Message);
                return;
            }

            id = started.Value!.Id;
            notice = await NoticeAsync(repo, request.PullRequestId,
                $"👀 **Reviewing this PR** at `{Short(started.Value.HeadCommit ?? request.SourceCommit)}`. My findings will be here in a few minutes.", ct).ConfigureAwait(false);
            await reviewer.Start(id.Value).ConfigureAwait(false);   // the run StartAsync began
        }

        if (await store.GetAsync(id.Value, ct).ConfigureAwait(false) is not { Status: ReviewSessionStatus.Ready } session)
        {
            // Failed: its reason is on the review's page, and a new push tries again.
            await FollowUpAsync(repo, request.PullRequestId, notice, "⚠️ The review didn't finish. I'll try again on the next push.", PullRequestThreadStatus.Active, ct).ConfigureAwait(false);
            return;
        }

        var sent = await send.SendAsync(session.Id, ReviewSessionSend.ToPullRequest, ct).ConfigureAwait(false);
        if (!sent.IsSuccess)
        {
            LogNotSent(_logger, session.Id, sent.Error!.Message);
            return;
        }

        // The review is on the PR now: the notice is resolved so it folds away.
        await FollowUpAsync(repo, request.PullRequestId, notice, null, PullRequestThreadStatus.Fixed, ct).ConfigureAwait(false);

        await VoteAsync(pullRequests, scope, repo, request.PullRequestId, who.Id, session.HeadCommit, ReviewFeedback.Kept(session.Findings), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The reviewer account's vote and review status at <paramref name="head"/>: waiting for the author and failed while any
    /// finding is open, approved and succeeded once none is (none found, or each fixed or closed).
    /// </summary>
    public static async Task VoteAsync(IPullRequestService pullRequests, AdoReviewer scope, Repository repo, int pullRequestId, Guid reviewerId,
        string? head, IEnumerable<ReviewFinding> findings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pullRequests);
        ArgumentNullException.ThrowIfNull(scope);
        var open = findings.Count(f => (f.Status ?? ReviewFindings.Open) == ReviewFindings.Open);
        using (scope.Begin())
        {
            await pullRequests.SetVoteAsync(repo, pullRequestId, reviewerId, open > 0 ? PullRequestVote.WaitingForAuthor : PullRequestVote.Approved, ct).ConfigureAwait(false);
            await pullRequests.SetReviewStatusAsync(repo, pullRequestId, head, open > 0 ? PullRequestReviewState.Failed : PullRequestReviewState.Succeeded,
                open > 0 ? $"{open} open finding(s)" : "No open findings", ct).ConfigureAwait(false);
        }
    }

    /// <summary>Posts a short notice thread on the PR as the reviewer account; null when it couldn't (the review goes on).</summary>
    private async Task<int?> NoticeAsync(Repository repo, int pullRequestId, string text, CancellationToken ct)
    {
        try
        {
            using (scope.Begin())
            {
                return await pullRequests.CreateThreadAsync(repo, pullRequestId, text, null, null, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNoticeFailed(_logger, ex, repo.Name.Value, pullRequestId);
            return null;
        }
    }

    /// <summary>Replies on the notice (when <paramref name="text"/> is given) and sets its status.</summary>
    private async Task FollowUpAsync(Repository repo, int pullRequestId, int? notice, string? text, PullRequestThreadStatus status, CancellationToken ct)
    {
        if (notice is not { } thread)
        {
            return;
        }

        try
        {
            using (scope.Begin())
            {
                if (text is not null)
                {
                    await pullRequests.ReplyAsync(repo, pullRequestId, thread, text, ct).ConfigureAwait(false);
                }

                await pullRequests.SetThreadStatusAsync(repo, pullRequestId, thread, status, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNoticeFailed(_logger, ex, repo.Name.Value, pullRequestId);
        }
    }

    internal static string Short(string? commit) => commit is { Length: > 0 } c ? c[..Math.Min(7, c.Length)] : "its head";

    /// <summary>The registered repository the PR is in: its organization, project and name.</summary>
    private static Repository? Find(IReadOnlyList<Repository> repos, ReviewRequest request) =>
        repos.FirstOrDefault(r => string.Equals(r.AzureDevOps.Organization, request.Organization, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.AzureDevOps.Project, request.Project, StringComparison.OrdinalIgnoreCase)
            && string.Equals(r.AzureDevOps.Name, request.Repository, StringComparison.OrdinalIgnoreCase));

    [LoggerMessage(Level = LogLevel.Warning, Message = "Listing the PRs {Organization}'s reviewer account is on failed; tried again next pass")]
    private static partial void LogListFailed(ILogger logger, Exception exception, string organization);

    [LoggerMessage(Level = LogLevel.Information, Message = "The reviewer account is on PR {PullRequestId} in {Organization}/{Project}/{Repository}, which isn't registered: add it to review it")]
    private static partial void LogUnknownRepository(ILogger logger, string organization, string project, string repository, int pullRequestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reviewing PR {Key} as the reviewer account failed; tried again on a new push")]
    private static partial void LogReviewFailed(ILogger logger, Exception exception, string key);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The review of {Repository} PR {PullRequestId} didn't start: {Reason}")]
    private static partial void LogNotStarted(ILogger logger, string repository, int pullRequestId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Review {SessionId} couldn't be posted as the reviewer account: {Reason}")]
    private static partial void LogNotSent(ILogger logger, long sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The reviewer account couldn't post its notice on {Repository} PR !{PullRequestId}")]
    private static partial void LogNoticeFailed(ILogger logger, Exception exception, string repository, int pullRequestId);
}
