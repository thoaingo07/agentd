using System.Security.Claims;
using Agentd.Application.Reviews;
using Agentd.Bff.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Agentd.Bff.Endpoints;

/// <summary><c>/api/reviews</c>: review sessions on the server (docs/architect/review-sessions.md §6).</summary>
public static class ReviewSessionEndpoints
{
    public static RouteGroupBuilder MapReviewSessions(this RouteGroupBuilder api)
    {
        var reviews = api.MapGroup("/reviews");

        reviews.MapPost("/", async (StartReviewRequest? body, ClaimsPrincipal user, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.StartAsync(new StartReview(body?.Repo ?? string.Empty, body?.PullRequestId, body?.Branch, body?.Base, body?.Head,
                body?.Model, body?.Effort, body?.Focus, body?.Instructions), AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(s => TypedResults.Created($"/api/reviews/{s.Id}", ReviewSessionVm.From(s))))
            .WithName("StartReview").Produces<ReviewSessionVm>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);

        reviews.MapGet("/", async (ClaimsPrincipal user, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            TypedResults.Ok((await service.ListAsync(AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false)).Select(ReviewSessionVm.From).ToList()))
            .WithName("ListReviews");

        reviews.MapGet("/pull-requests", async ([FromServices] OpenPullRequests open, CancellationToken ct) =>
            TypedResults.Ok(OpenPullRequestsVm.From(await open.ListAsync(ct).ConfigureAwait(false))))
            .WithName("ListOpenPullRequests");

        reviews.MapGet("/{id:long}", async Task<IResult> (long id, [FromServices] ReviewSessionService service, [FromServices] IReviewSessionPosts? posts, CancellationToken ct) =>
            await service.GetAsync(id, ct).ConfigureAwait(false) is { } view
                ? TypedResults.Ok(ReviewSessionDetailVm.From(view) with { OnPullRequest = posts is null ? null : PostedVm.From(await posts.GetAsync(id, ct).ConfigureAwait(false)) })
                : TypedResults.NotFound())
            .WithName("GetReview").Produces<ReviewSessionDetailVm>().Produces(StatusCodes.Status404NotFound);

        reviews.MapGet("/{id:long}/diff", async (long id, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.DiffAsync(id, ct).ConfigureAwait(false)).ToHttpResult(d => TypedResults.Ok(new ReviewDiffVm(d.BaseRef, d.HeadRef, d.Files, d.UnifiedDiff, d.Truncated))))
            .WithName("GetReviewDiff").Produces<ReviewDiffVm>().ProducesProblem(StatusCodes.Status404NotFound);

        // Search beyond the diff (review-sessions.md §2): file names or text across the repository at the head commit.
        reviews.MapGet("/{id:long}/search", async Task<IResult> (long id, string? q, string? kind, bool? ignoreCase, int? limit, [FromServices] ReviewSearch search, CancellationToken ct) =>
        {
            var size = limit ?? 50;
            if (kind is null or "file")
            {
                return (await search.FilesAsync(id, q ?? string.Empty, size, ct).ConfigureAwait(false)).ToHttpResult(f => TypedResults.Ok(new ReviewSearchVm(f, [])));
            }

            return kind == "text"
                ? (await search.TextAsync(id, q ?? string.Empty, ignoreCase ?? true, size, ct).ConfigureAwait(false))
                    .ToHttpResult(h => TypedResults.Ok(new ReviewSearchVm([], [.. h.Select(x => new ReviewSearchHitVm(x.Path, x.Line, x.Snippet, x.MatchStart, x.MatchLength))])))
                : Agentd.Domain.Common.DomainError.Validation("kind is file or text.").ToProblem();
        }).WithName("SearchReview").Produces<ReviewSearchVm>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        // A whole file, read-only: at the head commit, or at the base (ref=base) for a file the change deletes.
        reviews.MapGet("/{id:long}/file", async Task<IResult> (long id, string? path, [FromQuery(Name = "ref")] string? at, [FromServices] ReviewSearch search, CancellationToken ct) =>
            at is not (null or "head" or "base")
                ? Agentd.Domain.Common.DomainError.Validation("ref is head or base.").ToProblem()
                : (await search.FileAsync(id, path ?? string.Empty, ct, atBase: at == "base").ConfigureAwait(false)).ToHttpResult(f => TypedResults.Ok(new ReviewFileVm(f.Path, f.Text, f.Truncated, f.Binary))))
            .WithName("GetReviewFile").Produces<ReviewFileVm>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapPut("/{id:long}/findings/{number:int}", async (long id, int number, DecisionRequest? body, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.DecideAsync(id, number, body?.Decision ?? string.Empty, body?.Text, ct).ConfigureAwait(false)).ToHttpResult(_ => TypedResults.NoContent()))
            .WithName("DecideReviewFinding").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapPost("/{id:long}/comments", async (long id, CommentRequest? body, ClaimsPrincipal user, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.AddCommentAsync(id, body?.File, body?.Line, body?.EndLine, body?.Text ?? string.Empty, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(c => TypedResults.Created($"/api/reviews/{id}/comments/{c.Id}", ReviewCommentVm.From(c))))
            .WithName("AddReviewComment").Produces<ReviewCommentVm>(StatusCodes.Status201Created).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapPut("/{id:long}/comments/{commentId:long}", async (long id, long commentId, CommentRequest? body, ClaimsPrincipal user, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.UpdateCommentAsync(id, commentId, body?.Text ?? string.Empty, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(c => TypedResults.Ok(ReviewCommentVm.From(c))))
            .WithName("UpdateReviewComment").Produces<ReviewCommentVm>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapDelete("/{id:long}/comments/{commentId:long}", async (long id, long commentId, ClaimsPrincipal user, [FromServices] ReviewSessionService service, CancellationToken ct) =>
            (await service.DeleteCommentAsync(id, commentId, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false)).ToHttpResult(_ => TypedResults.NoContent()))
            .WithName("DeleteReviewComment").Produces(StatusCodes.Status204NoContent).ProducesProblem(StatusCodes.Status404NotFound);

        reviews.MapPost("/{id:long}/asks", async (long id, CommentRequest? body, ClaimsPrincipal user, [FromServices] ReviewSessionAsks asks, CancellationToken ct) =>
            (await asks.AskAsync(id, body?.File, body?.Line, body?.EndLine, body?.Text ?? string.Empty, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(a => TypedResults.Accepted($"/api/reviews/{id}", ReviewAskVm.From(a))))
            .WithName("AskAboutReview").Produces<ReviewAskVm>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound);

        reviews.MapPost("/{id:long}/asks/{threadId:long}/follow-ups", async (long id, long threadId, CommentRequest? body, ClaimsPrincipal user, [FromServices] ReviewSessionAsks asks, CancellationToken ct) =>
            (await asks.FollowUpAsync(id, threadId, body?.Text ?? string.Empty, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(a => TypedResults.Accepted($"/api/reviews/{id}", ReviewAskVm.From(a))))
            .WithName("FollowUpReviewAsk").Produces<ReviewAskVm>(StatusCodes.Status202Accepted).ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapPost("/{id:long}/asks/{threadId:long}/draft", async (long id, long threadId, ClaimsPrincipal user, [FromServices] ReviewSessionAsks asks, CancellationToken ct) =>
            (await asks.DraftAsync(id, threadId, AdoConnectEndpoints.Login(user), ct).ConfigureAwait(false))
                .ToHttpResult(a => TypedResults.Accepted($"/api/reviews/{id}", ReviewAskVm.From(a))))
            .WithName("DraftReviewComment").Produces<ReviewAskVm>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        reviews.MapPost("/{id:long}/send", async (long id, SendRequest? body, [FromServices] ReviewSessionSend send, CancellationToken ct) =>
            (await send.SendAsync(id, body?.Destination ?? string.Empty, ct).ConfigureAwait(false))
                .ToHttpResult(s => TypedResults.Ok(new ReviewSentVm(s.Destination, s.Text, s.Url, s.Posted, s.AsPerson))))
            .WithName("SendReview").Produces<ReviewSentVm>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);

        return api;
    }

    /// <param name="Destination"><c>pr</c> (a PR's review: post it there) or <c>text</c> (copy it).</param>
    public sealed record SendRequest(string? Destination);

    /// <param name="Repo">A registered repository.</param>
    /// <param name="PullRequestId">Review this PR…</param>
    /// <param name="Branch">…or this branch (against its base, or <paramref name="Base"/>)…</param>
    /// <param name="Base">…or from this commit (with <paramref name="Head"/>); for a branch, what it's compared with.</param>
    /// <param name="Head">…to this commit.</param>
    /// <param name="Model">The reviewer's model; none = the review step's default.</param>
    /// <param name="Effort">low, medium, high, xhigh or max; none = the default.</param>
    /// <param name="Focus">What to look at most, e.g. "security, tests".</param>
    /// <param name="Instructions">Anything else for the reviewer.</param>
    public sealed record StartReviewRequest(string? Repo, int? PullRequestId, string? Branch, string? Base, string? Head,
        string? Model = null, string? Effort = null, string? Focus = null, string? Instructions = null);

    /// <param name="Decision">kept, dropped or edited.</param>
    /// <param name="Text">The new text, for edited.</param>
    public sealed record DecisionRequest(string? Decision, string? Text);

    /// <param name="File">The file (none: the whole change).</param>
    /// <param name="Line">The first line.</param>
    /// <param name="EndLine">The last line.</param>
    /// <param name="Text">The comment, or the question (Ask).</param>
    public sealed record CommentRequest(string? File, int? Line, int? EndLine, string? Text);
}

/// <summary>A finding and the person's decision about it.</summary>
public sealed record ReviewFindingVm(int Number, string Severity, string? File, int? Line, string Title, string? Detail, string? Suggestion, string Decision, string? Edited,
    string? Area, string? Confidence, string? Rule);

/// <summary>A review session: what it looks at (pinned commits), its state, the reviewer's summary and findings.</summary>
public sealed record ReviewSessionVm(
    long Id, string Repo, string Target, int? PullRequestId, string? HeadRef, string? BaseRef, string? BaseCommit, string? HeadCommit,
    string Status, string? Error, string? Model, string? Effort, string? Summary, IReadOnlyList<ReviewFindingVm> Findings, string CreatedBy,
    string? SentTo, DateTimeOffset CreatedAt, Uri? ChatLink, bool PostsFromChat, ReviewGuide? Guide)
{
    public static ReviewSessionVm From(ReviewSession s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.Id, s.Repository, s.Target, s.PullRequestId, s.HeadRef, s.BaseRef, s.BaseCommit, s.HeadCommit, s.Status, s.Error, s.Model, s.Effort,
            s.Summary, [.. s.Findings.Select((f, i) => new ReviewFindingVm(i + 1, f.Severity, f.File, f.Line, f.Title, f.Detail, f.Suggestion, f.Decision, f.Edited, f.Area, f.Confidence, f.Rule))],
            s.CreatedBy, s.SentTo, s.CreatedAt, s.ChatLink, s.PullRequestReviewId is not null, s.Guide);
    }
}

public sealed record ReviewCommentVm(long Id, string? File, int? Line, int? EndLine, string Text, string Author, DateTimeOffset CreatedAt)
{
    public static ReviewCommentVm From(ReviewComment c)
    {
        ArgumentNullException.ThrowIfNull(c);
        return new(c.Id, c.File, c.Line, c.EndLine, c.Text, c.Author, c.CreatedAt);
    }
}

/// <summary>A question and its answer; <c>threadId</c> names the thread's first question (none: this one starts a thread).</summary>
public sealed record ReviewAskVm(long Id, string? File, int? Line, int? EndLine, string Question, string? Answer, string Author, DateTimeOffset AskedAt, long? ThreadId)
{
    public static ReviewAskVm From(ReviewAsk a)
    {
        ArgumentNullException.ThrowIfNull(a);
        return new(a.Id, a.File, a.Line, a.EndLine, a.Question, a.Answer, a.Author, a.AskedAt, a.ThreadId);
    }
}

/// <summary>
/// A Send to a PR as it stands: each posted finding's status (<c>open</c>, <c>fixed</c>, <c>closed</c>) and the re-checks after
/// pushes, newest last. <c>done</c> once the PR completed or was abandoned.
/// </summary>
public sealed record PostedVm(int PullRequestId, string? Head, bool Done, IReadOnlyList<PostedFindingVm> Findings, IReadOnlyList<SessionRecheck> Rechecks)
{
    public static PostedVm? From(ReviewSessionPost? p) => p is null ? null : new(p.PullRequestId, p.Head, p.Done,
        [.. p.Posted.Findings.Select(f => new PostedFindingVm(f.Severity, f.Title, f.File, f.Line, f.Status ?? ReviewFindings.Open, f.Area))], p.Rechecks);
}

/// <summary>A posted finding and its status on the PR.</summary>
public sealed record PostedFindingVm(string Severity, string Title, string? File, int? Line, string Status, string? Area);

/// <summary>A session with its comments and questions, as the review page shows it; <c>onPullRequest</c> once it was sent to a PR with findings.</summary>
public sealed record ReviewSessionDetailVm(ReviewSessionVm Session, IReadOnlyList<ReviewCommentVm> Comments, IReadOnlyList<ReviewAskVm> Asks, PostedVm? OnPullRequest = null)
{
    public static ReviewSessionDetailVm From(ReviewSessionView v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return new(ReviewSessionVm.From(v.Session), [.. v.Comments.Select(ReviewCommentVm.From)],
            [.. v.Asks.Select(ReviewAskVm.From)]);
    }
}

/// <summary>What Send did: the text to copy, or the PR it was posted to (under your name when <c>asPerson</c>).</summary>
public sealed record ReviewSentVm(string Destination, string? Text, Uri? Url, int Posted, bool AsPerson);

/// <summary>The pinned change; <c>unifiedDiff</c> is null when it's too big (only the file list).</summary>
public sealed record ReviewDiffVm(string BaseCommit, string HeadCommit, IReadOnlyList<string> Files, string? UnifiedDiff, bool Truncated);

/// <summary>A search's results: matching file paths (<c>kind=file</c>) or matching lines (<c>kind=text</c>).</summary>
public sealed record ReviewSearchVm(IReadOnlyList<string> Files, IReadOnlyList<ReviewSearchHitVm> Hits);

/// <summary>A matching line: its file and 1-based line, a snippet, and where the match sits in the snippet.</summary>
public sealed record ReviewSearchHitVm(string Path, int Line, string Snippet, int MatchStart, int MatchLength);

/// <summary>A file at the review's head commit, read-only; <c>truncated</c>: cut at 512 KB (empty past 8 MB); <c>binary</c>: not shown.</summary>
public sealed record ReviewFileVm(string Path, string Text, bool Truncated, bool Binary);

/// <summary>The registered repositories' active PRs, newest first; <c>failed</c>: repositories that couldn't be read.</summary>
public sealed record OpenPullRequestsVm(IReadOnlyList<OpenPullRequestVm> Items, IReadOnlyList<RepositoryProblemVm> Failed, DateTimeOffset FetchedAt)
{
    internal static OpenPullRequestsVm From(OpenPullRequestList list) => new(
        [.. list.Items.Select(i => new OpenPullRequestVm(i.Repo, i.PullRequest.Id, i.PullRequest.Title, i.PullRequest.Author, i.PullRequest.SourceBranch,
            i.PullRequest.TargetBranch, i.PullRequest.IsDraft, i.PullRequest.CreatedAt, i.PullRequest.Url))],
        [.. list.Failed.Select(f => new RepositoryProblemVm(f.Repo, f.Reason))],
        list.FetchedAt);
}

/// <summary>An active PR.</summary>
public sealed record OpenPullRequestVm(string Repo, int Id, string Title, string Author, string SourceBranch, string TargetBranch, bool IsDraft, DateTimeOffset CreatedAt, Uri Url);

/// <summary>A repository whose PRs couldn't be listed, and why.</summary>
public sealed record RepositoryProblemVm(string Repo, string Reason);
