using System.Collections.Concurrent;
using System.Text;
using Agentd.Application.AzureDevOps;
using Agentd.Application.Ideas;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Reviews;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Agentd.Application.Tests.AzureDevOps.AdoConnectionsTests;
using static Agentd.Application.Tests.Reviews.ReviewSessionServiceTests;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Reviews;

/// <summary>A review page's Send is re-checked after pushes (review-sessions.md §4), like a chat !review.</summary>
[TestClass]
public sealed class ReviewSessionRecheckerTests
{
    private static readonly Guid s_dev = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private readonly TestContext _t = new();
    private readonly MemoryReviewSessions _store = new();
    private readonly MemoryConnections _connections = new();
    private readonly AdoActor _actor = new();
    private readonly Posts _posts = new();
    private readonly Agent _agent = new();

    private const string FirstFixed = """
        Checked the push.

        ```review-recheck
        {"findings":[{"n":1,"status":"fixed","reply":null},{"n":2,"status":"open","reply":"the migration still has no down script."}],
         "new":[{"severity":"performance","file":"src/Sync.cs","line":70,"title":"Chunk size read per row","detail":"Read it once."}]}
        ```
        """;

    [TestMethod]
    public async Task A_sent_review_is_kept_and_its_main_message_says_its_rechecked()
    {
        var id = await SentAsync();

        var post = _posts.Rows[id];
        Assert.AreEqual((3944, "h1"), (post.PullRequestId, post.Head));
        CollectionAssert.AreEqual(new int?[] { 101, 102 }, post.Posted.Findings.Select(f => f.Thread).ToArray(), "each kept finding with its thread");
        Assert.AreEqual(104, post.Posted.MainThread, "after the comment's thread");
        StringAssert.Contains(_t.PullRequests.Threads.Last().Text, "agentd checks again after every push");
    }

    [TestMethod]
    public async Task A_push_that_doesnt_touch_a_finding_leaves_its_thread_alone()
    {
        await SentAsync();
        Push("h2aaaaaa");   // changes src/A.cs only
        _agent.Replies.Enqueue("""
            ```review-recheck
            {"findings":[{"n":1,"status":"open","reply":"still reads every row."},{"n":2,"status":"fixed"}]}
            ```
            """);

        await RecheckAsync();

        Assert.IsFalse(_t.PullRequests.Replies.Any(r => r.Thread == 101), "no \"still open\" on src/Sync.cs's thread: the push didn't touch it");
        Assert.IsTrue(_t.PullRequests.Replies.Any(r => r.Thread == 102), "a fixed one is still thanked");
    }

    [TestMethod]
    public async Task A_push_is_rechecked_under_the_reviewers_name_and_the_pr_and_page_follow()
    {
        var id = await SentAsync();
        Push("h2aaaaaa");
        _agent.Replies.Enqueue(FirstFixed);

        await RecheckAsync();

        var turn = _agent.Turns.Single();
        Assert.AreEqual((ThreadTurnKind.ReviewSession, false), (turn.Kind, turn.Resume), "a fresh session on the new head");
        StringAssert.Contains(turn.Prompt, "last checked at h1");
        StringAssert.Contains(turn.Prompt, "Large tables.", "a fresh session gets each finding's text");
        Assert.AreEqual(("review-session-" + id, "h2aaaaaa"), _t.Worktrees.CheckedOutCommits.Last());
        Assert.AreEqual((101, "✅ Fixed in `h2aaaaa`. Thanks for sorting it out!"), (_t.PullRequests.Replies[0].Thread, _t.PullRequests.Replies[0].Text));
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[101]);
        Assert.AreEqual((102, "Still open in `h2aaaaa`: the migration still has no down script."), (_t.PullRequests.Replies[1].Thread, _t.PullRequests.Replies[1].Text));
        StringAssert.StartsWith(_t.PullRequests.Threads.Last().Text, "Major · **Chunk size read per row**", "a new problem gets its thread");
        Assert.AreEqual(s_dev, _t.PullRequests.ThreadsAs.Last(), "under the reviewer's own name");
        StringAssert.StartsWith(_t.PullRequests.Edited[104], "**Review** · 3 finding(s): 2 open, 1 fixed · checked at h2aaaaa");
        Assert.IsFalse(_t.PullRequests.ThreadStatus.ContainsKey(104), "findings open: the main message stays active");

        var post = _posts.Rows[id];
        Assert.AreEqual("h2aaaaaa", post.Head);
        Assert.AreEqual((1, 2, 0, 1, (string?)null), (post.Rechecks[0].Fixed, post.Rechecks[0].Open, post.Rechecks[0].Closed, post.Rechecks[0].Added, post.Rechecks[0].Problem));

        await RecheckAsync();
        Assert.HasCount(1, _agent.Turns, "nothing new: no second re-check");
    }

    [TestMethod]
    public async Task Everything_fixed_resolves_the_main_message_and_a_reply_brings_the_next_recheck()
    {
        var id = await SentAsync();
        _t.PullRequests.Comments.Add(new PullRequestComment(102, 2, "Dev One", "Added the down script.", "/db/m.sql", 1, "active", DateTimeOffset.UtcNow.AddMinutes(1)));
        _agent.Replies.Enqueue("""
            ```review-recheck
            {"findings":[{"n":1,"status":"fixed"},{"n":2,"status":"closed","reply":"Right, it's reversible now."}]}
            ```
            """);

        await RecheckAsync();

        StringAssert.Contains(_agent.Turns.Single().Prompt, "reply from Dev One: Added the down script.");
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[102], "an accepted push-back is resolved too");
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[104], "nothing open: resolved");
        StringAssert.Contains(_t.PullRequests.Edited[104], "all resolved ✅");
        Assert.IsTrue(ReviewFindings.AllResolved(_posts.Rows[id].Posted));

        Push("h3bbbbbb");
        await RecheckAsync();
        Assert.HasCount(1, _agent.Turns, "all resolved: a push isn't re-checked");
    }

    [TestMethod]
    public async Task A_completed_pr_ends_the_rechecks_and_an_unreadable_reply_waits_for_the_next_push()
    {
        var id = await SentAsync();
        Push("h2aaaaaa");
        _agent.Replies.Enqueue("I looked but forgot the block.");

        await RecheckAsync();

        var problem = _posts.Rows[id].Rechecks.Single();
        StringAssert.Contains(problem.Problem, "review-recheck");
        Assert.AreEqual("h2aaaaaa", _posts.Rows[id].Head, "not tried again at the same head");
        Assert.IsEmpty(_t.PullRequests.Replies);

        _t.PullRequests.Details[3944] = _t.PullRequests.Details[3944] with { Status = PullRequestStatus.Completed, SourceCommit = "h9" };
        await RecheckAsync();
        Assert.IsTrue(_posts.Rows[id].Done);
        Assert.HasCount(1, _agent.Turns);
    }

    private const string AllRechecked = """
        ```review-recheck
        {"findings":[{"n":1,"status":"fixed","reply":null},{"n":2,"status":"open","reply":null}]}
        ```
        """;

    [TestMethod]
    public async Task A_recheck_that_couldnt_update_the_pr_isnt_done_and_is_tried_again_later()
    {
        var id = await ReviewerSentAsync();
        Push("h2aaaaaa");
        _t.PullRequests.FailReply = text => text.StartsWith('✅');
        _agent.Replies.Enqueue(AllRechecked);

        await SettledRecheckAsync();

        var kept = _posts.Rows[id];
        Assert.AreEqual("h1", kept.Head, "the push isn't done");
        Assert.AreNotEqual(ReviewFindings.Fixed, kept.Posted.Findings[0].Status, "the PR doesn't say fixed, so neither does the record");
        StringAssert.Contains(kept.Rechecks.Single().Problem, "1 update(s) to the PR failed");
        Assert.IsEmpty(_t.PullRequests.Votes, "the vote waits for the PR to be up to date");

        _t.PullRequests.FailReply = null;
        await RecheckAsync();
        Assert.HasCount(1, _agent.Turns, "each try is a whole turn, so it waits");

        _t.Clock.UtcNow += ReviewSessionRechecker.PostRetryDelay;
        _agent.Replies.Enqueue(AllRechecked);
        await RecheckAsync();

        Assert.HasCount(2, _agent.Turns);
        Assert.AreEqual("h2aaaaaa", _posts.Rows[id].Head);
        Assert.AreEqual(ReviewFindings.Fixed, _posts.Rows[id].Posted.Findings[0].Status);
        Assert.IsTrue(_t.PullRequests.Replies.Any(r => r.Text.StartsWith('✅')), "the author sees the fix");
        Assert.AreEqual(1, _t.PullRequests.Replies.Count(r => r.Text.StartsWith("🔄", StringComparison.Ordinal)), "new commits are announced once");
        Assert.HasCount(1, _t.PullRequests.Votes);
    }

    [TestMethod]
    public async Task A_recheck_that_never_reaches_the_pr_moves_on_after_its_last_try()
    {
        var id = await ReviewerSentAsync();
        Push("h2aaaaaa");
        _t.PullRequests.FailReply = text => text.StartsWith('✅');
        _agent.Replies.Enqueue(AllRechecked);
        await SettledRecheckAsync();

        for (var tryNumber = 2; tryNumber <= ReviewSessionRechecker.MaxPostTries; tryNumber++)
        {
            _t.Clock.UtcNow += ReviewSessionRechecker.PostRetryDelay;
            _agent.Replies.Enqueue(AllRechecked);
            await RecheckAsync();
        }

        Assert.AreEqual("h2aaaaaa", _posts.Rows[id].Head, "not tried forever");
        Assert.AreNotEqual(ReviewFindings.Fixed, _posts.Rows[id].Posted.Findings[0].Status, "still what the PR shows");
        Assert.HasCount(ReviewSessionRechecker.MaxPostTries, _agent.Turns);

        _t.Clock.UtcNow += ReviewSessionRechecker.PostRetryDelay;
        await RecheckAsync();
        Assert.HasCount(ReviewSessionRechecker.MaxPostTries, _agent.Turns);
    }

    [TestMethod]
    public async Task No_turn_is_spent_while_the_reviewer_account_cant_sign_in()
    {
        var id = await ReviewerSentAsync();
        Push("h2aaaaaa");
        _accounts.Failure = new InvalidOperationException("ClientSecret isn't set.");

        await SettledRecheckAsync();
        await Task.Delay(50);

        Assert.IsEmpty(_agent.Turns);
        Assert.AreEqual("h1", _posts.Rows[id].Head, "the push still waits");

        _accounts.Failure = null;
        _agent.Replies.Enqueue(AllRechecked);
        await RecheckAsync();

        Assert.HasCount(1, _agent.Turns, "picked up once it can");
        Assert.AreEqual("h2aaaaaa", _posts.Rows[id].Head);
    }

    [TestMethod]
    public async Task Without_kept_findings_nothing_is_kept_to_recheck()
    {
        var id = await ReadyAsync();
        await _store.DecideAsync(id, 0, FindingDecisions.Dropped, null, default);
        await _store.DecideAsync(id, 2, FindingDecisions.Dropped, null, default);

        await Send().SendAsync(id, ReviewSessionSend.ToPullRequest, default);

        Assert.IsFalse(_posts.Rows.ContainsKey(id));
    }

    [TestMethod]
    public async Task The_reviewer_accounts_review_is_rechecked_as_it_once_a_push_settles_and_its_vote_follows_the_open_findings()
    {
        var id = await ReviewerSentAsync();
        Push("h2aaaaaa");
        _agent.Replies.Enqueue(FirstFixed);

        await RecheckAsync();
        _t.Clock.UtcNow += TimeSpan.FromMinutes(3);
        Push("h3bbbbbb");
        await RecheckAsync();
        _t.Clock.UtcNow += TimeSpan.FromMinutes(4);
        await RecheckAsync();
        Assert.IsEmpty(_agent.Turns, "a push is reviewed once the head stays put for 5 minutes, and another push starts it again");

        _t.Clock.UtcNow += TimeSpan.FromMinutes(1);
        await RecheckAsync();

        Assert.AreEqual("h3bbbbbb", _posts.Rows[id].Head, "the burst is reviewed once, at its last push");
        var notice = _t.PullRequests.Replies.Single(r => r.Text.StartsWith("🔄", StringComparison.Ordinal));
        Assert.AreEqual((_posts.Rows[id].Posted.MainThread!.Value, "🔄 **New commits**: re-checking at `h3bbbbb` (last checked at `h1`)."), (notice.Thread, notice.Text), "said on the main message, once, when it starts");
        Assert.IsTrue(_t.PullRequests.ThreadsAs.All(a => a == s_asReviewer), "the new finding's thread too");
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[_posts.Rows[id].Posted.Findings[0].Thread!.Value]);
        Assert.AreEqual((3944, OneReviewer.Id, PullRequestVote.WaitingForAuthor), _t.PullRequests.Votes.Single(), "No rollback is still open");
    }

    [TestMethod]
    public async Task The_quiet_period_before_the_reviewer_accounts_recheck_is_a_setting()
    {
        await ReviewerSentAsync(new JobOptions { ReviewQuietPeriod = TimeSpan.FromMinutes(1) });
        Push("h2aaaaaa");
        _agent.Replies.Enqueue(FirstFixed);

        await RecheckAsync();
        _t.Clock.UtcNow += TimeSpan.FromSeconds(59);
        await RecheckAsync();
        Assert.IsEmpty(_agent.Turns, "not before the head has stayed put for the configured minute");

        _t.Clock.UtcNow += TimeSpan.FromSeconds(1);
        await RecheckAsync();
        Assert.HasCount(1, _agent.Turns, "re-checked once the minute is up, not after the default 5");
    }

    [TestMethod]
    public async Task The_reviewer_account_keeps_reviewing_new_commits_once_everything_is_resolved()
    {
        var id = await ReviewerSentAsync();
        _agent.Replies.Enqueue("""
            ```review-recheck
            {"findings":[{"n":1,"status":"fixed"},{"n":2,"status":"fixed"}]}
            ```
            """);
        Push("h2aaaaaa");
        await SettledRecheckAsync();
        Assert.IsTrue(ReviewFindings.AllResolved(_posts.Rows[id].Posted));
        var main = _posts.Rows[id].Posted.MainThread!.Value;
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[main]);
        Assert.AreEqual(PullRequestVote.Approved, _t.PullRequests.Votes.Last().Vote, "everything fixed: approved");
        Assert.AreEqual(("h2aaaaaa", PullRequestReviewState.Succeeded), (_t.PullRequests.Statuses.Last().Head, _t.PullRequests.Statuses.Last().State));

        _agent.Replies.Enqueue("""
            ```review-recheck
            {"findings":[{"n":1,"status":"fixed"},{"n":2,"status":"fixed"}],
             "new":[{"severity":"blocker","file":"src/Auth.cs","line":3,"title":"Token logged","detail":"The bearer goes to the log."}]}
            ```
            """);
        Push("h3bbbbbb");
        await SettledRecheckAsync();

        StringAssert.Contains(_agent.Turns[1].Prompt, "Every finding is resolved");
        Assert.HasCount(3, _posts.Rows[id].Posted.Findings);
        Assert.AreEqual(PullRequestThreadStatus.Active, _t.PullRequests.ThreadStatus[main], "a new problem reopens the main message");
        Assert.AreEqual(PullRequestVote.WaitingForAuthor, _t.PullRequests.Votes.Last().Vote, "a new finding takes the approval back");
        var status = _t.PullRequests.Statuses.Last();
        Assert.AreEqual(("h3bbbbbb", PullRequestReviewState.Failed, "1 open finding(s)"), (status.Head, status.State, status.Description));
    }

    [TestMethod]
    public async Task A_reply_on_the_main_message_is_answered_in_its_thread_even_once_everything_is_resolved()
    {
        var id = await ReviewerSentAsync();
        _posts.Rows[id] = _posts.Rows[id] with { Posted = _posts.Rows[id].Posted with { Findings = [.. _posts.Rows[id].Posted.Findings.Select(f => f with { Status = ReviewFindings.Fixed })] } };
        var main = _posts.Rows[id].Posted.MainThread!.Value;
        _t.PullRequests.Comments.Add(new PullRequestComment(main, 2, "Dev One", "Is the retry loop safe?", null, null, "fixed", DateTimeOffset.UtcNow.AddMinutes(1)));
        _agent.Replies.Enqueue("""
            ```review-recheck
            {"findings":[],"answer":"Yes: it stops after three tries."}
            ```
            """);

        await RecheckAsync();

        StringAssert.Contains(_agent.Turns.Single().Prompt, "Replies on your main review message:\n   reply from Dev One: Is the retry loop safe?");
        StringAssert.Contains(_agent.Turns.Single().Prompt, "under \"answer\"");
        Assert.AreEqual((main, "Yes: it stops after three tries."), (_t.PullRequests.Replies.Single().Thread, _t.PullRequests.Replies.Single().Text));
        Assert.AreEqual(s_asReviewer, _t.PullRequests.RepliesAs.Single(), "as the reviewer account");

        await RecheckAsync();
        Assert.HasCount(1, _agent.Turns, "answered once");
    }

    [TestMethod]
    public async Task A_completed_pr_gets_the_reviewer_accounts_closing_summary_and_an_abandoned_one_doesnt()
    {
        var id = await ReviewerSentAsync();
        var threads = _t.PullRequests.Threads.Count;
        _t.PullRequests.Details[3944] = _t.PullRequests.Details[3944] with { Status = PullRequestStatus.Abandoned };
        await RecheckAsync();
        Assert.IsTrue(_posts.Rows[id].Done);
        Assert.HasCount(threads, _t.PullRequests.Threads, "abandoned: nothing to sum up");

        _posts.Rows[id] = _posts.Rows[id] with { Done = false };
        _t.PullRequests.Details[3944] = _t.PullRequests.Details[3944] with { Status = PullRequestStatus.Completed };
        await RecheckAsync();

        Assert.AreEqual("🏁 **Review finished** · the PR completed with 2 finding(s): 0 fixed, 0 closed, 2 open, last at h1.", _t.PullRequests.Threads.Last().Text);
        Assert.AreEqual(s_asReviewer, _t.PullRequests.ThreadsAs.Last());
        Assert.AreEqual(PullRequestThreadStatus.Closed, _t.PullRequests.ThreadStatus[_t.PullRequests.Threads.Count + 100]);
        Assert.IsTrue(_posts.Rows[id].Done);
    }

    [TestMethod]
    public void The_closing_summary_counts_the_findings_and_rechecks()
    {
        var post = new ReviewSessionPost(1, 3944, new ReviewResult("s", [
            new ReviewFinding("breaks", "x", null, "One", null, null, Status: ReviewFindings.Fixed),
            new ReviewFinding("minor", "x", null, "Two", null, null, Status: ReviewFindings.Closed),
        ]), "abcdef123", [new SessionRecheck(default, "abcdef123", 1, 0, 1, 0, null)], false);

        Assert.AreEqual("🏁 **Review finished** · the PR completed with 2 finding(s): 1 fixed, 1 closed, none open · re-checked 1 time(s), last at abcdef1.", ReviewSessionRechecker.ClosingSummary(post));
        Assert.AreEqual("🏁 **Review finished** · the PR completed with no findings.", ReviewSessionRechecker.ClosingSummary(post with { Posted = new ReviewResult("s", []), Head = null, Rechecks = [] }));
    }

    private static readonly Guid s_asReviewer = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    /// <summary>A review the reviewer account posted, with its re-checker (<paramref name="options"/>: agentd's job settings).</summary>
    private async Task<long> ReviewerSentAsync(JobOptions? options = null)
    {
        var reviewer = new AdoReviewer();
        _t.PullRequests.ActingAs = () => reviewer.Active ? s_asReviewer : _actor.Current;
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Deploy", null, "Dev", "ai/x", "develop", "h1", PullRequestStatus.Active, false, new Uri("https://dev.azure.com/o/p/_git/sysmin/pullrequest/3944"));
        var id = await ReadyAsync(ReviewOnRequest.CreatedBy);
        Assert.IsTrue((await new ReviewSessionSend(_store, _t.Registry, _t.PullRequests, posts: _posts, reviewer: reviewer).SendAsync(id, ReviewSessionSend.ToPullRequest, default)).IsSuccess);
        _rechecker = new(_store, _posts, _t.Registry, _t.PullRequests, _t.Worktrees, _agent, NullLogger<ReviewSessionRechecker>.Instance, null, OnBehalf(), _actor, reviewer, _accounts, _t.Clock,
            options is null ? null : Options.Create(options));
        return id;
    }

    /// <summary>The pass that sees the push, then the one after the quiet period.</summary>
    private async Task SettledRecheckAsync()
    {
        await RecheckAsync();
        _t.Clock.UtcNow += ReviewOnRequest.QuietPeriod;
        await RecheckAsync();
    }

    private readonly OneReviewer _accounts = new();

    private sealed class OneReviewer : IReviewerAccounts
    {
        public Exception? Failure { get; set; }

        public static readonly Guid Id = Guid.Parse("99999999-8888-7777-6666-555555555555");

        public IReadOnlyList<string> Organizations { get; } = ["ermsystem"];

        public Task<ReviewerIdentity> WhoAsync(string organization, CancellationToken cancellationToken) => Failure is { } failure
            ? Task.FromException<ReviewerIdentity>(failure)
            : Task.FromResult(new ReviewerIdentity(organization, Id, "agentd-reviewer"));
    }

    private async Task<long> SentAsync()
    {
        var id = await ReadyAsync();
        _connections.Rows.Add(new(s_dev, "dev@example.com", "Dev One", "dev@example.com", Encoding.UTF8.GetBytes("enc:refresh"), false, null, default, default));
        _t.PullRequests.ActingAs = () => _actor.Current;
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Deploy", null, "Dev", "ai/x", "develop", "h1", PullRequestStatus.Active, false, new Uri("https://dev.azure.com/o/p/_git/sysmin/pullrequest/3944"));
        Assert.IsTrue((await Send().SendAsync(id, ReviewSessionSend.ToPullRequest, default)).IsSuccess);
        return id;
    }

    private async Task<long> ReadyAsync(string createdBy = "dev@example.com")
    {
        var id = await _store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, "ai/x", "develop", createdBy, null, null, null, default);
        await _store.PinAsync(id, "m1", "h1", null, default);
        await _store.AddFindingsAsync(id, [
            new SessionFinding("breaks", "src/Sync.cs", 41, "Unbounded read", "Large tables.", "Page by key."),
            new SessionFinding("performance", "src/Lookup.cs", 9, "N+1 lookups", null, null),
            new SessionFinding("breaks", null, null, "No rollback", "The migration can't be undone.", null),
        ], "One real bug.", default);
        await _store.DecideAsync(id, 1, FindingDecisions.Dropped, null, default);
        await _store.AddCommentAsync(id, "src/Sync.cs", 58, null, "make the size config", "dev@example.com", default);
        await _store.SetStatusAsync(id, ReviewSessionStatus.Ready, null, null, default);
        return id;
    }

    private void Push(string head) => _t.PullRequests.Details[3944] = _t.PullRequests.Details[3944] with { SourceCommit = head };

    /// <summary>One monitor pass, then waits for the re-check it started (if any).</summary>
    private async Task RecheckAsync()
    {
        var turns = _agent.Turns.Count;
        var updates = _posts.Updates;
        await Rechecker().MonitorAsync(default);
        for (var i = 0; i < 200 && _posts.Updates == updates && _agent.Turns.Count == turns; i++)
        {
            await Task.Delay(10);
        }

        for (var i = 0; i < 200 && _agent.Turns.Count > turns && _posts.Updates == updates; i++)
        {
            await Task.Delay(10);
        }
    }

    private ReviewSessionRechecker? _rechecker;

    private ReviewSessionRechecker Rechecker() => _rechecker ??= new(_store, _posts, _t.Registry, _t.PullRequests, _t.Worktrees, _agent, NullLogger<ReviewSessionRechecker>.Instance,
        null, OnBehalf(), _actor);

    private ReviewSessionSend Send() => new(_store, _t.Registry, _t.PullRequests, OnBehalf(), _actor, posts: _posts);

    private AdoOnBehalf OnBehalf() => new(_connections, new AdoUserTokens(_connections, new FakeProtector(), new FakeDelegation(), _t.Clock), _t.Outbox);

    private sealed class Agent : IBrainstormAgent
    {
        public ConcurrentQueue<string> Replies { get; } = new();

        public List<BrainstormTurn> Turns { get; } = [];

        public Task<BrainstormReply> RunAsync(BrainstormTurn turn, CancellationToken cancellationToken)
        {
            lock (Turns)
            {
                Turns.Add(turn);
            }

            return Task.FromResult(new BrainstormReply(Replies.TryDequeue(out var r) ? r : "…", null, null));
        }
    }

    internal sealed class Posts : IReviewSessionPosts
    {
        public ConcurrentDictionary<long, ReviewSessionPost> Rows { get; } = new();

        public int Updates;

        public Task SetAsync(long sessionId, int pullRequestId, ReviewResult posted, string? head, CancellationToken cancellationToken)
        {
            Rows[sessionId] = new ReviewSessionPost(sessionId, pullRequestId, posted, head, [], false);
            return Task.CompletedTask;
        }

        public Task<ReviewSessionPost?> GetAsync(long sessionId, CancellationToken cancellationToken) => Task.FromResult(Rows.TryGetValue(sessionId, out var p) ? p : null);

        public Task<IReadOnlyList<ReviewSessionPost>> ListOpenAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewSessionPost>>([.. Rows.Values.Where(p => !p.Done).OrderBy(p => p.SessionId)]);

        public Task UpdateAsync(long sessionId, ReviewResult posted, string? head, SessionRecheck? recheck, CancellationToken cancellationToken)
        {
            var p = Rows[sessionId];
            Rows[sessionId] = p with { Posted = posted, Head = head, Rechecks = recheck is null ? p.Rechecks : [.. p.Rechecks, recheck] };
            Interlocked.Increment(ref Updates);
            return Task.CompletedTask;
        }

        public Task DoneAsync(long sessionId, CancellationToken cancellationToken)
        {
            Rows[sessionId] = Rows[sessionId] with { Done = true };
            Interlocked.Increment(ref Updates);
            return Task.CompletedTask;
        }
    }
}
