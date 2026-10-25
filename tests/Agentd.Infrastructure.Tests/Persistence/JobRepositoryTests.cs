using System.Collections.Concurrent;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace Agentd.Infrastructure.Tests.Persistence;

[TestClass]
[TestCategory("Integration")]
public sealed class JobRepositoryTests
{
    private static NpgsqlDataSource s_db = null!;
    private static int s_nextWorkItem = 1000;
    private readonly TestClock _clock = new();

    [ClassInitialize]
    public static async Task InitAsync(TestContext _) => s_db = await Database.CreateMigratedAsync("job_repository");

    [ClassCleanup]
    public static async Task CleanupAsync() => await s_db.DisposeAsync();

    private JobRepository Repo() => new(s_db, _clock);

    [TestMethod]
    public async Task A_job_round_trips_through_its_whole_lifecycle_with_increasing_versions()
    {
        var repo = Repo();
        var job = NewJob();
        Assert.IsTrue((await repo.AddAsync(job, default)).IsSuccess);
        Assert.AreEqual(1L, job.Version);

        var dequeued = (await repo.DequeueNextAsyncFor(job.Id))!;
        Assert.AreEqual(JobState.Preparing, dequeued.State);

        dequeued.Start(new WorktreePath("/wt/1"), BranchName.From("ai/1-x"), ClaudeSessionId.New());
        Assert.IsTrue((await repo.SaveAsync(dequeued, default)).IsSuccess);
        dequeued.Finish(PullRequestDraft.Create("Fix it", "desc", "sum").Value!);
        Assert.IsTrue((await repo.SaveAsync(dequeued, default)).IsSuccess);
        dequeued.Complete(new PullRequestUrl(new Uri("https://dev.azure.com/o/p/_git/r/pullrequest/9")));
        Assert.IsTrue((await repo.SaveAsync(dequeued, default)).IsSuccess);

        var reloaded = (await repo.GetAsync(job.Id, default))!;
        Assert.AreEqual(JobState.Done, reloaded.State);
        Assert.AreEqual("Fix it", reloaded.Draft!.Title);
        Assert.AreEqual(dequeued.Session, reloaded.Session);
        Assert.AreEqual(5L, reloaded.Version);   // insert=1, dequeue=2, start=3, finish=4, complete=5
    }

    [TestMethod]
    public async Task Domain_events_are_stored_with_the_state_change()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);

        var types = await EventTypesAsync(job.Id);

        CollectionAssert.AreEqual(new List<string> { "JobQueued" }, types);
    }

    [TestMethod]
    public async Task A_second_active_job_for_the_same_work_item_is_a_conflict()
    {
        var repo = Repo();
        var wi = Interlocked.Increment(ref s_nextWorkItem);
        await repo.AddAsync(NewJob(wi), default);

        var second = await repo.AddAsync(NewJob(wi), default);

        Assert.AreEqual("conflict", second.Error?.Code);
    }

    [TestMethod]
    public async Task The_same_number_in_another_organization_is_another_work_item_and_lookups_take_the_organization()
    {
        var repo = Repo();
        var wi = Interlocked.Increment(ref s_nextWorkItem);
        var ermsystem = NewJob(wi, "ermsystem");
        var contoso = NewJob(wi, "Contoso");
        await repo.AddAsync(ermsystem, default);

        var other = await repo.AddAsync(contoso, default);
        var again = await repo.AddAsync(NewJob(wi, "CONTOSO"), default);

        Assert.IsTrue(other.IsSuccess, other.Error?.Message);
        Assert.AreEqual("conflict", again.Error?.Code, "the same organization in another case is the same work item");
        Assert.AreEqual(ermsystem.Id, (await repo.FindActiveByWorkItemAsync("ErmSystem", WorkItemId.From(wi), default))?.Id);
        Assert.AreEqual(contoso.Id, (await repo.FindActiveByWorkItemAsync("contoso", WorkItemId.From(wi), default))?.Id);
        Assert.IsNull(await repo.FindActiveByWorkItemAsync("fabrikam", WorkItemId.From(wi), default));
        Assert.AreEqual("contoso", (await repo.GetAsync(contoso.Id, default))!.WorkItemOrganization, "stored lowercase");
    }

    [TestMethod]
    public async Task Parallel_claims_of_one_work_item_in_two_organizations_make_one_job_each()
    {
        var repo = Repo();
        var wi = Interlocked.Increment(ref s_nextWorkItem);
        var results = new System.Collections.Concurrent.ConcurrentBag<(string Org, bool Ok)>();

        await Parallel.ForEachAsync(Enumerable.Range(0, 20), async (i, ct) =>
        {
            var org = i % 2 == 0 ? "ermsystem" : "contoso";
            results.Add((org, (await repo.AddAsync(NewJob(wi, org), ct)).IsSuccess));
        });

        Assert.AreEqual((1, 1), (results.Count(r => r is { Org: "ermsystem", Ok: true }), results.Count(r => r is { Org: "contoso", Ok: true })));
    }

    [TestMethod]
    public async Task A_stale_version_is_a_conflict_and_changes_nothing()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);
        var copyA = (await repo.GetAsync(job.Id, default))!;
        var copyB = (await repo.GetAsync(job.Id, default))!;

        copyA.Cancel("a");
        Assert.IsTrue((await repo.SaveAsync(copyA, default)).IsSuccess);
        copyB.Fail("b");
        var stale = await repo.SaveAsync(copyB, default);

        Assert.AreEqual("conflict", stale.Error?.Code);
        Assert.AreEqual(JobState.Cancelled, (await repo.GetAsync(job.Id, default))!.State);
        CollectionAssert.DoesNotContain(await EventTypesAsync(job.Id), "JobFailed");
    }

    [TestMethod]
    public async Task Parallel_workers_dequeue_distinct_jobs()
    {
        var repo = Repo();
        var ids = new List<JobId>();
        for (var i = 0; i < 20; i++)
        {
            var job = NewJob();
            await repo.AddAsync(job, default);
            ids.Add(job.Id);
        }

        var taken = new ConcurrentBag<long>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 30), async (w, ct) =>
        {
            // More workers than jobs; each keeps dequeuing until nothing is left.
            while (await Repo().DequeueNextAsync($"w{w}", ct) is { } job)
            {
                taken.Add(job.Id.Value);
            }
        });

        var ours = taken.Where(id => ids.Any(j => j.Value == id)).ToList();
        Assert.HasCount(20, ours, "every job taken exactly once");
        Assert.HasCount(20, ours.Distinct());
    }

    [TestMethod]
    public async Task Deferred_jobs_are_not_dequeued_before_not_before()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);
        var running = (await repo.DequeueNextAsyncFor(job.Id))!;
        running.Start(new WorktreePath("/wt/d"), BranchName.From("ai/d"), ClaudeSessionId.New());
        await repo.SaveAsync(running, default);
        running.Defer(_clock.UtcNow.AddHours(1), "usage limit");
        await repo.SaveAsync(running, default);

        Assert.IsNull(await repo.DequeueNextAsyncFor(job.Id), "must wait until not_before");

        _clock.UtcNow = _clock.UtcNow.AddHours(2);
        var resumed = await repo.DequeueNextAsyncFor(job.Id);
        Assert.IsNotNull(resumed);
        Assert.AreEqual(running.Session, resumed.Session);
    }

    [TestMethod]
    public async Task Lists_by_state_and_active_lookup()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);

        var queued = await repo.ListByStateAsync([JobState.Queued], default);
        var active = await repo.FindActiveByWorkItemAsync(null, job.WorkItemId, default);

        Assert.IsTrue(queued.Any(j => j.Id == job.Id));
        Assert.AreEqual(job.Id, active!.Id);
    }

    [TestMethod]
    public async Task Waiting_for_a_human_and_queued_replies_round_trip()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);
        var running = (await repo.DequeueNextAsyncFor(job.Id))!;
        running.Start(new WorktreePath("/wt/2"), BranchName.From("ai/2-x"), ClaudeSessionId.New());
        running.ResumeWith("also update the docs", "tngo");
        await repo.SaveAsync(running, default);
        running.AskDeveloper("Which endpoint?", ["v1", "v2"]);
        Assert.IsTrue((await repo.SaveAsync(running, default)).IsSuccess);

        var loaded = (await repo.GetAsync(job.Id, default))!;

        Assert.AreEqual(JobState.WaitingForHuman, loaded.State);
        Assert.IsNotNull(loaded.WaitingSince);
        loaded.RemindWaiting(1, DateTimeOffset.UtcNow.AddDays(3));
        Assert.IsTrue((await repo.SaveAsync(loaded, default)).IsSuccess);
        Assert.AreEqual(1, (await repo.GetAsync(job.Id, default))!.WaitReminders);
        CollectionAssert.AreEqual(new[] { "tngo: also update the docs" }, loaded.PendingMessages.ToArray());
        Assert.AreEqual(loaded.Id, (await repo.FindActiveByWorkItemAsync(null, loaded.WorkItemId, default))?.Id, "waiting jobs stay active");
        CollectionAssert.IsSubsetOf(new[] { "DeveloperReplied", "DeveloperQuestionAsked" }, await EventTypesAsync(job.Id));
    }

    [TestMethod]
    public async Task Plan_status_and_estimate_round_trip()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);
        var running = (await repo.DequeueNextAsyncFor(job.Id))!;
        running.Start(new WorktreePath("/wt/3"), BranchName.From("ai/3-x"), ClaudeSessionId.New(), requirePlanApproval: true);
        running.SubmitPlan(new PlanEstimate(25, 15, 0.62, DateTimeOffset.UtcNow));
        Assert.IsTrue((await repo.SaveAsync(running, default)).IsSuccess);

        var planned = (await repo.GetAsync(job.Id, default))!;
        Assert.AreEqual(PlanStatus.Pending, planned.PlanStatus);
        Assert.AreEqual((25, 15, 0.62), (planned.Estimate!.Minutes, planned.Estimate.UsagePercent, planned.Estimate.UsageAtPlan));

        planned.ApprovePlan("tngo");
        await repo.SaveAsync(planned, default);
        var approved = (await repo.GetAsync(job.Id, default))!;
        Assert.AreEqual(PlanStatus.Approved, approved.PlanStatus);
        Assert.IsNotNull(approved.Estimate!.ApprovedAt);
    }

    [TestMethod]
    public async Task Review_state_and_fix_rounds_round_trip()
    {
        var repo = Repo();
        var job = NewJob();
        await repo.AddAsync(job, default);
        var running = (await repo.DequeueNextAsyncFor(job.Id))!;
        running.Start(new WorktreePath("/wt/4"), BranchName.From("ai/4-x"), ClaudeSessionId.New());
        running.Finish(PullRequestDraft.Create("T", "D", "S").Value!);
        running.OpenForReview(new PullRequestUrl(new Uri("https://dev.azure.com/o/p/_git/r/pullrequest/9")));
        running.MarkSignalsHandled(901, "h1");
        running.StartFixRound(["Rename X"], [11, 12]);
        Assert.IsTrue((await repo.SaveAsync(running, default)).IsSuccess);

        var loaded = (await repo.GetAsync(job.Id, default))!;

        Assert.AreEqual((JobState.Running, 1), (loaded.State, loaded.FixRounds));
        CollectionAssert.AreEqual(new[] { 11, 12 }, loaded.Review.SeenCommentIds.ToArray());
        Assert.AreEqual(((int?)901, "h1"), (loaded.Review.LastBuildId, loaded.Review.ConflictCommit), "the handled build and conflicted head survive the round");
        Assert.AreEqual(loaded.Id, (await repo.FindActiveByWorkItemAsync(null, loaded.WorkItemId, default))?.Id);
    }

    [TestMethod]
    public async Task History_search_combines_filters_pages_newest_first_and_caps_the_count()
    {
        var repo = Repo();
        var tag = $"hist{Interlocked.Increment(ref s_nextWorkItem)}";   // this test's rows only (the database is shared)
        var jobs = new List<Job>();
        for (var i = 0; i < 5; i++)
        {
            _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
            var job = Job.Create(WorkItemId.From(Interlocked.Increment(ref s_nextWorkItem)), RepositoryName.From(i < 4 ? "sysmin" : "other"), $"{tag} job {i}", _clock);
            await repo.AddAsync(job, default);
            if (i % 2 == 0)
            {
                job.Cancel("tngo");
                await repo.SaveAsync(job, default);
            }

            jobs.Add(job);
        }

        var cancelled = await repo.SearchAsync(new JobSearchFilter([JobState.Cancelled], RepositoryName.From("sysmin"), tag.ToUpperInvariant()), 0, 10, 100, default);
        CollectionAssert.AreEqual(new[] { jobs[2].Id, jobs[0].Id }, cancelled.Jobs.Select(j => j.Id).ToArray(), "Cancelled + sysmin + title, newest first");
        Assert.AreEqual(2L, cancelled.Total);

        var page2 = await repo.SearchAsync(new JobSearchFilter(Title: tag), 2, 2, 100, default);
        CollectionAssert.AreEqual(new[] { jobs[2].Id, jobs[1].Id }, page2.Jobs.Select(j => j.Id).ToArray(), "offset 2, limit 2");
        Assert.AreEqual(5L, page2.Total);
        Assert.IsEmpty((await repo.SearchAsync(new JobSearchFilter(Title: tag), 5, 2, 100, default)).Jobs, "past the end");

        var exact = await repo.SearchAsync(new JobSearchFilter(WorkItem: jobs[3].WorkItemId), 0, 10, 100, default);
        Assert.AreEqual(jobs[3].Id, exact.Jobs.Single().Id);

        var window = await repo.SearchAsync(new JobSearchFilter(Title: tag, From: jobs[1].UpdatedAt, To: jobs[3].UpdatedAt), 0, 10, 100, default);
        CollectionAssert.AreEquivalent(new[] { jobs[1].Id, jobs[2].Id }, window.Jobs.Select(j => j.Id).ToArray(), "from inclusive, to exclusive");

        var capped = await repo.SearchAsync(new JobSearchFilter(Title: tag), 0, 1, 3, default);
        Assert.AreEqual(4L, capped.Total, "counting stops at cap + 1");
    }

    private Job NewJob(int? workItem = null, string organization = "ermsystem") =>
        Job.Create(WorkItemId.From(workItem ?? Interlocked.Increment(ref s_nextWorkItem)), RepositoryName.From("sysmin"), "Fix login", _clock, organization);

    private static async Task<List<string>> EventTypesAsync(JobId id)
    {
        await using var cmd = s_db.CreateCommand("SELECT type FROM agentd.events WHERE job_id = $1 ORDER BY seq");
        cmd.Parameters.Add(new NpgsqlParameter { Value = id.Value });
        await using var reader = await cmd.ExecuteReaderAsync();
        var types = new List<string>();
        while (await reader.ReadAsync())
        {
            types.Add(reader.GetString(0));
        }

        return types;
    }

    private sealed class TestClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }
}

internal static class JobRepositoryTestExtensions
{
    /// <summary>Dequeues until the given job comes up (other test classes' jobs live in other databases).</summary>
    public static async Task<Job?> DequeueNextAsyncFor(this JobRepository repo, JobId id)
    {
        while (await repo.DequeueNextAsync("test", default) is { } job)
        {
            if (job.Id == id)
            {
                return job;
            }
        }

        return null;
    }
}
