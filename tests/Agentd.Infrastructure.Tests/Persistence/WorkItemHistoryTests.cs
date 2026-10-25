using Agentd.Domain.Common;
using Agentd.Domain.Jobs;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace Agentd.Infrastructure.Tests.Persistence;

[TestClass]
[TestCategory("Integration")]
public sealed class WorkItemHistoryTests
{
    private static int s_next;

    [TestMethod]
    public async Task Events_of_every_job_come_back_in_order_and_page_both_ways()
    {
        await using var db = await Database.CreateMigratedAsync($"work_item_history_{Interlocked.Increment(ref s_next)}");
        var clock = new Clock();
        var jobs = new JobRepository(db, clock);
        var events = new EventStore(db);
        var history = new WorkItemHistoryStore(db, clock);
        var wi = WorkItemId.From(5613);

        var ids = new List<JobId>();
        for (var run = 0; run < 3; run++)
        {
            var job = Job.Create(wi, RepositoryName.From("sysmin"), "Refine the AGENTS.md", clock);
            await jobs.AddAsync(job, default);
            for (var i = 0; i < 4; i++)
            {
                await events.AppendAsync(job.Id, "phase.set", $$"""{"run":{{run}},"i":{{i}}}""", default);
            }

            if (run < 2)
            {
                job.Cancel("tngo");   // one active job per work item: finish it before the rerun
                await jobs.SaveAsync(job, default);
            }

            ids.Add(job.Id);
        }

        var other = Job.Create(WorkItemId.From(9999), RepositoryName.From("sysmin"), "Other", clock);
        await jobs.AddAsync(other, default);
        await events.AppendAsync(other.Id, "phase.set", "{}", default);

        CollectionAssert.AreEqual(ids.Select(i => i.Value).ToArray(), (await history.ListJobsAsync(null, wi, default)).Select(j => j.Id.Value).ToArray(), "oldest first");

        var all = await history.ReadEventsAsync(null, wi, null, null, 1000, default);
        Assert.IsTrue(all.All(e => ids.Any(i => i.Value == e.JobId)), "only this work item's jobs");
        Assert.IsTrue(all.Zip(all.Skip(1)).All(p => p.First.Seq < p.Second.Seq), "ascending");
        CollectionAssert.IsSubsetOf(ids.Select(i => (long?)i.Value).ToArray(), all.Select(e => e.JobId).Distinct().ToArray());

        var forward = await history.ReadEventsAsync(null, wi, all[2].Seq, null, 3, default);
        CollectionAssert.AreEqual(all.Skip(3).Take(3).Select(e => e.Seq).ToArray(), forward.Select(e => e.Seq).ToArray(), "after: the next ones, ascending");
        var backward = await history.ReadEventsAsync(null, wi, null, all[^1].Seq, 3, default);
        CollectionAssert.AreEqual(all.SkipLast(1).TakeLast(3).Select(e => e.Seq).ToArray(), backward.Select(e => e.Seq).ToArray(), "before: the newest earlier ones, ascending");
    }

    [TestMethod]
    public async Task The_timeline_is_the_story_without_the_agents_raw_output()
    {
        await using var db = await Database.CreateMigratedAsync($"work_item_history_{Interlocked.Increment(ref s_next)}");
        var clock = new Clock();
        var jobs = new JobRepository(db, clock);
        var events = new EventStore(db);
        var history = new WorkItemHistoryStore(db, clock);
        var job = Job.Create(WorkItemId.From(5614), RepositoryName.From("sysmin"), "Refine the AGENTS.md", clock);
        await jobs.AddAsync(job, default);
        var from = await events.LatestSeqAsync(default);   // after the job's own lifecycle events
        foreach (var type in new[] { "step.started", "agent.session", "agent.text", "agent.tool_call", "agent.tool_result", "agent.other", "agent.rate_limit", "agent.result", "JobFinished" })
        {
            await events.AppendAsync(job.Id, type, "{}", default);
        }

        var story = await history.ReadEventsAsync(null, job.WorkItemId, from, null, 2, default);
        var all = await history.ReadEventsAsync(null, job.WorkItemId, from, null, 100, default);
        var back = (await history.ReadEventsAsync(null, job.WorkItemId, null, all[^1].Seq, 100, default)).Where(e => e.Seq > from);

        CollectionAssert.AreEqual(new[] { "step.started", "agent.rate_limit", "agent.result", "JobFinished" }, all.Select(e => e.Type).ToArray());
        CollectionAssert.AreEqual(new[] { "step.started", "agent.rate_limit" }, story.Select(e => e.Type).ToArray(), "a page counts only what the story shows");
        CollectionAssert.AreEqual(all.SkipLast(1).Select(e => e.Seq).ToArray(), back.Select(e => e.Seq).ToArray());
    }

    [TestMethod]
    public async Task Posted_messages_keep_their_delivery_status_and_skip_heartbeats()
    {
        await using var db = await Database.CreateMigratedAsync($"work_item_history_{Interlocked.Increment(ref s_next)}");
        var clock = new Clock();
        var job = Job.Create(WorkItemId.From(5613), RepositoryName.From("sysmin"), "t", clock);
        await new JobRepository(db, clock).AddAsync(job, default);
        foreach (var (kind, status, markdown, heartbeat) in new[] { ("Info", "sent", "📤 Pushed", false), ("Status", "sent", "💓 still working", true), ("Question", "dead", "Which endpoint?", false) })
        {
            await using var insert = db.CreateCommand("INSERT INTO agentd.outbound_messages (job_id, provider, kind, payload, status) VALUES ($1, 'discord', $2, $3::jsonb, $4)");
            insert.Parameters.Add(new NpgsqlParameter { Value = job.Id.Value });
            insert.Parameters.Add(new NpgsqlParameter { Value = kind });
            insert.Parameters.Add(new NpgsqlParameter { Value = $$"""{"markdown":"{{markdown}}","replaceStatusMessage":{{(heartbeat ? "true" : "false")}}}""" });
            insert.Parameters.Add(new NpgsqlParameter { Value = status });
            await insert.ExecuteNonQueryAsync();
        }

        var posted = await new WorkItemHistoryStore(db, clock).ListPostedAsync(null, WorkItemId.From(5613), 100, default);

        CollectionAssert.AreEqual(new[] { "📤 Pushed|sent", "Which endpoint?|dead" }, posted.Select(p => $"{p.Markdown}|{p.Status}").ToArray());
        Assert.AreEqual("discord", posted[0].Provider);
    }

    [TestMethod]
    public async Task The_history_of_a_number_in_one_organization_leaves_the_other_organizations_out()
    {
        await using var db = await Database.CreateMigratedAsync($"work_item_history_{Interlocked.Increment(ref s_next)}");
        var clock = new Clock();
        var jobs = new JobRepository(db, clock);
        var events = new EventStore(db);
        var history = new WorkItemHistoryStore(db, clock);
        var ermsystem = Job.Create(WorkItemId.From(42), RepositoryName.From("sysmin"), "Ermsystem's #42", clock, "ermsystem");
        var contoso = Job.Create(WorkItemId.From(42), RepositoryName.From("shop"), "Contoso's #42", clock, "contoso");
        await jobs.AddAsync(ermsystem, default);
        await jobs.AddAsync(contoso, default);
        await events.AppendAsync(contoso.Id, "phase.set", "{}", default);
        await using (var insert = db.CreateCommand("INSERT INTO agentd.outbound_messages (job_id, provider, kind, payload, status) VALUES ($1, 'discord', 'Info', '{\"markdown\":\"hi\"}'::jsonb, 'sent')"))
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = contoso.Id.Value });
            await insert.ExecuteNonQueryAsync();
        }

        CollectionAssert.AreEqual(new[] { "Contoso's #42" }, (await history.ListJobsAsync("Contoso", WorkItemId.From(42), default)).Select(j => j.Title).ToArray());
        Assert.HasCount(2, await history.ListJobsAsync(null, WorkItemId.From(42), default), "no organization: every one with the number");
        Assert.IsTrue((await history.ReadEventsAsync("ermsystem", WorkItemId.From(42), null, null, 100, default)).All(e => e.JobId == ermsystem.Id.Value));
        Assert.IsTrue((await history.ReadEventsAsync("contoso", WorkItemId.From(42), null, null, 100, default)).Any(e => e.Type == "phase.set"));
        Assert.IsEmpty(await history.ListPostedAsync("ermsystem", WorkItemId.From(42), 100, default));
        Assert.HasCount(1, await history.ListPostedAsync("contoso", WorkItemId.From(42), 100, default));
    }

    private sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }
}
