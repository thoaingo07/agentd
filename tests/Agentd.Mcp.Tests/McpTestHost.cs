using System.Collections.Concurrent;
using Agentd.Application.Abstractions;
using Agentd.Application.Artifacts;
using Agentd.Application.Jobs;
using Agentd.Application.Messaging;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs;
using Agentd.Domain.Jobs.ValueObjects;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Agentd.Mcp.Tests;

/// <summary>An in-memory host exposing /mcp exactly as the daemon does, with fake ports.</summary>
internal sealed class McpTestHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private McpTestHost(WebApplication app, FakeJobs jobs, FakeEvents events, FakeOutbox outbox)
    {
        _app = app;
        Jobs = jobs;
        Events = events;
        Outbox = outbox;
    }

    public FakeOutbox Outbox { get; }

    public FakeJobs Jobs { get; }

    public FakeEvents Events { get; }

    /// <summary>What <c>publish_artifact</c> stored (shared by every host: tests read their own names).</summary>
    public static MemoryArtifacts Artifacts { get; } = new();

    public IMcpTokenIssuer Tokens => _app.Services.GetRequiredService<IMcpTokenIssuer>();

    public HttpClient Http => _app.GetTestClient();

    public static async Task<McpTestHost> StartAsync()
    {
        var jobs = new FakeJobs();
        var events = new FakeEvents();
        var outbox = new FakeOutbox();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IClock>(new Clock());
        builder.Services.AddSingleton<IJobRepository>(jobs);
        builder.Services.AddSingleton<IEventStore>(events);
        builder.Services.AddSingleton<IWorkItemSource, WorkItems>();
        builder.Services.AddSingleton<ICommandHandler<PublishPullRequest, PullRequestRef>, Publish>();
        builder.Services.AddScoped<ICommandHandler<FinishWork, PullRequestRef>, FinishWorkHandler>();
        builder.Services.AddScoped<ICommandHandler<AskDeveloper, Unit>, AskDeveloperHandler>();
        builder.Services.AddScoped<ICommandHandler<ReportProgress, Unit>, ReportProgressHandler>();
        builder.Services.AddScoped<ICommandHandler<TakeDeveloperMessages, IReadOnlyList<string>>, TakeDeveloperMessagesHandler>();
        builder.Services.AddSingleton<JobActivity>();
        builder.Services.AddScoped<ICommandHandler<SetPhase, Unit>, SetPhaseHandler>();
        builder.Services.AddScoped<ICommandHandler<SubmitPlan, PlanOutcome>, SubmitPlanHandler>();
        builder.Services.AddScoped<ICommandHandler<ProposeKnowledge, Unit>, ProposeKnowledgeHandler>();
        builder.Services.AddSingleton<IOutbox>(outbox);
        builder.Services.AddSingleton<IAzureDevOpsSearch, Search>();
        builder.Services.AddSingleton(Unused<IPullRequestService>.Create());
        builder.Services.AddSingleton(Unused<IRepositoryRegistry>.Create());
        builder.Services.AddSingleton<IArtifactStore>(Artifacts);
        builder.Services.AddSingleton<ArtifactService>();
        builder.Configuration["Agentd:Web:PublicOrigin"] = "https://agentd.example/";
        builder.Services.AddAgentdMcp();

        var app = builder.Build();
        app.UseAgentdMcpOriginGuard();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAgentdMcp();
        await app.StartAsync();

        return new McpTestHost(app, jobs, events, outbox);
    }

    /// <summary>An MCP client authenticated with <paramref name="token"/>, like Claude Code with its mcp.json.</summary>
    public async Task<McpClient> ClientAsync(string token)
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(_app.GetTestServer().BaseAddress, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
            },
            Http,
            ownsHttpClient: false);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>A job in Running state for work item <paramref name="workItem"/>.</summary>
    public Job RunningJob(long id, int workItem)
    {
        var clock = new Clock();
        var job = Job.Create(WorkItemId.From(workItem), RepositoryName.From("sysmin"), "Fix login", clock);
        job.Persisted(new JobId(id), 1);
        job.BeginPreparing();
        job.Start(new WorktreePath("/wt"), BranchName.From($"ai/{workItem}-fix"), ClaudeSessionId.New());
        job.DequeueEvents();
        Jobs.Rows[id] = job.ToSnapshot();
        return job;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A dependency these tests never call: any call fails loudly.</summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy derives from it at runtime.")]
    internal class Unused<T> : System.Reflection.DispatchProxy
        where T : class
    {
        public static T Create() => Create<T, Unused<T>>();

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
            throw new NotSupportedException($"{typeof(T).Name}.{targetMethod?.Name} isn't used by these tests.");
    }

    /// <summary>One work item for any search: what agentd's Azure DevOps search would answer.</summary>
    internal sealed class Search : IAzureDevOpsSearch
    {
        /// <summary>The organization/project of a search made with <see cref="InProject"/>.</summary>
        private string? _in;

        public Task<IReadOnlyList<WorkItemHit>> SearchWorkItemsAsync(WorkItemQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WorkItemHit>>([new WorkItemHit(5617, "User Story", $"Deploy to AKS ({query.State}){(_in is null ? string.Empty : $" in {_in}")}", "Active", "Dev One", ["ai-workflow"], null)]);

        /// <summary>agentd signs in to the default organization and contoso, not to any other.</summary>
        public IAzureDevOpsSearch? InProject(string? organization, string project) =>
            organization is null or "contoso" ? new Search { _in = $"{organization ?? "default"}/{project}" } : null;

        public Task<IReadOnlyList<PullRequestHit>> ListPullRequestsAsync(string? repository, string status, int top, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PullRequestHit>>([]);

        public Task<IReadOnlyList<PipelineHit>> ListPipelinesAsync(string? name, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PipelineHit>>([new PipelineHit(12, "sysmin-ci", "\\")]);

        public Task<IReadOnlyList<BuildHit>> ListBuildsAsync(string? pipeline, string? branch, string? result, int top, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<BuildHit>>([s_failed]);

        public Task<IReadOnlyList<BuildHit>> ListPullRequestBuildsAsync(Domain.Repositories.Repository repository, int pullRequestId, int top, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BuildDetail?> GetBuildAsync(Domain.Repositories.Repository repository, int id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<BuildDetail?> GetBuildAsync(int id, CancellationToken cancellationToken) => Task.FromResult<BuildDetail?>(id != s_failed.Id ? null : new BuildDetail(s_failed,
            [new BuildFailure("dotnet test", "Task", "failed", ["Process completed with exit code 1."], "Failed Deploy_ready_probe [12 ms]\nTotal tests: 40, failed: 1")]));

        public Task<IReadOnlyList<WikiHit>> SearchWikiAsync(string text, int top, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WikiHit>>([new WikiHit("Portal.wiki", "/Runbooks/Deploy", ["run the helm upgrade with --atomic"])]);

        public Task<WikiPage?> GetWikiPageAsync(string? wiki, string? path, CancellationToken cancellationToken) => Task.FromResult(path == "/Runbooks/Deploy"
            ? new WikiPage("Portal.wiki", "/Runbooks/Deploy", "# Deploy\nRun `helm upgrade --atomic`.", ["/Runbooks/Deploy/Rollback"], ["Portal.wiki", "sysmin docs"])
            : null);

        private static readonly BuildHit s_failed = new(901, "sysmin-ci", "20261008.3", "completed", "failed", "develop", "Dev One", "individualCI", "a1b2c3d4e5",
            new DateTimeOffset(2026, 10, 8, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 10, 8, 9, 6, 0, TimeSpan.Zero));
    }

    internal sealed class Clock : IClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    }

    internal sealed class FakeJobs : IJobRepository
    {
        public ConcurrentDictionary<long, JobSnapshot> Rows { get; } = new();

        public Task<Job?> GetAsync(JobId id, CancellationToken cancellationToken) =>
            Task.FromResult(Rows.TryGetValue(id.Value, out var s) ? Job.Rehydrate(s, new Clock()) : null);

        public Task<Result> SaveAsync(Job job, CancellationToken cancellationToken)
        {
            job.DequeueEvents();
            job.Persisted(job.Id, job.Version + 1);
            Rows[job.Id.Value] = job.ToSnapshot();
            return Task.FromResult(Result.Ok);
        }

        public Task<Job?> FindActiveByWorkItemAsync(string? organization, WorkItemId workItem, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result> AddAsync(Job job, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Job?> DequeueNextAsync(string worker, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Job>> ListByStateAsync(IReadOnlyCollection<JobState> states, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<Job>> ListRecentAsync(TimeSpan window, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    internal sealed class FakeEvents : IEventStore
    {
        public ConcurrentQueue<(long? JobId, string Type, string Payload)> Appended { get; } = new();

        public Task<long> AppendAsync(JobId? jobId, string type, string payloadJson, CancellationToken cancellationToken)
        {
            Appended.Enqueue((jobId?.Value, type, payloadJson));
            return Task.FromResult((long)Appended.Count);
        }
    }

    internal sealed class FakeOutbox : IOutbox
    {
        public ConcurrentQueue<(long JobId, OutboxMessage Message)> Enqueued { get; } = new();

        public Task EnqueueAsync(JobId jobId, IReadOnlyList<OutboxMessage> messages, CancellationToken cancellationToken)
        {
            foreach (var message in messages)
            {
                Enqueued.Enqueue((jobId.Value, message));
            }

            return Task.CompletedTask;
        }
    }

    private sealed class WorkItems : IWorkItemSource
    {
        public IReadOnlyList<WorkItemScope> Scopes { get; } = [new("ermsystem", "Portal")];

        public Task<WorkItemDetails?> GetAsync(string? organization, int id, CancellationToken cancellationToken) =>
            Task.FromResult<WorkItemDetails?>(new(id, 1, "Fix login", "Active", "Portal", [], "The redirect loops.", "Redirects once.", null, [], null));

        public Task<IReadOnlyList<WorkItemRef>> QueryTaggedAsync(WorkItemScope scope, string tag, string excludeTag, IReadOnlyList<string> states, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> TryClaimAsync(string? organization, int id, int rev, string claimTag, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AddCommentAsync(string? organization, int id, string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<CreatedWorkItem> CreateAsync(NewWorkItem item, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    /// <summary>Stands in for push + PR creation: completes the job with a fixed PR URL.</summary>
    private sealed class Publish(IJobRepository jobs) : ICommandHandler<PublishPullRequest, PullRequestRef>
    {
        public async Task<Result<PullRequestRef>> Handle(PublishPullRequest command, CancellationToken cancellationToken)
        {
            var job = (await jobs.GetAsync(command.JobId, cancellationToken))!;
            var pr = new PullRequestRef(7, new Uri($"https://dev.azure.com/ermsystem/Portal/_git/sysmin/pullrequest/{command.JobId}"));
            job.Complete(new PullRequestUrl(pr.Url));
            await jobs.SaveAsync(job, cancellationToken);
            return pr;
        }
    }

    public sealed class MemoryArtifacts : IArtifactStore
    {
        public ConcurrentQueue<(string Name, string Title, string Source, long SourceId, string Author)> Published { get; } = new();

        public Task<PublishedArtifact> PublishAsync(string name, string title, string? html, string source, long sourceId, string author, string storage, CancellationToken cancellationToken)
        {
            Published.Enqueue((name, title, source, sourceId, author));
            return Task.FromResult(new PublishedArtifact(name, true));
        }

        public Task<Artifact?> GetAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ArtifactSummary>> ListAsync(int limit, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ExpiredArtifact>> ExpireAsync(DateTimeOffset updatedBefore, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
