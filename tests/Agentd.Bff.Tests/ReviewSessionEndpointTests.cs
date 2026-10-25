using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Agentd.Application.Events;
using Agentd.Application.Ports;
using Agentd.Application.Reviews;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Bff.Tests;

[TestClass]
public sealed class ReviewSessionEndpointTests
{
    private static readonly Repository s_sysmin = new(RepositoryName.From("sysmin"), "git@x:v3/o/p/sysmin", new AzureDevOpsRepo("o", "p", "sysmin"), "develop", "repo:sysmin", []);
    private readonly Sessions _store = new();

    [TestMethod]
    public async Task A_branch_review_starts_pinned_then_takes_decisions_and_comments()
    {
        await using var app = await StartAsync();
        var client = await new AntiforgeryClient(app).InitAsync();

        using var start = await client.PostAsync("/api/reviews", new { repo = "sysmin", branch = "feature/keyset" });
        Assert.AreEqual(HttpStatusCode.Created, start.StatusCode, await start.Content.ReadAsStringAsync());
        var session = JsonDocument.Parse(await start.Content.ReadAsStringAsync()).RootElement;
        var id = session.GetProperty("id").GetInt64();
        Assert.AreEqual(("branch", "m1", "h1", "Ready", "local"), (session.GetProperty("target").GetString(), session.GetProperty("baseCommit").GetString(),
            session.GetProperty("headCommit").GetString(), session.GetProperty("status").GetString(), session.GetProperty("createdBy").GetString()));

        var http = app.GetTestClient();
        var diff = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/reviews/{id}/diff", UriKind.Relative))).RootElement;
        Assert.AreEqual("src/Sync.cs", diff.GetProperty("files")[0].GetString());

        await _store.AddFindingsAsync(id, [new SessionFinding("breaks", "src/Sync.cs", 41, "Unbounded read", "why", "fix")], "One bug.", default);
        using var decide = await client.SendAsync(HttpMethod.Put, $"/api/reviews/{id}/findings/1", new { decision = "edited", text = "Page by key." });
        using var noSuchFinding = await client.SendAsync(HttpMethod.Put, $"/api/reviews/{id}/findings/9", new { decision = "dropped" });
        using var comment = await client.PostAsync($"/api/reviews/{id}/comments", new { file = "src/Sync.cs", line = 58, text = "make it config" });
        var commentId = JsonDocument.Parse(await comment.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt64();

        var detail = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/reviews/{id}", UriKind.Relative))).RootElement;
        var finding = detail.GetProperty("session").GetProperty("findings")[0];
        Assert.AreEqual((HttpStatusCode.NoContent, HttpStatusCode.NotFound, HttpStatusCode.Created), (decide.StatusCode, noSuchFinding.StatusCode, comment.StatusCode));
        Assert.AreEqual((1, "edited", "Page by key."), (finding.GetProperty("number").GetInt32(), finding.GetProperty("decision").GetString(), finding.GetProperty("edited").GetString()));
        Assert.AreEqual("make it config", detail.GetProperty("comments")[0].GetProperty("text").GetString());

        using var reword = await client.SendAsync(HttpMethod.Put, $"/api/reviews/{id}/comments/{commentId}", new { text = "read it from config" });
        using var empty = await client.SendAsync(HttpMethod.Put, $"/api/reviews/{id}/comments/{commentId}", new { text = " " });
        Assert.AreEqual((HttpStatusCode.OK, HttpStatusCode.BadRequest), (reword.StatusCode, empty.StatusCode));
        Assert.AreEqual("read it from config", JsonDocument.Parse(await reword.Content.ReadAsStringAsync()).RootElement.GetProperty("text").GetString());

        using var delete = await client.SendAsync(HttpMethod.Delete, $"/api/reviews/{id}/comments/{commentId}");
        var mine = JsonDocument.Parse(await http.GetStringAsync(new Uri("/api/reviews", UriKind.Relative))).RootElement;
        Assert.AreEqual(HttpStatusCode.NoContent, delete.StatusCode);
        Assert.AreEqual(id, mine[0].GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task Search_finds_file_names_and_text_at_the_head_commit_and_reads_a_file_there()
    {
        await using var app = await StartAsync();
        var client = await new AntiforgeryClient(app).InitAsync();
        using var start = await client.PostAsync("/api/reviews", new { repo = "sysmin", branch = "feature/keyset" });
        var id = JsonDocument.Parse(await start.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetInt64();
        var http = app.GetTestClient();

        var files = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/reviews/{id}/search?q=sync", UriKind.Relative))).RootElement;
        var text = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/reviews/{id}/search?q=ReadAll(&kind=text", UriKind.Relative))).RootElement;
        var file = JsonDocument.Parse(await http.GetStringAsync(new Uri($"/api/reviews/{id}/file?path=src/Sync.cs", UriKind.Relative))).RootElement;
        using var badKind = await http.GetAsync(new Uri($"/api/reviews/{id}/search?q=x&kind=regex", UriKind.Relative));
        using var badPath = await http.GetAsync(new Uri($"/api/reviews/{id}/file?path=../x", UriKind.Relative));
        using var missing = await http.GetAsync(new Uri($"/api/reviews/{id}/file?path=src/Nope.cs", UriKind.Relative));
        using var atBase = await http.GetAsync(new Uri($"/api/reviews/{id}/file?path=src/Sync.cs&ref=base", UriKind.Relative));
        using var badRef = await http.GetAsync(new Uri($"/api/reviews/{id}/file?path=src/Sync.cs&ref=main", UriKind.Relative));
        Assert.AreEqual((HttpStatusCode.OK, HttpStatusCode.BadRequest), (atBase.StatusCode, badRef.StatusCode));

        Assert.AreEqual("src/Sync.cs", files.GetProperty("files").EnumerateArray().Single().GetString());
        var hit = text.GetProperty("hits")[0];
        Assert.AreEqual(("src/Sync.cs", 2, 11, 8), (hit.GetProperty("path").GetString(), hit.GetProperty("line").GetInt32(), hit.GetProperty("matchStart").GetInt32(), hit.GetProperty("matchLength").GetInt32()));
        Assert.AreEqual(("class Sync {}", false), (file.GetProperty("text").GetString(), file.GetProperty("binary").GetBoolean()));
        Assert.AreEqual((HttpStatusCode.BadRequest, HttpStatusCode.BadRequest, HttpStatusCode.NotFound), (badKind.StatusCode, badPath.StatusCode, missing.StatusCode));
    }

    [TestMethod]
    public async Task Unknown_things_are_404_and_changes_need_the_antiforgery_token()
    {
        await using var app = await StartAsync();
        var client = await new AntiforgeryClient(app).InitAsync();

        using var noRepo = await client.PostAsync("/api/reviews", new { repo = "nope", branch = "x" });
        using var noBranch = await client.PostAsync("/api/reviews", new { repo = "sysmin", branch = "not-pushed" });
        using var nothing = await client.PostAsync("/api/reviews", new { repo = "sysmin" });
        using var noSession = await app.GetTestClient().GetAsync(new Uri("/api/reviews/999", UriKind.Relative));
        using var forged = await app.GetTestClient().PostAsJsonAsync(new Uri("/api/reviews", UriKind.Relative), new { repo = "sysmin", branch = "feature/keyset" });

        Assert.AreEqual((HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.BadRequest, HttpStatusCode.NotFound, HttpStatusCode.BadRequest),
            (noRepo.StatusCode, noBranch.StatusCode, nothing.StatusCode, noSession.StatusCode, forged.StatusCode));
        Assert.IsEmpty(_store.All);
    }

    [TestMethod]
    public async Task A_sent_review_shows_its_findings_on_the_pr_and_the_rechecks()
    {
        var id = await _store.InsertAsync("sysmin", ReviewTargets.PullRequest, 3944, "ai/x", "develop", "local", null, null, null, default);
        var post = new ReviewSessionPost(id, 3944, new ReviewResult("One bug.", [new ReviewFinding("breaks", "src/Sync.cs", 41, "Unbounded read", null, null, 101, ReviewFindings.Fixed)], 104),
            "h2", [new SessionRecheck(DateTimeOffset.UnixEpoch, "h2", 1, 0, 0, 0)], false);
        await using var app = await StartAsync(Stub<IReviewSessionPosts>.Create((name, args) => name == nameof(IReviewSessionPosts.GetAsync)
            ? Task.FromResult<ReviewSessionPost?>((long)args![0]! == id ? post : null) : throw new NotSupportedException(name)));

        var detail = JsonDocument.Parse(await app.GetTestClient().GetStringAsync(new Uri($"/api/reviews/{id}", UriKind.Relative))).RootElement;

        var onPr = detail.GetProperty("onPullRequest");
        Assert.AreEqual((3944, "h2", false), (onPr.GetProperty("pullRequestId").GetInt32(), onPr.GetProperty("head").GetString(), onPr.GetProperty("done").GetBoolean()));
        Assert.AreEqual(("Unbounded read", "fixed"), (onPr.GetProperty("findings")[0].GetProperty("title").GetString(), onPr.GetProperty("findings")[0].GetProperty("status").GetString()));
        Assert.AreEqual(1, onPr.GetProperty("rechecks")[0].GetProperty("fixed").GetInt32());
    }

    private async Task<WebApplication> StartAsync(IReviewSessionPosts? posts = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddBff();
        if (posts is not null)
        {
            builder.Services.AddSingleton(posts);
        }

        builder.Services.AddSingleton<ILiveEvents>(new EventHub(NullLogger<EventHub>.Instance));
        builder.Services.AddSingleton<IReviewSessionStore>(_store);
        builder.Services.AddSingleton(Stub<IRepositoryRegistry>.Create((name, args) =>
            name == nameof(IRepositoryRegistry.GetAsync) ? Task.FromResult(((RepositoryName)args[0]!).Value == "sysmin" ? s_sysmin : null) : null));
        builder.Services.AddSingleton(Stub<IWorktreeManager>.Create((name, args) => name switch
        {
            nameof(IWorktreeManager.EnsureCloneAsync) => Task.CompletedTask,
            nameof(IWorktreeManager.ResolveCommitAsync) => Task.FromResult((string)args[1]! switch { "feature/keyset" => "h1", "develop" => "d9", _ => null }),
            nameof(IWorktreeManager.MergeBaseAsync) => Task.FromResult<string?>("m1"),
            nameof(IWorktreeManager.DiffCommitsAsync) => Task.FromResult(new BranchDiff("m1", "h1", ["src/Sync.cs"], "diff --git a/src/Sync.cs b/src/Sync.cs\n", false)),
            _ => throw new NotSupportedException(name),
        }));
        builder.Services.AddSingleton(Stub<IPullRequestService>.Create((name, _) => throw new NotSupportedException(name)));
        builder.Services.AddSingleton<ReviewSessionService>();
        builder.Services.AddSingleton(Stub<IBranchSearch>.Create((name, args) => name switch
        {
            nameof(IBranchSearch.ListFilesAsync) => Task.FromResult<IReadOnlyList<string>>(["src/Sync.cs", "README.md"]),
            nameof(IBranchSearch.GrepAsync) => Task.FromResult<IReadOnlyList<TextHit>>([new TextHit("src/Sync.cs", 2, "var rows = ReadAll(t);", 11, 8)]),
            nameof(IBranchSearch.ReadFileAsync) => Task.FromResult((string)args[2]! == "src/Sync.cs" ? new CommitFile("src/Sync.cs", "class Sync {}", false, false) : null),
            _ => throw new NotSupportedException(name),
        }));
        builder.Services.AddSingleton<ReviewSearch>();
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapBff();
        await app.StartAsync();
        return app;
    }

    /// <summary>An interface answered by one function (method name, arguments).</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives from it at runtime.")]
    internal class Stub<T> : DispatchProxy
        where T : class
    {
        private Func<string, object?[], object?> _handle = (_, _) => null;

        public static T Create(Func<string, object?[], object?> handle)
        {
            var proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._handle = handle;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _handle(targetMethod!.Name, args ?? []);
    }

    /// <summary>Sessions in memory: enough of the routines' rules for the endpoints.</summary>
    private sealed class Sessions : IReviewSessionStore
    {
        private readonly List<ReviewComment> _comments = [];
        private long _next;

        public Dictionary<long, ReviewSession> All { get; } = [];

        public Task<long> InsertAsync(string repository, string target, int? pullRequestId, string? headRef, string? baseRef, string createdBy, string? model, string? effort, string? profile, CancellationToken cancellationToken)
        {
            var id = ++_next;
            All[id] = new(id, repository, target, pullRequestId, headRef, baseRef, null, null, ReviewSessionStatus.Reviewing, null, model, effort, null, [], null, null, createdBy, null, default, default, Profile: profile);
            return Task.FromResult(id);
        }

        public Task<ReviewSession?> GetAsync(long id, CancellationToken cancellationToken) => Task.FromResult(All.GetValueOrDefault(id));

        public Task<IReadOnlyList<ReviewSession>> ListAsync(string createdBy, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewSession>>([.. All.Values.Where(s => s.CreatedBy == createdBy).OrderByDescending(s => s.Id)]);

        public Task<IReadOnlyList<ReviewSession>> ListByStatusAsync(string status, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ReviewSession>>([.. All.Values.Where(s => s.Status == status).OrderBy(s => s.Id)]);

        public Task SetBriefAsync(long id, string? focus, string? instructions, CancellationToken cancellationToken)
        {
            Briefs[id] = (focus, instructions);
            return Task.CompletedTask;
        }

        public Dictionary<long, (string? Focus, string? Instructions)> Briefs { get; } = [];

        public Task<ReviewSession?> FindByPullRequestReviewAsync(long pullRequestReviewId, CancellationToken cancellationToken) =>
            Task.FromResult(All.Values.SingleOrDefault(s => s.PullRequestReviewId == pullRequestReviewId));

        public Task LinkChatAsync(long id, Uri? chatLink, long? pullRequestReviewId, CancellationToken cancellationToken) =>
            Update(id, s => s with { ChatLink = chatLink, PullRequestReviewId = pullRequestReviewId });

        public Task SetGuideAsync(long id, ReviewGuide guide, CancellationToken cancellationToken) => Update(id, s => s with { Guide = guide });

        public async Task<int> SetFindingsAsync(long id, IReadOnlyList<SessionFinding> findings, string? summary, CancellationToken cancellationToken)
        {
            await Update(id, s => s with { Findings = findings, Summary = summary ?? s.Summary });
            return All[id].Findings.Count;
        }

        public Task PinAsync(long id, string baseCommit, string headCommit, string? worktree, CancellationToken cancellationToken) => Update(id, s => s with { BaseCommit = baseCommit, HeadCommit = headCommit });

        public Task SetStatusAsync(long id, string status, string? reason, string? sentTo, CancellationToken cancellationToken) => Update(id, s => s with { Status = status });

        public async Task<int> AddFindingsAsync(long id, IReadOnlyList<SessionFinding> findings, string? summary, CancellationToken cancellationToken)
        {
            await Update(id, s => s with { Findings = [.. s.Findings, .. findings] });
            return All[id].Findings.Count;
        }

        public Task<bool> DecideAsync(long id, int index, string decision, string? edited, CancellationToken cancellationToken)
        {
            if (index < 0 || index >= All[id].Findings.Count)
            {
                return Task.FromResult(false);
            }

            var findings = All[id].Findings.ToList();
            findings[index] = findings[index] with { Decision = decision, Edited = edited };
            All[id] = All[id] with { Findings = findings };
            return Task.FromResult(true);
        }

        public Task<long> AddCommentAsync(long sessionId, string? file, int? line, int? endLine, string text, string author, CancellationToken cancellationToken)
        {
            _comments.Add(new ReviewComment(++_next, file, line, endLine, text, author, default));
            return Task.FromResult(_next);
        }

        public Task<bool> DeleteCommentAsync(long sessionId, long commentId, string author, CancellationToken cancellationToken) =>
            Task.FromResult(_comments.RemoveAll(c => c.Id == commentId && c.Author == author) > 0);

        public Task<bool> UpdateCommentAsync(long sessionId, long commentId, string author, string text, CancellationToken cancellationToken)
        {
            var i = _comments.FindIndex(c => c.Id == commentId && c.Author == author);
            if (i >= 0)
            {
                _comments[i] = _comments[i] with { Text = text };
            }

            return Task.FromResult(i >= 0);
        }

        public Task<IReadOnlyList<ReviewComment>> ListCommentsAsync(long sessionId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReviewComment>>([.. _comments]);

        public Task<long> AddAskAsync(long sessionId, string? file, int? line, int? endLine, string question, string author, long? threadId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task SetAskSessionAsync(long threadId, Guid session, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AnswerAsync(long askId, string answer, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReviewAsk>> ListAsksAsync(long sessionId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<ReviewAsk>>([]);

        private Task Update(long id, Func<ReviewSession, ReviewSession> change)
        {
            All[id] = change(All[id]);
            return Task.CompletedTask;
        }
    }
}
