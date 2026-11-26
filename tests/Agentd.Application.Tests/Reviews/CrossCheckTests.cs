using Agentd.Application.Ideas;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Reviews;
using Microsoft.Extensions.Options;
using static Agentd.Application.Tests.Reviews.ReviewSessionServiceTests;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Reviews;

[TestClass]
public sealed class CrossCheckTests
{
    private const string Blocker = """
        ```review-findings
        {"summary":"Adds the export.","findings":[
          {"area":"security","severity":"blocker","confidence":"medium","file":"src/Export.cs","line":41,"title":"Status concatenated into SQL","detail":"From the query string.","suggestion":"Pass it as a parameter.","rule":"AGENTS.md: typed parameters"},
          {"area":"tests","severity":"minor","file":"src/Export.cs","line":90,"title":"No test for an empty export"}]}
        ```
        """;

    private const string SameBlockerNearby = """
        ```review-findings
        {"summary":"Adds the export.","findings":[
          {"area":"security","severity":"major","file":"src/Export.cs","line":43,"title":"SQL built from the status"}]}
        ```
        """;

    private const string Clean = """
        ```review-findings
        {"summary":"Adds the export. Ready.","findings":[]}
        ```
        """;

    private readonly TestContext _t = new();
    private readonly MemoryReviewSessions _store = new();
    private readonly Agent _agent = new();

    [TestMethod]
    public void Findings_in_the_same_file_and_area_a_few_lines_apart_are_one_with_every_reviewer_and_the_worst_severity()
    {
        SessionFinding F(string severity, string area, int? line, string file = "src/A.cs") => new(severity, file, line, "t", null, null, Area: area, Confidence: ReviewRubric.Medium);

        var merged = CrossCheck.Merge([
            ("deepseek", [F("major", "security", 41), F("minor", "tests", 90)]),
            ("Claude opus", [F("blocker", "security", 44), F("major", "tests", 90, "src/B.cs"), F("major", "performance", null)]),
        ]);

        Assert.HasCount(4, merged);
        Assert.AreEqual(("blocker", ReviewRubric.High), (merged[0].Finding.Severity, merged[0].Finding.Confidence), "two reviewers agree: high confidence, blocker kept");
        CollectionAssert.AreEqual(new[] { "deepseek", "Claude opus" }, merged[0].Reviewers.ToList());
        Assert.AreEqual(ReviewRubric.Medium, merged[1].Finding.Confidence, "one reviewer: as it said");
        Assert.AreEqual("minor", merged[^1].Finding.Severity, "blockers first, minor last");
    }

    [TestMethod]
    public async Task Blockers_send_finish_back_to_the_coder_then_a_clean_round_opens_the_pr_with_the_cross_check()
    {
        var request = await RunningAsync();
        _agent.Replies["deepseek"] = new([Blocker, Clean]);
        _agent.Replies["glm"] = new([SameBlockerNearby, Clean]);

        var first = await Finish().Handle(new FinishWork(request.JobId, "Add export", "Adds the CSV export.", "Done"), default);
        _t.Worktrees.Head = "h2";
        _t.Worktrees.MergeBases[("d9", "h2")] = "m1";
        var second = await Finish().Handle(new FinishWork(request.JobId, "Add export", "Adds the CSV export.", "Done"), default);

        Assert.AreEqual("cross_check", first.Error?.Code);
        StringAssert.Contains(first.Error!.Message, "round 1 of 2) found 1 blocker(s)");
        StringAssert.Contains(first.Error.Message, "1. [security] `src/Export.cs:41` Status concatenated into SQL (2 reviewer(s))");
        StringAssert.Contains(first.Error.Message, "   Rule: AGENTS.md: typed parameters");
        Assert.DoesNotContain("No test for an empty export", first.Error.Message, "only blockers gate");
        var firstRound = _store.Sessions.Values.Where(s => s.HeadCommit == "h1").ToList();
        Assert.AreEqual(("m1", ReviewTargets.Range, CrossCheck.CreatedBy), (firstRound[0].BaseCommit, firstRound[0].Target, firstRound[0].CreatedBy), "the job's committed work against where it left the base");
        CollectionAssert.AreEquivalent(new[] { "deepseek", "glm" }, firstRound.Select(s => s.Profile).ToList());
        Assert.IsTrue(_agent.Turns.All(t => t.Kind == ThreadTurnKind.ReviewSession));

        Assert.IsTrue(second.IsSuccess, second.Error?.Message);
        var description = _t.PullRequests.Descriptions.Single();
        StringAssert.Contains(description, "Adds the CSV export.\n\n## Cross-check");
        StringAssert.Contains(description, "(round 2).");
        StringAssert.Contains(description, "No findings.");
        StringAssert.Contains(description, "[deepseek](/reviews/");
        Assert.IsTrue(_t.Outbox.Enqueued.Any(m => m.Message.Message.Markdown.Contains("1 blocker(s) back to the coder (round 1 of 2)", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task After_the_last_round_the_pr_opens_with_the_open_blockers_for_the_developer()
    {
        var request = await RunningAsync(maxRounds: 1);
        _agent.Replies["deepseek"] = new([Blocker, Blocker]);
        _agent.Replies["glm"] = new([Clean, Clean]);

        var first = await Finish().Handle(new FinishWork(request.JobId, "Add export", "D", "S"), default);
        var second = await Finish().Handle(new FinishWork(request.JobId, "Add export", "D", "S"), default);

        Assert.AreEqual("cross_check", first.Error?.Code);
        Assert.IsTrue(second.IsSuccess);
        var description = _t.PullRequests.Descriptions.Single();
        StringAssert.Contains(description, "⚠️ **1 blocker(s) are still open after the fix rounds: the developer decides.**");
        StringAssert.Contains(description, "| 🔴 Blocker | security | Status concatenated into SQL | `src/Export.cs:41` | 1 |");
    }

    [TestMethod]
    public async Task When_no_reviewer_answers_the_pr_opens_and_says_the_cross_check_didnt_run()
    {
        var request = await RunningAsync();
        _agent.Replies["deepseek"] = new(["no block"]);
        _agent.Replies["glm"] = new(["no block"]);

        var result = await Finish().Handle(new FinishWork(request.JobId, "Add export", "D", "S"), default);

        Assert.IsTrue(result.IsSuccess);
        StringAssert.Contains(_t.PullRequests.Descriptions.Single(), "⚠️ **The cross-check didn't run.**");
        StringAssert.Contains(_t.PullRequests.Descriptions.Single(), "⚠️ deepseek didn't review it:");
    }

    [TestMethod]
    public async Task Off_or_on_a_fix_round_it_doesnt_run()
    {
        var request = await RunningAsync(enabled: false);

        var result = await Finish().Handle(new FinishWork(request.JobId, "Add export", "D", "S"), default);

        Assert.IsTrue(result.IsSuccess);
        Assert.IsEmpty(_store.Sessions);
        Assert.DoesNotContain("Cross-check", _t.PullRequests.Descriptions.Single());
    }

    [TestMethod]
    public void A_reviewer_on_the_coders_own_model_or_an_unknown_profile_fails_startup()
    {
        var models = new ModelsOptions();
        models.Profiles["deepseek"] = new ModelProfile { BaseUrl = "https://api.deepseek.com/anthropic", Model = "deepseek-flash", ApiKey = "sk" };
        var jobs = new JobOptions();
        jobs.Steps[JobSteps.Implement] = new StepModel { Profile = "deepseek" };
        jobs.CrossCheck.Enabled = true;
        jobs.CrossCheck.Reviewers.Add(new StepModel { Profile = "DeepSeek" });
        jobs.CrossCheck.Reviewers.Add(new StepModel { Profile = "glm" });
        jobs.CrossCheck.Reviewers.Add(new StepModel { Model = "opus" });

        var result = new ModelsOptionsValidator(Options.Create(jobs)).Validate(null, models);

        StringAssert.Contains(result.FailureMessage, "CrossCheck:Reviewers:0 is the implement step's own profile and model");
        StringAssert.Contains(result.FailureMessage, "CrossCheck:Reviewers:1:Profile 'glm' isn't in Agentd:Models:Profiles");
        Assert.DoesNotContain("Reviewers:2", result.FailureMessage, "Claude reviewing DeepSeek's work is fine");
    }

    private async Task<AgentRunRequest> RunningAsync(bool enabled = true, int maxRounds = 2)
    {
        var o = _t.Options.Value.CrossCheck;
        o.Enabled = enabled;
        o.MaxRounds = maxRounds;
        o.Reviewers.Add(new StepModel { Profile = "deepseek" });
        o.Reviewers.Add(new StepModel { Profile = "glm" });
        _t.Worktrees.Commits["develop"] = "d9";
        _t.Worktrees.Commits["m1"] = "m1";
        _t.Worktrees.Commits["h1"] = "h1";
        _t.Worktrees.Commits["h2"] = "h2";
        _t.Worktrees.MergeBases[("d9", "h1")] = "m1";
        return await _t.RunningJobAsync();
    }

    private FinishWorkHandler Finish()
    {
        var reviewer = new ReviewSessionReviewer(_store, _t.Registry, _t.Worktrees, _agent);
        var sessions = new ReviewSessionService(_store, _t.Registry, _t.Worktrees, _t.PullRequests, _t.Options, reviewer);
        _crossCheck ??= new CrossCheck(_t.Options, _t.Registry, _t.Worktrees, _store, sessions, reviewer, _t.Outbox);
        return new FinishWorkHandler(_t.Jobs, _t.Publish(), _crossCheck);
    }

    private CrossCheck? _crossCheck;

    /// <summary>Each profile's replies, in order.</summary>
    private sealed class Agent : IBrainstormAgent
    {
        public Dictionary<string, Queue<string>> Replies { get; } = [];

        public List<BrainstormTurn> Turns { get; } = [];

        public Task<BrainstormReply> RunAsync(BrainstormTurn turn, CancellationToken cancellationToken)
        {
            lock (Turns)
            {
                Turns.Add(turn);
                return Task.FromResult(new BrainstormReply(Replies[turn.Profile!].Dequeue(), null, null));
            }
        }
    }
}
