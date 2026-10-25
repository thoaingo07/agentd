using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Reviews;
using Agentd.Domain.Messaging;
using Microsoft.Extensions.Options;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Reviews;

[TestClass]
public sealed class ReviewSessionServiceTests
{
    private readonly TestContext _t = new();
    private readonly MemoryReviewSessions _store = new();

    [TestMethod]
    public async Task A_branch_is_fetched_and_pinned_from_where_it_left_its_base()
    {
        Branch("feature/keyset", head: "h1", baseTip: "d9", mergeBase: "m1");

        var session = (await Service().StartAsync(new StartReview("sysmin", Branch: "feature/keyset"), "dev@example.com", default)).Value!;

        Assert.AreEqual((ReviewTargets.Branch, "feature/keyset", "develop", "m1", "h1"), (session.Target, session.HeadRef, session.BaseRef, session.BaseCommit, session.HeadCommit));
        Assert.AreEqual((ReviewSessionStatus.Ready, "dev@example.com", "claude-opus-5-5", "high", "deepseek"), (session.Status, session.CreatedBy, session.Model, session.Effort, session.Profile),
            "the review step's provider, fixed for the whole session");
        CollectionAssert.Contains(_t.Worktrees.Cloned, "sysmin", "fetched first: the latest branches");
        await Service().DiffAsync(session.Id, default);
        Assert.AreEqual(("m1", "h1"), _t.Worktrees.CommitDiffs.Single(), "the diff always uses the pinned commits");
    }

    [TestMethod]
    public async Task A_review_can_be_started_with_its_own_model_effort_focus_and_instructions()
    {
        Branch("feature/keyset", head: "h1", baseTip: "d9", mergeBase: "m1");

        var session = (await Service().StartAsync(new StartReview("sysmin", Branch: "feature/keyset", Model: "sonnet", Effort: "LOW", Focus: " security, tests ",
            Instructions: "the paging change matters most"), "dev@example.com", default)).Value!;
        var badModel = await Service().StartAsync(new StartReview("sysmin", Branch: "feature/keyset", Model: "gpt 4!"), "dev@example.com", default);
        var longFocus = await Service().StartAsync(new StartReview("sysmin", Branch: "feature/keyset", Focus: new string('f', 201)), "dev@example.com", default);

        Assert.AreEqual(("sonnet", "low"), (session.Model, session.Effort), "over the review step's defaults");
        Assert.AreEqual(("security, tests", "the paging change matters most"), _store.Briefs[session.Id]);
        Assert.AreEqual(("validation", "validation"), (badModel.Error!.Code, longFocus.Error!.Code));
        var prompt = ReviewSessionReviewer.Prompt(session with { Focus = "security, tests", Instructions = "the paging change matters most" }, "sysmin");
        StringAssert.Contains(prompt, "Focus on: security, tests.");
        StringAssert.EndsWith(prompt, "Instructions from dev@example.com: the paging change matters most");
        Assert.DoesNotContain("Focus on", ReviewSessionReviewer.Prompt(session, "sysmin"), "nothing asked: nothing added");
    }

    [TestMethod]
    public async Task A_pr_is_pinned_at_its_head_against_its_target()
    {
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Deploy", null, "Dev", "ai/5617-deploy", "develop", "c0ffee1234", PullRequestStatus.Active, false, new Uri("https://x/pr/3944"));
        _t.Worktrees.Commits["c0ffee1234"] = "c0ffee1234full";
        _t.Worktrees.Commits["develop"] = "d9";
        _t.Worktrees.MergeBases[("d9", "c0ffee1234full")] = "m2";

        var session = (await Service().StartAsync(new StartReview("sysmin", PullRequestId: 3944), "dev@example.com", default)).Value!;

        Assert.AreEqual((ReviewTargets.PullRequest, (int?)3944, "ai/5617-deploy", "develop", "m2", "c0ffee1234full"),
            (session.Target, session.PullRequestId, session.HeadRef, session.BaseRef, session.BaseCommit, session.HeadCommit));
    }

    [TestMethod]
    [DataRow(null, null, null, null, "Say what to review")]
    [DataRow(3944, "feature/x", null, null, "Say what to review")]
    [DataRow(null, null, null, "h1", "Say what to review")]
    [DataRow(null, "no-such", null, null, "is it pushed?")]
    public async Task A_review_needs_exactly_one_thing_that_exists(int? pr, string? branch, string? @base, string? head, string expected)
    {
        var result = await Service().StartAsync(new StartReview("sysmin", pr, branch, @base, head), "dev@example.com", default);

        StringAssert.Contains(result.Error!.Message, expected);
        Assert.IsEmpty(_store.Sessions);
    }

    [TestMethod]
    public async Task Decisions_and_comments_are_checked_and_stop_once_the_review_is_sent()
    {
        Branch("feature/keyset", head: "h1", baseTip: "d9", mergeBase: "m1");
        var id = (await Service().StartAsync(new StartReview("sysmin", Branch: "feature/keyset"), "dev@example.com", default)).Value!.Id;
        await _store.AddFindingsAsync(id, [new SessionFinding("breaks", "src/A.cs", 3, "Unbounded read", null, null)], null, default);

        var edited = await Service().DecideAsync(id, 1, FindingDecisions.Edited, "  say it plainly ", default);
        var noText = await Service().DecideAsync(id, 1, FindingDecisions.Edited, " ", default);
        var unknown = await Service().DecideAsync(id, 1, "maybe", null, default);
        var missing = await Service().DecideAsync(id, 2, FindingDecisions.Dropped, null, default);
        var comment = await Service().AddCommentAsync(id, "src/A.cs", 3, 5, "  make it config ", "dev@example.com", default);
        var badLines = await Service().AddCommentAsync(id, "src/A.cs", 5, 3, "x", "dev@example.com", default);
        var lineWithoutFile = await Service().AddCommentAsync(id, null, 3, null, "x", "dev@example.com", default);
        var notMine = await Service().DeleteCommentAsync(id, comment.Value!.Id, "lead@example.com", default);
        var reworded = await Service().UpdateCommentAsync(id, comment.Value.Id, " read it from config ", "dev@example.com", default);
        var rewordNotMine = await Service().UpdateCommentAsync(id, comment.Value.Id, "mine now", "lead@example.com", default);
        var rewordEmpty = await Service().UpdateCommentAsync(id, comment.Value.Id, " ", "dev@example.com", default);
        await _store.SetStatusAsync(id, ReviewSessionStatus.Sent, null, "pr:3944", default);
        var late = await Service().AddCommentAsync(id, null, null, null, "too late", "dev@example.com", default);
        var lateReword = await Service().UpdateCommentAsync(id, comment.Value.Id, "too late", "dev@example.com", default);

        Assert.IsTrue(edited.IsSuccess);
        Assert.AreEqual((FindingDecisions.Edited, "say it plainly"), (_store.Sessions[id].Findings[0].Decision, _store.Sessions[id].Findings[0].Edited));
        Assert.AreEqual(("validation", "validation", "not_found"), (noText.Error!.Code, unknown.Error!.Code, missing.Error!.Code));
        Assert.AreEqual(("make it config", 3, 5), (comment.Value.Text, comment.Value.Line, comment.Value.EndLine));
        Assert.AreEqual(("validation", "validation", "not_found", "conflict"), (badLines.Error!.Code, lineWithoutFile.Error!.Code, notMine.Error!.Code, late.Error!.Code));
        Assert.AreEqual(("read it from config", 3, 5), (reworded.Value!.Text, reworded.Value.Line, reworded.Value.EndLine), "rewording keeps its place");
        Assert.AreEqual(("not_found", "validation", "conflict"), (rewordNotMine.Error!.Code, rewordEmpty.Error!.Code, lateReword.Error!.Code));
    }

    [TestMethod]
    public async Task A_chat_reviews_session_waits_for_its_findings_follows_new_commits_and_ends_with_it()
    {
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Deploy", null, "Dev", "ai/deploy", "develop", "c1", PullRequestStatus.Active, false, new Uri("https://x/pr/3944"));
        Branch("c1", head: "c1", baseTip: "d9", mergeBase: "m1");
        Branch("c2", head: "c2", baseTip: "d9", mergeBase: "m2");
        var link = new Uri("https://chat.example/t1");

        var started = (await Service().StartAsync(new StartReview("sysmin", PullRequestId: 3944), "Kelvin", new ChatOrigin(link, 7), default)).Value!;
        var review = new Review(7, "sysmin", 3944, "Deploy", "Kelvin", ProviderKey.From("discord"), "t1", null, ReviewStatus.Reviewed, "c2", null, null, null, null, null,
            new ReviewResult("One bug.", [new ReviewFinding("breaks", "src/A.cs", 3, "Unbounded read", null, null)]), []);
        await Service().MirrorAsync(review, default);
        var ready = _store.Sessions[started.Id];
        await _store.SetStatusAsync(started.Id, ReviewSessionStatus.Sent, null, "text", default);
        await Service().MirrorAsync(review with { Status = ReviewStatus.Kept }, default);
        var stillSent = _store.Sessions[started.Id].Status;
        await Service().MirrorAsync(review with { Status = ReviewStatus.Closed }, default);
        await Service().MirrorAsync(review with { Id = 8 }, default);   // no session: nothing

        Assert.AreEqual((ReviewSessionStatus.Reviewing, (long?)7, link), (started.Status, started.PullRequestReviewId, started.ChatLink), "no reviewer here: the chat's fills it");
        Assert.AreEqual(("m2", "c2", ReviewSessionStatus.Ready, "One bug."), (ready.BaseCommit, ready.HeadCommit, ready.Status, ready.Summary), "new commits: the diff follows");
        Assert.AreEqual("Unbounded read", ready.Findings.Single().Title);
        Assert.AreEqual(ReviewSessionStatus.Sent, stillSent, "sent from the page stays sent");
        Assert.AreEqual(ReviewSessionStatus.Closed, _store.Sessions[started.Id].Status);
        Assert.HasCount(1, _store.Sessions);
    }

    [TestMethod]
    public async Task A_chat_reviews_session_is_posted_to_the_pr_from_its_thread_only()
    {
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Deploy", null, "Dev", "ai/deploy", "develop", "c1", PullRequestStatus.Active, false, new Uri("https://x/pr/3944"));
        Branch("c1", head: "c1", baseTip: "d9", mergeBase: "m1");
        var id = (await Service().StartAsync(new StartReview("sysmin", PullRequestId: 3944), "Kelvin", new ChatOrigin(new Uri("https://chat.example/t1"), 7), default)).Value!.Id;
        await _store.SetStatusAsync(id, ReviewSessionStatus.Ready, null, null, default);

        var send = new ReviewSessionSend(_store, _t.Registry, _t.PullRequests);
        var post = await send.SendAsync(id, ReviewSessionSend.ToPullRequest, default);
        var text = await send.SendAsync(id, ReviewSessionSend.AsText, default);

        StringAssert.Contains(post.Error!.Message, "post it from its thread");
        Assert.IsEmpty(_t.PullRequests.Threads);
        Assert.IsTrue(text.IsSuccess, "copying it is fine");
    }

    private void Branch(string name, string head, string baseTip, string mergeBase)
    {
        _t.Worktrees.Commits[name] = head;
        _t.Worktrees.Commits["develop"] = baseTip;
        _t.Worktrees.MergeBases[(baseTip, head)] = mergeBase;
    }

    private ReviewSessionService Service()
    {
        var jobs = new JobOptions();
        jobs.Steps[JobSteps.Review] = new StepModel { Model = "claude-opus-5-5", Effort = "High", Profile = "deepseek" };
        return new(_store, _t.Registry, _t.Worktrees, _t.PullRequests, Options.Create(jobs));
    }

    /// <summary>Review sessions in memory, with the routines' rules (append findings, decide in range, author-only delete).</summary>
    internal sealed class MemoryReviewSessions : IReviewSessionStore
    {
        private readonly List<ReviewComment> _comments = [];
        private readonly Dictionary<long, long> _sessionOf = [];
        private long _next;

        // Concurrent: the cross-check's reviewers write their sessions in parallel.
        public System.Collections.Concurrent.ConcurrentDictionary<long, ReviewSession> Sessions { get; } = [];

        public Task<long> InsertAsync(string repository, string target, int? pullRequestId, string? headRef, string? baseRef, string createdBy, string? model, string? effort, string? profile, CancellationToken cancellationToken)
        {
            var id = Interlocked.Increment(ref _next);
            Sessions[id] = new ReviewSession(id, repository, target, pullRequestId, headRef, baseRef, null, null, ReviewSessionStatus.Reviewing, null, model, effort, null, [], null, null, createdBy, null, default, default, Profile: profile);
            return Task.FromResult(id);
        }

        public Task<ReviewSession?> GetAsync(long id, CancellationToken cancellationToken) => Task.FromResult(Sessions.GetValueOrDefault(id));

        public Task<IReadOnlyList<ReviewSession>> ListAsync(string createdBy, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewSession>>([.. Sessions.Values.Where(s => s.CreatedBy == createdBy || s.ChatLink is not null).OrderByDescending(s => s.Id).Take(limit)]);

        public Task<IReadOnlyList<ReviewSession>> ListByStatusAsync(string status, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewSession>>([.. Sessions.Values.Where(s => s.Status == status).OrderBy(s => s.Id)]);

        public Task SetBriefAsync(long id, string? focus, string? instructions, CancellationToken cancellationToken)
        {
            Briefs[id] = (focus, instructions);
            return Task.CompletedTask;
        }

        public Dictionary<long, (string? Focus, string? Instructions)> Briefs { get; } = [];

        public Task<ReviewSession?> FindByPullRequestReviewAsync(long pullRequestReviewId, CancellationToken cancellationToken) =>
            Task.FromResult(Sessions.Values.SingleOrDefault(s => s.PullRequestReviewId == pullRequestReviewId));

        public Task LinkChatAsync(long id, Uri? chatLink, long? pullRequestReviewId, CancellationToken cancellationToken)
        {
            Sessions[id] = Sessions[id] with { ChatLink = chatLink, PullRequestReviewId = pullRequestReviewId };
            return Task.CompletedTask;
        }

        public Task SetGuideAsync(long id, ReviewGuide guide, CancellationToken cancellationToken)
        {
            Sessions[id] = Sessions[id] with { Guide = guide };
            return Task.CompletedTask;
        }

        public Task<int> SetFindingsAsync(long id, IReadOnlyList<SessionFinding> findings, string? summary, CancellationToken cancellationToken)
        {
            var old = Sessions[id].Findings;
            Sessions[id] = Sessions[id] with
            {
                Findings = [.. findings.Select(f => old.FirstOrDefault(o => o.Title == f.Title && o.File == f.File) is { } o ? f with { Decision = o.Decision, Edited = o.Edited } : f)],
                Summary = summary ?? Sessions[id].Summary,
            };
            return Task.FromResult(Sessions[id].Findings.Count);
        }

        public Task PinAsync(long id, string baseCommit, string headCommit, string? worktree, CancellationToken cancellationToken)
        {
            Sessions[id] = Sessions[id] with { BaseCommit = baseCommit, HeadCommit = headCommit, Worktree = worktree };
            return Task.CompletedTask;
        }

        public Task SetStatusAsync(long id, string status, string? reason, string? sentTo, CancellationToken cancellationToken)
        {
            Sessions[id] = Sessions[id] with { Status = status, Error = reason, SentTo = sentTo ?? Sessions[id].SentTo };
            return Task.CompletedTask;
        }

        public Task<int> AddFindingsAsync(long id, IReadOnlyList<SessionFinding> findings, string? summary, CancellationToken cancellationToken)
        {
            Sessions[id] = Sessions[id] with { Findings = [.. Sessions[id].Findings, .. findings], Summary = summary ?? Sessions[id].Summary };
            return Task.FromResult(Sessions[id].Findings.Count);
        }

        public Task<bool> DecideAsync(long id, int index, string decision, string? edited, CancellationToken cancellationToken)
        {
            var findings = Sessions[id].Findings.ToList();
            if (index < 0 || index >= findings.Count)
            {
                return Task.FromResult(false);
            }

            findings[index] = findings[index] with { Decision = decision, Edited = edited };
            Sessions[id] = Sessions[id] with { Findings = findings };
            return Task.FromResult(true);
        }

        public Task<long> AddCommentAsync(long sessionId, string? file, int? line, int? endLine, string text, string author, CancellationToken cancellationToken)
        {
            var id = ++_next;
            _comments.Add(new ReviewComment(id, file, line, endLine, text, author, default));
            _sessionOf[id] = sessionId;
            return Task.FromResult(id);
        }

        public Task<bool> DeleteCommentAsync(long sessionId, long commentId, string author, CancellationToken cancellationToken) =>
            Task.FromResult(_sessionOf.GetValueOrDefault(commentId) == sessionId && _comments.RemoveAll(c => c.Id == commentId && c.Author == author) > 0);

        public Task<bool> UpdateCommentAsync(long sessionId, long commentId, string author, string text, CancellationToken cancellationToken)
        {
            var i = _comments.FindIndex(c => c.Id == commentId && c.Author == author && _sessionOf[c.Id] == sessionId);
            if (i >= 0)
            {
                _comments[i] = _comments[i] with { Text = text };
            }

            return Task.FromResult(i >= 0);
        }

        public Task<IReadOnlyList<ReviewComment>> ListCommentsAsync(long sessionId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewComment>>([.. _comments.Where(c => _sessionOf[c.Id] == sessionId)]);

        public Task<long> AddAskAsync(long sessionId, string? file, int? line, int? endLine, string question, string author, long? threadId, CancellationToken cancellationToken)
        {
            lock (Asks)
            {
                if (threadId is { } t)
                {
                    if (Asks.FirstOrDefault(a => a.Session == sessionId && a.Ask.Id == t && a.Ask.ThreadId is null).Ask is not { } root)
                    {
                        return Task.FromResult(IReviewSessionStore.NoThread);
                    }

                    if (Asks.Any(a => (a.Ask.Id == t || a.Ask.ThreadId == t) && a.Ask.Answer is null))
                    {
                        return Task.FromResult(IReviewSessionStore.ThreadBusy);
                    }

                    (file, line, endLine) = (root.File, root.Line, root.EndLine);
                }

                var id = ++_next;
                Asks.Add((sessionId, new ReviewAsk(id, file, line, endLine, question, null, author, default, null, threadId, threadId is null ? Guid.NewGuid() : null)));
                return Task.FromResult(id);
            }
        }

        public Task SetAskSessionAsync(long threadId, Guid session, CancellationToken cancellationToken)
        {
            lock (Asks)
            {
                var i = Asks.FindIndex(a => a.Ask.Id == threadId);
                Asks[i] = (Asks[i].Session, Asks[i].Ask with { AgentSession = session });
            }

            return Task.CompletedTask;
        }

        public Task AnswerAsync(long askId, string answer, CancellationToken cancellationToken)
        {
            lock (Asks)
            {
                var i = Asks.FindIndex(a => a.Ask.Id == askId);
                Asks[i] = (Asks[i].Session, Asks[i].Ask with { Answer = answer, AnsweredAt = DateTimeOffset.UnixEpoch });
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewAsk>> ListAsksAsync(long sessionId, CancellationToken cancellationToken)
        {
            lock (Asks)
            {
                return Task.FromResult<IReadOnlyList<ReviewAsk>>([.. Asks.Where(a => a.Session == sessionId).Select(a => a.Ask)]);
            }
        }

        public List<(long Session, ReviewAsk Ask)> Asks { get; } = [];
    }
}
