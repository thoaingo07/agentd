using Agentd.Application.Reviews;
using Agentd.Domain.Messaging;
using Agentd.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace Agentd.Infrastructure.Tests.Persistence;

[TestClass]
[TestCategory("Integration")]
public sealed class ReviewSessionStoreTests
{
    private static SessionFinding Finding(int n, string severity = "breaks") => new(severity, $"src/F{n}.cs", n * 10, $"Finding {n}", "why", "fix");

    [TestMethod]
    public async Task A_session_is_pinned_findings_stream_in_and_it_ends_sent()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_round_trip");
        var store = new ReviewSessionStore(db);

        var id = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "feature/keyset", "develop", "dev@example.com", "claude-opus-5-5", "high", null, default);
        await store.PinAsync(id, "a1b2c3d", "f9e8d7c", "/wt/sysmin/review-1", default);
        var first = await store.AddFindingsAsync(id, [Finding(1)], null, default);
        var second = await store.AddFindingsAsync(id, [Finding(2, "performance"), Finding(3)], "One real bug.", default);
        await store.SetStatusAsync(id, ReviewSessionStatus.Ready, null, null, default);
        await store.SetStatusAsync(id, ReviewSessionStatus.Sent, null, "pr:3944", default);

        var s = (await store.GetAsync(id, default))!;
        Assert.AreEqual((1, 3), (first, second), "appended, never replaced");
        Assert.AreEqual(("sysmin", "branch", "feature/keyset", "develop", "a1b2c3d", "f9e8d7c"), (s.Repository, s.Target, s.HeadRef, s.BaseRef, s.BaseCommit, s.HeadCommit));
        Assert.AreEqual((ReviewSessionStatus.Sent, "pr:3944", "One real bug.", "/wt/sysmin/review-1"), (s.Status, s.SentTo, s.Summary, s.Worktree));
        CollectionAssert.AreEqual(new[] { "Finding 1", "Finding 2", "Finding 3" }, s.Findings.Select(f => f.Title).ToList());
        Assert.IsTrue(s.Findings.All(f => f.Decision == FindingDecisions.Kept), "kept unless someone decides otherwise");
        Assert.AreEqual(id, (await store.ListAsync("dev@example.com", 10, default)).Single().Id);
        Assert.IsEmpty(await store.ListAsync("someone@else", 10, default));
    }

    [TestMethod]
    public async Task A_chat_review_has_one_session_that_everyone_lists()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_chat");
        var store = new ReviewSessionStore(db);
        var chat = await new ReviewStore(db).InsertAsync("sysmin", 3944, "Deploy", "Kelvin", ProviderKey.From("discord"), "t1", "g1", default);
        var id = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, "ai/deploy", "develop", "Kelvin", null, null, null, default);
        var branch = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "feature/x", "develop", "Nam", null, null, null, default);
        var mine = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "feature/y", "develop", "dev@example.com", null, null, null, default);
        await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "feature/z", "develop", "someone@else", null, null, null, default);
        var link = new Uri("https://discord.com/channels/g1/t1");

        await store.LinkChatAsync(id, link, chat, default);
        await store.LinkChatAsync(branch, new Uri("https://discord.com/channels/g1/c1"), null, default);
        var second = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, "ai/deploy", "develop", "Kelvin", null, null, null, default);
        var twice = await Assert.ThrowsAsync<PostgresException>(() => store.LinkChatAsync(second, link, chat, default));

        var found = (await store.FindByPullRequestReviewAsync(chat, default))!;
        Assert.AreEqual((id, link, (long?)chat), (found.Id, found.ChatLink, found.PullRequestReviewId));
        Assert.IsNull(await store.FindByPullRequestReviewAsync(chat + 1, default));
        Assert.AreEqual(PostgresErrorCodes.UniqueViolation, twice.SqlState, "one session per chat review");
        CollectionAssert.AreEqual(new[] { mine, branch, id }, (await store.ListAsync("dev@example.com", 10, default)).Select(s => s.Id).ToList(),
            "mine and every review from chat, not someone else's page reviews");
    }

    [TestMethod]
    public async Task New_findings_replace_the_old_and_a_missing_summary_keeps_the_last()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_set_findings");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, null, null, "Kelvin", null, null, null, default);
        await store.SetFindingsAsync(id, [Finding(1), Finding(2)], "Two.", default);

        var none = await store.SetFindingsAsync(id, [], "Nothing left.", default);
        var afterNone = (await store.GetAsync(id, default))!;
        var one = await store.SetFindingsAsync(id, [Finding(5)], null, default);

        var s = (await store.GetAsync(id, default))!;
        Assert.AreEqual((0, 1), (none, one));
        Assert.AreEqual(("Nothing left.", 0), (afterNone.Summary, afterNone.Findings.Count));
        Assert.AreEqual(("Finding 5", FindingDecisions.Kept, "Nothing left."), (s.Findings.Single().Title, s.Findings.Single().Decision, s.Summary));
    }

    [TestMethod]
    public async Task Replaced_findings_keep_decisions_in_their_new_order()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_set_findings_order");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, null, null, "Kelvin", null, null, null, default);
        await store.SetFindingsAsync(id, [Finding(1), Finding(2), Finding(3)], "Three.", default);
        await store.DecideAsync(id, 0, FindingDecisions.Dropped, null, default);
        await store.DecideAsync(id, 2, FindingDecisions.Edited, "say it plainly", default);

        await store.SetFindingsAsync(id, [Finding(4), Finding(3), Finding(1) with { Line = 99 }], null, default);

        var f = (await store.GetAsync(id, default))!.Findings;
        CollectionAssert.AreEqual(new[] { "Finding 4", "Finding 3", "Finding 1" }, f.Select(x => x.Title).ToList(), "the reviewer's order");
        Assert.AreEqual((FindingDecisions.Kept, (string?)null), (f[0].Decision, f[0].Edited), "new: kept");
        Assert.AreEqual((FindingDecisions.Edited, "say it plainly"), (f[1].Decision, f[1].Edited));
        Assert.AreEqual((FindingDecisions.Dropped, 99), (f[2].Decision, f[2].Line), "same file and title: still dropped, at its new line");
    }

    [TestMethod]
    public async Task Parallel_replacements_leave_one_whole_set_of_findings()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_set_findings_parallel");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, null, null, "Kelvin", null, null, null, default);

        var counts = await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() =>
            store.SetFindingsAsync(id, [.. Enumerable.Range(1, n).Select(i => Finding((n * 10) + i))], $"set {n}", default))));

        var s = (await store.GetAsync(id, default))!;
        var n = int.Parse(s.Summary!["set ".Length..], System.Globalization.CultureInfo.InvariantCulture);
        CollectionAssert.AreEqual(Enumerable.Range(1, 8).ToArray(), counts.Order().ToArray(), "each call saw its own set");
        CollectionAssert.AreEqual(Enumerable.Range(1, n).Select(i => $"Finding {(n * 10) + i}").ToList(), s.Findings.Select(f => f.Title).ToList(),
            "the last writer's findings with its summary, never a mix");
    }

    [TestMethod]
    public async Task The_guide_round_trips_and_parallel_writers_leave_one_whole_guide()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_guide");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "feature/x", "develop", "dev@example.com", null, null, null, default);
        Assert.IsNull((await store.GetAsync(id, default))!.Guide, "none until the reviewer writes one");
        var guide = new ReviewGuide("Pages by key.", [new GuideChapter("Keyset paging", "The heart.", [new GuideFile("src/Sync.cs", "Pages by key.")])],
            [new GuideNote("src/Sync.cs", 41, "The cursor.")], [new GuideSuggestion(null, null, "Configurable chunk size", null, "From options.")]);

        await store.SetGuideAsync(id, guide, default);
        var loaded = (await store.GetAsync(id, default))!.Guide!;
        await Task.WhenAll(Enumerable.Range(1, 8).Select(n => Task.Run(() =>
            store.SetGuideAsync(id, new ReviewGuide($"guide {n}", [.. Enumerable.Range(1, n).Select(i => new GuideChapter($"{n}.{i}", null, [new GuideFile($"f{i}.cs", null)]))]), default))));

        Assert.AreEqual(("Pages by key.", "Keyset paging", "src/Sync.cs", 41, "From options."),
            (loaded.Overview, loaded.Chapters.Single().Title, loaded.Chapters.Single().Files.Single().Path, loaded.Notes!.Single().Line, loaded.Suggestions!.Single().Suggestion));
        var last = (await store.GetAsync(id, default))!.Guide!;
        var n = int.Parse(last.Overview["guide ".Length..], System.Globalization.CultureInfo.InvariantCulture);
        CollectionAssert.AreEqual(Enumerable.Range(1, n).Select(i => $"{n}.{i}").ToList(), last.Chapters.Select(c => c.Title).ToList(), "one writer's whole guide, never a mix");
    }

    [TestMethod]
    public async Task Parallel_decisions_on_different_findings_all_stick()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_decisions");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, null, null, "dev@example.com", null, null, null, default);
        await store.AddFindingsAsync(id, [.. Enumerable.Range(1, 12).Select(n => Finding(n))], null, default);

        // Twelve people's clicks at once, each on its own finding, each with its own connection.
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() => (i % 3) switch
        {
            0 => store.DecideAsync(id, i, FindingDecisions.Dropped, null, default),
            1 => store.DecideAsync(id, i, FindingDecisions.Edited, $"say it like this {i}", default),
            _ => store.DecideAsync(id, i, FindingDecisions.Kept, null, default),
        })));
        var outOfRange = await store.DecideAsync(id, 12, FindingDecisions.Dropped, null, default);

        var findings = (await store.GetAsync(id, default))!.Findings;
        Assert.IsTrue(results.All(r => r));
        Assert.IsFalse(outOfRange);
        for (var i = 0; i < 12; i++)
        {
            var expected = i % 3 == 0 ? FindingDecisions.Dropped : i % 3 == 1 ? FindingDecisions.Edited : FindingDecisions.Kept;
            Assert.AreEqual(expected, findings[i].Decision, $"finding {i}");
            Assert.AreEqual(i % 3 == 1 ? $"say it like this {i}" : null, findings[i].Edited);
            Assert.AreEqual($"Finding {i + 1}", findings[i].Title, "the finding itself is untouched");
        }
    }

    [TestMethod]
    public async Task Comments_and_questions_belong_to_their_session_and_only_authors_remove_comments()
    {
        await using var db = await Database.CreateMigratedAsync("review_sessions_comments");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.Range, null, "f9e8d7c", "a1b2c3d", "dev@example.com", null, null, null, default);
        var other = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "x", "develop", "dev@example.com", null, null, null, default);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => store.AddCommentAsync(id, "src/A.cs", i, i + 2, $"note {i}", "dev@example.com", default))));
        var whole = await store.AddCommentAsync(id, null, null, null, "overall fine", "lead@example.com", default);
        var notMine = await store.DeleteCommentAsync(id, whole, "dev@example.com", default);
        var wrongSession = await store.DeleteCommentAsync(other, whole, "lead@example.com", default);
        var mine = await store.DeleteCommentAsync(id, whole, "lead@example.com", default);
        var ask = await store.AddAskAsync(id, "src/A.cs", 3, 5, "why a loop here?", "dev@example.com", null, default);
        await store.AnswerAsync(ask, "It pages by key.", default);

        var comments = await store.ListCommentsAsync(id, default);
        Assert.HasCount(10, comments, "parallel adds all land");
        Assert.AreEqual((false, false, true), (notMine, wrongSession, mine));
        Assert.IsEmpty(await store.ListCommentsAsync(other, default));
        var q = (await store.ListAsksAsync(id, default)).Single();
        Assert.AreEqual(("why a loop here?", "It pages by key.", 3, 5), (q.Question, q.Answer, q.Line, q.EndLine));
        Assert.IsNotNull(q.AnsweredAt);
    }

    [TestMethod]
    public async Task A_review_keeps_the_focus_and_instructions_it_was_started_with()
    {
        await using var db = await Database.CreateMigratedAsync("review_session_brief");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "x", "develop", "dev@example.com", "sonnet", "low", null, default);
        var plain = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "y", "develop", "dev@example.com", null, null, null, default);

        await store.SetBriefAsync(id, "security, tests", "the paging change matters most", default);

        var s = (await store.GetAsync(id, default))!;
        Assert.AreEqual(("security, tests", "the paging change matters most", "sonnet"), (s.Focus, s.Instructions, s.Model));
        Assert.AreEqual(((string?)null, (string?)null), ((await store.GetAsync(plain, default))!.Focus, (await store.GetAsync(plain, default))!.Instructions));
        Assert.AreEqual("security, tests", (await store.ListByStatusAsync(ReviewSessionStatus.Reviewing, default)).Single(r => r.Id == id).Focus, "a resumed review is asked the same");
    }

    [TestMethod]
    public async Task Only_its_author_rewords_a_comment_in_its_session_and_parallel_rewords_of_different_comments_all_land()
    {
        await using var db = await Database.CreateMigratedAsync("review_comment_update");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "x", "develop", "dev@example.com", null, null, null, default);
        var other = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "y", "develop", "dev@example.com", null, null, null, default);
        var ids = new List<long>();
        for (var i = 0; i < 8; i++)
        {
            ids.Add(await store.AddCommentAsync(id, "src/A.cs", i + 1, null, $"note {i}", "dev@example.com", default));
        }

        var rewords = await Task.WhenAll(ids.Select((c, i) => Task.Run(() => store.UpdateCommentAsync(id, c, "dev@example.com", $"reworded {i}", default))));
        var notMine = await store.UpdateCommentAsync(id, ids[0], "lead@example.com", "mine now", default);
        var wrongSession = await store.UpdateCommentAsync(other, ids[0], "dev@example.com", "elsewhere", default);
        var missing = await store.UpdateCommentAsync(id, ids[^1] + 100, "dev@example.com", "?", default);

        Assert.IsTrue(rewords.All(r => r));
        Assert.AreEqual((false, false, false), (notMine, wrongSession, missing));
        var comments = await store.ListCommentsAsync(id, default);
        CollectionAssert.AreEqual(Enumerable.Range(0, 8).Select(i => $"reworded {i}").ToList(), comments.Select(c => c.Text).ToList());
        CollectionAssert.AreEqual(Enumerable.Range(1, 8).ToList(), comments.Select(c => c.Line!.Value).ToList(), "a reworded comment keeps its place");
    }

    [TestMethod]
    public async Task A_follow_up_joins_its_thread_at_its_place_only_after_the_last_answer_and_one_of_parallel_follow_ups_wins()
    {
        await using var db = await Database.CreateMigratedAsync("review_ask_threads");
        var store = new ReviewSessionStore(db);
        var id = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "x", "develop", "dev@example.com", null, null, null, default);
        var other = await store.InsertAsync("sysmin", ReviewTargets.Branch, null, "y", "develop", "dev@example.com", null, null, null, default);
        var root = await store.AddAskAsync(id, "src/A.cs", 3, 5, "why a loop here?", "dev@example.com", null, default);

        var tooSoon = await store.AddAskAsync(id, null, null, null, "and if it's empty?", "dev@example.com", root, default);
        await store.AnswerAsync(root, "It pages by key.", default);
        var wrongSession = await store.AddAskAsync(other, null, null, null, "?", "dev@example.com", root, default);
        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => store.AddAskAsync(id, null, null, null, $"follow-up {i}", "dev@example.com", root, default))));
        var followUpOfFollowUp = await store.AddAskAsync(id, null, null, null, "?", "dev@example.com", parallel.Max(), default);
        var fresh = Guid.NewGuid();
        await store.SetAskSessionAsync(root, fresh, default);

        Assert.AreEqual((IReviewSessionStore.ThreadBusy, IReviewSessionStore.NoThread, IReviewSessionStore.NoThread), (tooSoon, wrongSession, followUpOfFollowUp));
        Assert.HasCount(1, parallel.Where(a => a > 0), "one follow-up lands; the others wait for its answer");
        Assert.HasCount(7, parallel.Where(a => a == IReviewSessionStore.ThreadBusy));
        var asks = await store.ListAsksAsync(id, default);
        Assert.HasCount(2, asks);
        Assert.AreEqual((null, fresh), (asks[0].ThreadId, asks[0].AgentSession));
        Assert.AreEqual((root, "src/A.cs", 3, 5, (Guid?)null), (asks[1].ThreadId, asks[1].File, asks[1].Line, asks[1].EndLine, asks[1].AgentSession));
    }
}
