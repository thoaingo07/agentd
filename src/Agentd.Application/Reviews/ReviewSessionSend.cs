using Agentd.Application.AzureDevOps;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs.ValueObjects;

namespace Agentd.Application.Reviews;

/// <summary>Where a review was sent and what came of it.</summary>
/// <param name="Destination"><c>pr</c>, <c>fix</c> or <c>text</c>.</param>
/// <param name="Text">For <c>text</c>: what to copy.</param>
/// <param name="Url">For <c>pr</c>: the pull request.</param>
/// <param name="Posted">For <c>pr</c>: threads opened (findings and comments, plus the main message).</param>
/// <param name="AsPerson">For <c>pr</c>: posted under the reviewer's own Azure DevOps name (else agentd's).</param>
public sealed record ReviewSent(string Destination, string? Text, Uri? Url, int Posted, bool AsPerson);

/// <summary>
/// Send on the server (docs/architect/review-sessions.md §4): post a PR review's kept and edited findings and the comments to
/// the PR, as threads plus one main message, under the name of whoever started it when they've connected their Azure
/// DevOps (docs/architect/ado-user-delegation.md); or hand back the text to copy.
/// </summary>
public sealed class ReviewSessionSend(
    IReviewSessionStore store,
    IRepositoryRegistry repositories,
    IPullRequestService pullRequests,
    AdoOnBehalf? onBehalf = null,
    AdoActor? actor = null,
    ReviewSessionFixer? fixer = null,
    IReviewSessionPosts? posts = null,
    AdoReviewer? reviewer = null)
{
    public const string ToPullRequest = "pr";
    public const string AsText = "text";
    public const string FixIt = "fix";

    public async Task<Result<ReviewSent>> SendAsync(long id, string destination, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(id, cancellationToken).ConfigureAwait(false) is not { } session)
        {
            return DomainError.NotFound($"Review {id}");
        }

        if (session.Status is not ReviewSessionStatus.Ready)
        {
            return DomainError.Conflict(session.Status == ReviewSessionStatus.Reviewing ? $"Review {id} is still reviewing." : $"Review {id} is {session.Status.ToLowerInvariant()}.");
        }

        var comments = await store.ListCommentsAsync(id, cancellationToken).ConfigureAwait(false);
        switch (destination)
        {
            case AsText:
                await store.SetStatusAsync(id, ReviewSessionStatus.Sent, null, AsText, cancellationToken).ConfigureAwait(false);
                return new ReviewSent(AsText, ReviewFeedback.Render($"{session.BaseRef} ({session.BaseCommit?[..Math.Min(7, session.BaseCommit.Length)]})", session.Summary, session.Findings, comments),
                    null, 0, false);
            case ToPullRequest when session.PullRequestReviewId is not null:
                return DomainError.Validation("This review came from a chat `!review`: post it from its thread, so the PR gets it once and agentd keeps re-checking it.");
            case ToPullRequest when session is { Target: ReviewTargets.PullRequest, PullRequestId: { } pr }:
                return await PostAsync(session, pr, comments, cancellationToken).ConfigureAwait(false);
            case ToPullRequest:
                return DomainError.Validation("Only a pull request's review can be posted to a PR.");
            case FixIt when fixer is not null && session is { Target: ReviewTargets.PullRequest or ReviewTargets.Branch, HeadRef: { Length: > 0 } }:
                await store.SetStatusAsync(id, ReviewSessionStatus.Sent, null, ReviewSessionFixer.Running, cancellationToken).ConfigureAwait(false);
                _ = fixer.Start(id);
                return new ReviewSent(FixIt, null, null, 0, false);
            case FixIt:
                return DomainError.Validation("Fix it works on a pull request's or a branch's review.");
            default:
                return DomainError.Validation("Send it to `pr`, `fix`, or as `text`.");
        }
    }

    private async Task<Result<ReviewSent>> PostAsync(ReviewSession session, int pr, IReadOnlyList<ReviewComment> comments, CancellationToken ct)
    {
        if (RepositoryName.Create(session.Repository) is not { IsSuccess: true } name || await repositories.GetAsync(name.Value, ct).ConfigureAwait(false) is not { } repo)
        {
            return DomainError.NotFound($"Repository '{session.Repository}'");
        }

        // The reviewer account's own reviews go out as it, never as agentd or a person (review-sessions.md §11).
        var asReviewer = session.CreatedBy == ReviewOnRequest.CreatedBy;
        if (asReviewer && reviewer is null)
        {
            return DomainError.Validation("This review is the reviewer account's, and agentd can't sign in as it here.");
        }

        var person = asReviewer ? null : await PersonAsync(session.CreatedBy, ct).ConfigureAwait(false);
        var kept = ReviewFeedback.Kept(session.Findings);
        var posted = new List<ReviewFinding>();
        var threads = 0;
        int? mainThread = null;
        using (asReviewer ? reviewer!.Begin() : actor?.Begin(person))
        {
            try
            {
                foreach (var f in kept)
                {
                    var thread = await pullRequests.CreateThreadAsync(repo, pr, ReviewFindings.ThreadText(f), f.File, f.Line, ct).ConfigureAwait(false);
                    posted.Add(f with { Thread = thread, Status = ReviewFindings.Open });
                    threads++;
                }

                foreach (var c in comments)
                {
                    await pullRequests.CreateThreadAsync(repo, pr, $"💬 {c.Text.Trim()}", c.File, c.Line, ct).ConfigureAwait(false);
                    threads++;
                }

                // Findings to fix are re-checked after each push (ReviewSessionRechecker) when the Send is kept.
                var main = await pullRequests.CreateThreadAsync(repo, pr, ReviewFindings.MainMessage(new ReviewResult(session.Summary ?? string.Empty, posted), session.HeadCommit,
                    rechecks: posts is not null, ReviewFindings.PullRequestUrl(repo.AzureDevOps, pr)), null, null, ct).ConfigureAwait(false);
                mainThread = main;
                threads++;
                if (posted.Count == 0)
                {
                    // No findings: nothing to fix, so the main message is resolved as it's posted (your comments stay open).
                    await pullRequests.SetThreadStatusAsync(repo, pr, main, PullRequestThreadStatus.Fixed, ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // What's on the PR stays; the session stays Ready so it can be sent again (or as text).
                return DomainError.Validation($"Posting stopped after {threads} thread(s): {ex.Message}");
            }
        }

        await store.SetStatusAsync(session.Id, ReviewSessionStatus.Sent, null, $"{ToPullRequest}:{pr}", ct).ConfigureAwait(false);
        if (posts is not null && (posted.Count > 0 || asReviewer))
        {
            // Replies already on the PR don't count: only what people say after the Send. The reviewer account's clean review is
            // kept too: it reviews the PR's new commits until it closes.
            await posts.SetAsync(session.Id, pr, new ReviewResult(session.Summary ?? string.Empty, posted, mainThread, DateTimeOffset.UtcNow), session.HeadCommit, ct)
                .ConfigureAwait(false);
        }

        PullRequestDetails? details;
        using (asReviewer ? reviewer!.Begin() : null)
        {
            details = await pullRequests.GetAsync(repo, pr, ct).ConfigureAwait(false);
        }

        var url = details?.Url;
        return new ReviewSent(ToPullRequest, null, url, threads, person is not null);
    }

    /// <summary>The reviewer's own Azure DevOps identity when they connected it from this web login and it still works.</summary>
    private async Task<Guid?> PersonAsync(string webLogin, CancellationToken ct) =>
        onBehalf is null || actor is null ? null : await onBehalf.ForWebLoginAsync(webLogin, ct).ConfigureAwait(false);
}
