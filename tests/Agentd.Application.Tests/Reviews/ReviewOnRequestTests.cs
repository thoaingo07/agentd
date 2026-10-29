using Agentd.Application.AzureDevOps;
using Agentd.Application.Ideas;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Reviews;
using Microsoft.Extensions.Options;
using static Agentd.Application.Tests.Reviews.ReviewSessionRecheckerTests;
using static Agentd.Application.Tests.Reviews.ReviewSessionServiceTests;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Reviews;

/// <summary>A person adds the reviewer account to a PR; agentd reviews it as that account (review-sessions.md §11).</summary>
[TestClass]
public sealed class ReviewOnRequestTests
{
    private static readonly Guid s_reviewer = Guid.Parse("99999999-8888-7777-6666-555555555555");
    private static readonly Guid s_asReviewer = Guid.Parse("00000000-0000-0000-0000-00000000000a");

    private const string WithBlocker = """
        ```review-findings
        {"summary":"Adds the sync.","findings":[
          {"area":"security","severity":"blocker","file":"src/Sync.cs","line":12,"title":"Token logged","detail":"The bearer goes to the log."},
          {"area":"tests","severity":"minor","file":"src/Sync.cs","line":40,"title":"No test for an empty page"}]}
        ```
        """;

    private const string Clean = """
        ```review-findings
        {"summary":"Adds the sync. Ready.","findings":[]}
        ```
        """;

    private readonly TestContext _t = new();
    private readonly MemoryReviewSessions _store = new();
    private readonly Posts _posts = new();
    private readonly AdoReviewer _scope = new();
    private readonly Accounts _accounts = new();
    private readonly Agent _agent = new();

    public ReviewOnRequestTests()
    {
        _t.PullRequests.ActingAs = () => _scope.Active ? s_asReviewer : null;
        _t.PullRequests.Details[3944] = new PullRequestDetails(3944, "Sync", null, "Dev", "feature/sync", "develop", "h1", PullRequestStatus.Active, false, new Uri("https://x/pr/3944"));
        _t.Worktrees.Commits["h1"] = "h1";
        _t.Worktrees.Commits["develop"] = "d9";
        _t.Worktrees.MergeBases[("d9", "h1")] = "m1";
        Request(3944);
    }

    [TestMethod]
    public async Task A_pr_the_reviewer_account_is_on_is_reviewed_posted_as_it_and_voted_waiting_for_the_author()
    {
        _agent.Reply = WithBlocker;

        await PassAsync();

        var session = _store.Sessions.Values.Single();
        Assert.AreEqual((ReviewOnRequest.CreatedBy, ReviewTargets.PullRequest, (int?)3944, ReviewSessionStatus.Sent), (session.CreatedBy, session.Target, session.PullRequestId, session.Status));
        Assert.HasCount(4, _t.PullRequests.Threads, "the notice, two findings and the main message");
        StringAssert.StartsWith(_t.PullRequests.Threads[0].Text, "👀 **Reviewing this PR** at `");
        Assert.AreEqual(PullRequestThreadStatus.Fixed, _t.PullRequests.ThreadStatus[101], "the notice is resolved once the review is posted");
        Assert.IsTrue(_t.PullRequests.ThreadsAs.All(a => a == s_asReviewer), "every thread as the reviewer account");
        Assert.AreEqual((3944, s_reviewer, PullRequestVote.WaitingForAuthor), _t.PullRequests.Votes.Single());
        Assert.AreEqual((3944, PullRequestReviewState.Failed, "2 open finding(s)"), _t.PullRequests.Statuses.Select(x => (x.Pr, x.State, x.Description)).Single(), "the agentd/review status a policy can require");
        Assert.IsNotNull(_t.PullRequests.Statuses.Single().Head, "on the reviewed push");
        Assert.IsTrue(_posts.Rows.ContainsKey(session.Id), "kept for re-checks after pushes");
    }

    [TestMethod]
    public async Task A_clean_review_approves_and_a_pr_already_reviewed_or_a_draft_or_unknown_repository_isnt_reviewed_again()
    {
        _agent.Reply = Clean;
        Request(50, draft: true);
        _t.PullRequests.ReviewRequests["ermsystem"].Add(new ReviewRequest("ermsystem", "Portal", "elsewhere", 51, "Other", "x", false));

        await PassAsync();
        await PassAsync();

        Assert.HasCount(1, _store.Sessions, "once, for the registered repository's PR that isn't a draft");
        Assert.AreEqual(PullRequestVote.Approved, _t.PullRequests.Votes.Single().Vote, "nothing found: approved");
        Assert.AreEqual((PullRequestReviewState.Succeeded, "No open findings"), _t.PullRequests.Statuses.Select(x => (x.State, x.Description)).Single());
        Assert.HasCount(1, _posts.Rows, "a clean review is kept too: the new commits are reviewed");
        Assert.HasCount(1, _agent.Turns);
    }

    [TestMethod]
    public async Task A_review_a_restart_left_unsent_is_sent_on_the_next_pass()
    {
        var id = (await Sessions().StartAsync(new StartReview("sysmin", PullRequestId: 3944), ReviewOnRequest.CreatedBy, default)).Value!.Id;
        await _store.SetStatusAsync(id, ReviewSessionStatus.Ready, null, null, default);

        await PassAsync();

        Assert.AreEqual(ReviewSessionStatus.Sent, _store.Sessions[id].Status);
        Assert.HasCount(1, _store.Sessions, "no second review");
    }

    [TestMethod]
    public async Task Without_the_reviewer_scope_a_reviewer_accounts_review_is_never_posted_as_agentd()
    {
        var id = (await Sessions().StartAsync(new StartReview("sysmin", PullRequestId: 3944), ReviewOnRequest.CreatedBy, default)).Value!.Id;
        await _store.SetStatusAsync(id, ReviewSessionStatus.Ready, null, null, default);

        var sent = await new ReviewSessionSend(_store, _t.Registry, _t.PullRequests).SendAsync(id, ReviewSessionSend.ToPullRequest, default);

        Assert.AreEqual("validation", sent.Error?.Code);
        Assert.IsEmpty(_t.PullRequests.Threads);
    }

    private void Request(int id, bool draft = false)
    {
        if (!_t.PullRequests.ReviewRequests.TryGetValue("ermsystem", out var list))
        {
            _t.PullRequests.ReviewRequests["ermsystem"] = list = [];
        }

        list.Add(new ReviewRequest("ermsystem", "Portal", "sysmin", id, "Sync", "h1", draft));
    }

    /// <summary>One monitor pass, and the reviews it started in the background.</summary>
    private async Task PassAsync()
    {
        await OnRequest().MonitorAsync(default);
        await OnRequest().WhenIdleAsync();
    }

    private ReviewSessionReviewer Reviewer() => _reviewer ??= new ReviewSessionReviewer(_store, _t.Registry, _t.Worktrees, _agent);

    private ReviewSessionReviewer? _reviewer;

    private ReviewSessionService Sessions() => new(_store, _t.Registry, _t.Worktrees, _t.PullRequests, Options.Create(new JobOptions()), Reviewer());

    private ReviewOnRequest OnRequest() => _onRequest ??= new ReviewOnRequest(_accounts, _t.PullRequests, _t.Registry, _store, Sessions(), Reviewer(),
        new ReviewSessionSend(_store, _t.Registry, _t.PullRequests, posts: _posts, reviewer: _scope), _scope);

    private ReviewOnRequest? _onRequest;

    private sealed class Accounts : IReviewerAccounts
    {
        public IReadOnlyList<string> Organizations { get; } = ["ermsystem"];

        public Task<ReviewerIdentity> WhoAsync(string organization, CancellationToken cancellationToken) =>
            Task.FromResult(new ReviewerIdentity(organization, s_reviewer, "agentd-reviewer"));
    }

    private sealed class Agent : IBrainstormAgent
    {
        public string Reply { get; set; } = Clean;

        public List<BrainstormTurn> Turns { get; } = [];

        public Task<BrainstormReply> RunAsync(BrainstormTurn turn, CancellationToken cancellationToken)
        {
            lock (Turns)
            {
                Turns.Add(turn);
            }

            return Task.FromResult(new BrainstormReply(Reply, null, null));
        }
    }
}
