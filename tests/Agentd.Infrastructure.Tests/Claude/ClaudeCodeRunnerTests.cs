using System.Collections;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Infrastructure.Claude;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.Tests.Claude;

[TestClass]
[DoNotParallelize]   // one test sets a process environment variable
[OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]   // uses a bash fake of the claude CLI
public sealed class ClaudeCodeRunnerTests
{
    private string _dir = null!;

    [TestInitialize]
    public void Init() => _dir = Directory.CreateTempSubdirectory("agentd-claude-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_dir, recursive: true);

    [TestMethod]
    public void A_turns_step_model_and_effort_replace_the_default_model()
    {
        var options = new ClaudeOptions { Model = "sonnet" };

        var stepped = ClaudeArgs.Build(Request(resume: true) with { Model = "opus", Effort = "high" }, options, null).ToList();
        var plain = ClaudeArgs.Build(Request(resume: true), options, null).ToList();

        Assert.AreEqual("opus", stepped[stepped.IndexOf("--model") + 1]);
        Assert.AreEqual("high", stepped[stepped.IndexOf("--effort") + 1]);
        Assert.AreEqual(1, stepped.Count(a => a == "--model"));
        Assert.AreEqual("sonnet", plain[plain.IndexOf("--model") + 1]);
        Assert.DoesNotContain("--effort", plain);
    }

    [TestMethod]
    public async Task A_run_streams_the_transcript_records_events_and_returns_the_summary()
    {
        var (runner, events, _) = Runner(Script("cat \"$FIXTURE\""));

        var outcome = await runner.RunAsync(Request(resume: false), default);

        var exited = (AgentRunOutcome.Exited)outcome;
        Assert.AreEqual(0, exited.ExitCode);
        Assert.AreEqual(1, exited.Summary!.Turns);
        CollectionAssert.IsSubsetOf(new[] { "agent.session", "agent.text", "agent.rate_limit", "agent.result" }, events.Types.ToList());
        var transcript = Path.Combine(_dir, "logs", "wi-1234", "transcript.jsonl");
        Assert.HasCount(4, File.ReadAllLines(transcript));
        Assert.AreEqual(0.01, _activity.Get(new JobId(42)).Usage?.FiveHour, "usage feeds the heartbeat and warnings");
    }

    [TestMethod]
    public async Task A_binary_that_is_missing_while_it_updates_is_retried_until_it_is_back()
    {
        var real = Script("cat \"$FIXTURE\"");
        var path = Path.Combine(_dir, "claude-updating");
        var (runner, _, _) = Runner(path, startRetry: TimeSpan.FromSeconds(10));
        _ = Task.Run(async () =>
        {
            await Task.Delay(300);
            File.Copy(real, path);   // keeps the executable mode
        });

        var outcome = await runner.RunAsync(Request(resume: false), default);

        Assert.AreEqual(0, ((AgentRunOutcome.Exited)outcome).ExitCode);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public async Task A_binary_that_stays_missing_is_a_turn_that_never_started(bool resume, bool newSession)
    {
        var (runner, _, tokens) = Runner(Path.Combine(_dir, "no-such-claude"), startRetry: TimeSpan.FromMilliseconds(200));

        var outcome = await runner.RunAsync(Request(resume), default);

        var notStarted = (AgentRunOutcome.NotStarted)outcome;
        Assert.AreEqual(newSession, notStarted.NewSession, "only a first turn leaves the session uncreated");
        StringAssert.Contains(notStarted.Reason, "no-such-claude");
        Assert.Contains(42L, tokens.Revoked);
    }

    [TestMethod]
    public async Task A_missing_worktree_is_not_retried()
    {
        var (runner, _, _) = Runner(Script("cat \"$FIXTURE\""), startRetry: TimeSpan.FromMinutes(5));

        var outcome = await runner.RunAsync(Request(resume: true) with { Worktree = new WorktreePath(Path.Combine(_dir, "gone")) }, default);

        StringAssert.Contains(((AgentRunOutcome.NotStarted)outcome).Reason, "worktree");
    }

    [TestMethod]
    public async Task Arguments_use_session_id_first_and_resume_later_with_safe_values()
    {
        var (runner, _, _) = Runner(Script("printf '%s\\n' \"$@\" > \"$OUT/args.txt\"; cat \"$FIXTURE\""));
        var request = Request(resume: false);

        await runner.RunAsync(request, default);
        var first = File.ReadAllLines(Path.Combine(_dir, "args.txt"));
        await runner.RunAsync(request with { Resume = true, Prompt = "continue" }, default);
        var second = File.ReadAllLines(Path.Combine(_dir, "args.txt"));

        CollectionAssert.Contains(first, "--session-id");
        CollectionAssert.Contains(first, request.Session.ToString());
        CollectionAssert.Contains(first, "Fix the login redirect; don't break `$HOME` or \"quotes\"");
        CollectionAssert.Contains(second, "--resume");
        CollectionAssert.Contains(first, "stream-json");
        Assert.AreEqual("--allowedTools", first[Array.IndexOf(first, "--allowedTools")]);
    }

    [TestMethod]
    public void A_read_only_turn_gets_only_reading_tools_and_edits_are_denied()
    {
        var options = new ClaudeOptions();
        var readOnly = Request(resume: false) with { ReadOnly = true };

        var args = ClaudeArgs.Build(readOnly, options, null).ToList();
        var normal = ClaudeArgs.Build(Request(resume: false), options, null).ToList();

        var allowed = args[args.IndexOf("--allowedTools") + 1].Split(',');
        CollectionAssert.DoesNotContain(allowed, "Edit");
        CollectionAssert.DoesNotContain(allowed, "Bash(git commit:*)");
        CollectionAssert.DoesNotContain(allowed, "Bash(dotnet build:*)");
        CollectionAssert.Contains(allowed, "Read");
        Assert.AreEqual("Edit,Write,MultiEdit,NotebookEdit", args[args.IndexOf("--disallowedTools") + 1]);
        CollectionAssert.Contains(normal[normal.IndexOf("--allowedTools") + 1].Split(','), "Bash(dotnet test:*)");
        CollectionAssert.DoesNotContain(normal, "--disallowedTools");
    }

    [TestMethod]
    public async Task The_agent_never_sees_agentd_secrets_or_an_api_key_and_stdin_is_closed()
    {
        Environment.SetEnvironmentVariable("Agentd__AzureDevOps__Pat", "must-not-leak");
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "must-not-leak");
        try
        {
            var (runner, _, _) = Runner(Script("env > \"$OUT/env.txt\"; if read -t 2 x; then echo open > \"$OUT/stdin.txt\"; else echo closed > \"$OUT/stdin.txt\"; fi; cat \"$FIXTURE\""));

            await runner.RunAsync(Request(resume: false), default);

            var env = File.ReadAllText(Path.Combine(_dir, "env.txt"));
            Assert.DoesNotContain("must-not-leak", env);
            Assert.AreEqual("closed", File.ReadAllText(Path.Combine(_dir, "stdin.txt")).Trim());
        }
        finally
        {
            Environment.SetEnvironmentVariable("Agentd__AzureDevOps__Pat", null);
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", null);
        }
    }

    [TestMethod]
    public async Task A_rejected_rate_limit_returns_UsageLimited_with_the_reset_time()
    {
        var (runner, _, _) = Runner(Script("""
            echo '{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1790752800}}'
            echo '{"type":"result","subtype":"error_during_execution","is_error":true,"num_turns":0}'
            exit 1
            """));

        var outcome = await runner.RunAsync(Request(resume: false), default);

        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1790752800), ((AgentRunOutcome.UsageLimited)outcome).ResetAt);
    }

    [TestMethod]
    public async Task No_output_for_the_idle_timeout_kills_the_process()
    {
        var (runner, _, _) = Runner(Script("echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}'; sleep 30"), idle: TimeSpan.FromSeconds(1));
        var started = DateTimeOffset.UtcNow;

        var outcome = await runner.RunAsync(Request(resume: false), default);

        Assert.IsInstanceOfType<AgentRunOutcome.TimedOut>(outcome);
        Assert.IsLessThan(TimeSpan.FromSeconds(15), DateTimeOffset.UtcNow - started);
    }

    [TestMethod]
    public async Task Cancel_kills_a_running_agent()
    {
        var (runner, _, _) = Runner(Script("echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\"}'; sleep 30"));
        var request = Request(resume: false);

        var run = runner.RunAsync(request, default);
        while (!runner.IsRunning(request.JobId))
        {
            await Task.Delay(20);
        }

        runner.Cancel(request.JobId);
        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.IsInstanceOfType<AgentRunOutcome.Cancelled>(outcome);
        Assert.IsFalse(runner.IsRunning(request.JobId));
    }

    [TestMethod]
    public async Task The_mcp_config_carries_a_bearer_token_is_private_and_is_deleted_afterwards()
    {
        var (runner, _, tokens) = Runner(
            Script("cfg=\"\"; while [ $# -gt 0 ]; do if [ \"$1\" = --mcp-config ]; then cfg=\"$2\"; fi; shift; done; cp \"$cfg\" \"$OUT/mcp-copy.json\"; stat -c %a \"$cfg\" > \"$OUT/mode.txt\"; cat \"$FIXTURE\""),
            mcpUrl: "http://127.0.0.1:7780/mcp");

        await runner.RunAsync(Request(resume: false), default);

        StringAssert.Contains(File.ReadAllText(Path.Combine(_dir, "mcp-copy.json")), "Bearer token-for-42");
        Assert.AreEqual("600", File.ReadAllText(Path.Combine(_dir, "mode.txt")).Trim());
        Assert.IsFalse(File.Exists(Path.Combine(_dir, "logs", "wi-1234", "mcp.json")), "deleted after the run");
        Assert.AreEqual(42L, tokens.Revoked.Single());
    }

    [TestMethod]
    public void Safe_environment_removes_infrastructure_keys_and_adds_subscription_auth()
    {
        var current = new Hashtable
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/agentd",
            ["Agentd__Discord__BotToken"] = "x",
            ["ConnectionStrings__agentd"] = "x",
            ["ANTHROPIC_API_KEY"] = "x",
            ["AZURE_CLIENT_SECRET"] = "x",
        };

        var env = SafeEnvironment.Build(current, new ClaudeOptions { ConfigDir = "/opt/agentd/claude/max-1", OAuthToken = "oauth" });

        CollectionAssert.AreEquivalent(new[] { "PATH", "HOME", "CLAUDE_CONFIG_DIR", "CLAUDE_CODE_OAUTH_TOKEN", "MCP_TOOL_TIMEOUT", "BASH_MAX_TIMEOUT_MS" }, env.Keys.ToList());
        Assert.AreEqual("600000", env["BASH_MAX_TIMEOUT_MS"], "a hung command ends after 10 minutes (Claude:CommandTimeout)");
        Assert.AreEqual("900000", env["MCP_TOOL_TIMEOUT"], "15 minutes: longer than the permission timeout");
        Assert.AreEqual("/opt/agentd/claude/max-1", env["CLAUDE_CONFIG_DIR"]);
    }

    private string Script(string body)
    {
        var path = Path.Combine(_dir, $"fake-claude-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, $"#!/usr/bin/env bash\nOUT=\"{_dir}\"\nFIXTURE=\"{Path.Combine(AppContext.BaseDirectory, "Claude", "Fixtures", "simple-text.jsonl")}\"\n{body}\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    [TestMethod]
    public async Task The_step_line_carries_the_model_claude_reports_or_none_when_it_never_started()
    {
        var steps = new RecordingSteps();
        var started = Runner(Script("echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\",\"model\":\"deepseek-flash\"}'; echo '{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"s\",\"model\":\"x\"}'"), steps: steps).Runner;
        var refused = Runner(Script("echo 'unrecognized_model' >&2; exit 1"), steps: steps).Runner;

        await started.RunAsync(Request(resume: false) with { Step = "implement", Profile = null }, default);
        await refused.RunAsync(Request(resume: false) with { Step = "implement" }, default);

        CollectionAssert.AreEqual(new[] { "implement:deepseek-flash", "implement:" }, steps.Calls, "once per run: the first init, else when the run ends");
    }

    [TestMethod]
    public async Task Every_turn_goes_in_the_prompt_log_with_its_rules_settings_and_how_it_ended()
    {
        var log = new RecordingPromptLog();
        var recorder = new PromptRecorder(log);
        var job = Runner(Script("cat \"$FIXTURE\""), prompts: recorder).Runner;
        var limited = Runner(Script("""
            echo '{"type":"rate_limit_event","rate_limit_info":{"status":"rejected","resetsAt":1790752800}}'
            exit 1
            """), prompts: recorder).Runner;
        var thread = new ClaudeBrainstormAgent(Options.Create(new ClaudeOptions { Binary = Script("""
            echo '{"type":"result","subtype":"success","is_error":false,"result":"Which pages first?","num_turns":1}'
            """), TranscriptRoot = Path.Combine(_dir, "logs") }), recorder);

        await job.RunAsync(Request(resume: false) with { Step = "implement", Model = "opus", Effort = "high" }, default);
        await limited.RunAsync(Request(resume: true), default);
        var reply = await thread.RunAsync(new Application.Ideas.BrainstormTurn(7, _dir, Guid.NewGuid(), false, "Review !3944", "sonnet", null, Application.Ideas.ThreadTurnKind.ReviewSession), default);

        var (started, finished) = (log.Started, log.Finished);
        Assert.AreEqual(("job", 42L, "implement", "opus", "high", false), (started[0].Source, started[0].SourceId, started[0].Step, started[0].Model, started[0].Effort, started[0].Resume));
        Assert.AreEqual(("Fix the login redirect; don't break `$HOME` or \"quotes\"", new ClaudeOptions().SystemPromptRules), (started[0].Prompt, started[0].Rules));
        Assert.AreEqual(("ok", (string?)null), (finished[0].Outcome, finished[0].Reply), "a job's transcript is on its page");
        Assert.AreEqual(("usage-limit", true), (finished[1].Outcome, started[1].Resume));
        Assert.AreEqual(("review-session", 7L, ClaudeBrainstormAgent.ReviewRules, "Review !3944"), (started[2].Source, started[2].SourceId, started[2].Rules, started[2].Prompt));
        Assert.AreEqual(("ok", "Which pages first?"), (finished[2].Outcome, finished[2].Reply));
        Assert.AreEqual("Which pages first?", reply.Text);
    }

    [TestMethod]
    public async Task A_review_that_runs_out_of_turns_is_asked_for_its_findings_in_the_same_session()
    {
        var log = new RecordingPromptLog();
        var agent = new ClaudeBrainstormAgent(Options.Create(new ClaudeOptions
        {
            Binary = Script("""
                printf '%s\n' "$@" > "$OUT/args-$(ls "$OUT" | grep -c '^args-').txt"
                if [[ "$*" == *"--resume"* ]]; then
                  echo '{"type":"result","subtype":"success","is_error":false,"result":"Findings so far","num_turns":2}'
                else
                  echo '{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":151}'
                fi
                """),
            TranscriptRoot = Path.Combine(_dir, "logs"),
        }), new PromptRecorder(log));
        var session = Guid.NewGuid();

        var reply = await agent.RunAsync(new Application.Ideas.BrainstormTurn(7, _dir, session, false, "Review !4070", Kind: Application.Ideas.ThreadTurnKind.Review), default);

        Assert.AreEqual("Findings so far", reply.Text);
        var first = File.ReadAllLines(Path.Combine(_dir, "args-0.txt")).ToList();
        var wrapUp = File.ReadAllLines(Path.Combine(_dir, "args-1.txt")).ToList();
        Assert.IsFalse(File.Exists(Path.Combine(_dir, "args-2.txt")), "one follow-up, not a loop");
        Assert.AreEqual("150", first[first.IndexOf("--max-turns") + 1]);
        Assert.AreEqual((ClaudeBrainstormAgent.WrapUpPrompt, session.ToString(), "5"),
            (wrapUp[wrapUp.IndexOf("-p") + 1], wrapUp[wrapUp.IndexOf("--resume") + 1], wrapUp[wrapUp.IndexOf("--max-turns") + 1]));
        Assert.AreEqual(("ok", "Findings so far"), (log.Finished.Single().Outcome, log.Finished.Single().Reply), "one turn in the prompt log");
    }

    [TestMethod]
    public async Task A_chat_that_runs_out_of_turns_says_so_and_isnt_run_again()
    {
        var agent = new ClaudeBrainstormAgent(Options.Create(new ClaudeOptions
        {
            Binary = Script("""
                echo run >> "$OUT/runs.txt"
                echo '{"type":"result","subtype":"error_max_turns","is_error":true,"num_turns":41}'
                """),
            TranscriptRoot = Path.Combine(_dir, "logs"),
        }));

        var reply = await agent.RunAsync(new Application.Ideas.BrainstormTurn(7, _dir, Guid.NewGuid(), false, "hi", Kind: Application.Ideas.ThreadTurnKind.Chat), default);

        Assert.IsNull(reply.Text);
        Assert.AreEqual("the agent ran out of turns (40) before it answered", reply.Error);
        Assert.HasCount(1, File.ReadAllLines(Path.Combine(_dir, "runs.txt")), "only reviews get the follow-up");
    }

    [TestMethod]
    public async Task A_review_turn_on_a_profile_runs_on_that_provider_without_the_claude_token()
    {
        var models = new Application.Jobs.ModelsOptions();
        models.Profiles["deepseek"] = new Application.Jobs.ModelProfile { BaseUrl = "https://api.deepseek.com/anthropic", Model = "deepseek-flash", ApiKey = "sk-review" };
        var agent = new ClaudeBrainstormAgent(Options.Create(new ClaudeOptions
        {
            Binary = Script("""
                printf '%s\n' "$@" > "$OUT/args.txt"
                env > "$OUT/env.txt"
                echo '{"type":"result","subtype":"success","is_error":false,"result":"done","num_turns":1}'
                """),
            TranscriptRoot = Path.Combine(_dir, "logs"),
            OAuthToken = "claude-subscription-token",
            Model = "opus",
        }), models: Options.Create(models));

        var reply = await agent.RunAsync(new Application.Ideas.BrainstormTurn(7, _dir, Guid.NewGuid(), false, "Review !3944", null, null, Application.Ideas.ThreadTurnKind.ReviewSession, Profile: "deepseek"), default);

        Assert.AreEqual("done", reply.Text);
        var env = File.ReadAllText(Path.Combine(_dir, "env.txt"));
        StringAssert.Contains(env, "ANTHROPIC_BASE_URL=https://api.deepseek.com/anthropic");
        StringAssert.Contains(env, "ANTHROPIC_AUTH_TOKEN=sk-review");
        StringAssert.Contains(env, "ANTHROPIC_MODEL=deepseek-flash");
        Assert.DoesNotContain("claude-subscription-token", env, "a turn on another provider can't fall back to the subscription");
        CollectionAssert.DoesNotContain(File.ReadAllLines(Path.Combine(_dir, "args.txt")), "opus", "the profile's model, never the Claude default");
    }

    [TestMethod]
    public async Task A_prompt_log_that_fails_or_is_off_never_fails_the_turn_and_long_text_is_cut()
    {
        var broken = new RecordingPromptLog { Fail = true };
        var off = new RecordingPromptLog();
        var cut = new RecordingPromptLog();

        var outcome = await Runner(Script("cat \"$FIXTURE\""), prompts: new PromptRecorder(broken)).Runner.RunAsync(Request(resume: false), default);
        await Runner(Script("cat \"$FIXTURE\""), prompts: new PromptRecorder(off, Options.Create(new Application.Prompts.PromptLogOptions { Enabled = false }))).Runner.RunAsync(Request(resume: false), default);
        await Runner(Script("cat \"$FIXTURE\""), prompts: new PromptRecorder(cut, Options.Create(new Application.Prompts.PromptLogOptions { MaxChars = 10 }))).Runner.RunAsync(Request(resume: false), default);

        Assert.IsInstanceOfType<AgentRunOutcome.Exited>(outcome);
        Assert.IsEmpty(off.Started);
        StringAssert.StartsWith(cut.Started.Single().Prompt, "Fix the lo\n… (cut");
    }

    [TestMethod]
    [DataRow(0, false, "ok")]
    [DataRow(1, false, "error")]
    [DataRow(0, true, "error")]
    public void A_job_turns_exit_is_its_outcome(int exitCode, bool isError, string expected) =>
        Assert.AreEqual(expected, ClaudeCodeRunner.Recorded(new AgentRunOutcome.Exited(exitCode, new AgentResultSummary(1, isError ? "error_max_turns" : null, isError))).Outcome);

    private sealed class RecordingPromptLog : Application.Prompts.IPromptLog
    {
        public List<Application.Prompts.PromptStart> Started { get; } = [];

        public List<(long Id, string Outcome, string? Failure, string? Reply)> Finished { get; } = [];

        public bool Fail { get; set; }

        public Task<long> StartAsync(Application.Prompts.PromptStart prompt, CancellationToken cancellationToken)
        {
            if (Fail)
            {
                throw new InvalidOperationException("the database is down");
            }

            Started.Add(prompt);
            return Task.FromResult((long)Started.Count);
        }

        public Task FinishAsync(long id, string outcome, string? failure, string? reply, CancellationToken cancellationToken)
        {
            Finished.Add((id, outcome, failure, reply));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Application.Prompts.PromptSummary>> ListAsync(Application.Prompts.PromptFilter filter, long? before, int limit, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Application.Prompts.PromptSummary>>([]);

        public Task<Application.Prompts.PromptDetail?> GetAsync(long id, CancellationToken cancellationToken) => Task.FromResult<Application.Prompts.PromptDetail?>(null);

        public Task<int> DeleteBeforeAsync(DateTimeOffset before, CancellationToken cancellationToken) => Task.FromResult(0);
    }

    private sealed class RecordingSteps : IStepAnnouncer
    {
        public List<string> Calls { get; } = [];

        public Task AnnounceAsync(AgentRunRequest turn, string? model, CancellationToken cancellationToken)
        {
            Calls.Add($"{turn.Step}:{model}");
            return Task.CompletedTask;
        }
    }

    private readonly Application.Jobs.JobActivity _activity = new();

    private (ClaudeCodeRunner Runner, RecordingEvents Events, FakeTokens Tokens) Runner(string binary, TimeSpan? idle = null, string? mcpUrl = null, IStepAnnouncer? steps = null, PromptRecorder? prompts = null, TimeSpan? startRetry = null)
    {
        var options = new ClaudeOptions
        {
            Binary = binary,
            TranscriptRoot = Path.Combine(_dir, "logs"),
            IdleTimeout = idle ?? TimeSpan.FromMinutes(1),
            McpUrl = mcpUrl,
            StartRetryWindow = startRetry ?? TimeSpan.Zero,
            StartRetryDelay = TimeSpan.FromMilliseconds(50),
        };
        var events = new RecordingEvents();
        var tokens = new FakeTokens();
        return (new ClaudeCodeRunner(Options.Create(options), events, tokens, _activity, NullLogger<ClaudeCodeRunner>.Instance, steps: steps, prompts: prompts), events, tokens);
    }

    private AgentRunRequest Request(bool resume) =>
        new(new JobId(42), WorkItemId.From(1234), new WorktreePath(_dir), new ClaudeSessionId(Guid.Parse("11111111-2222-3333-4444-555555555555")),
            "Fix the login redirect; don't break `$HOME` or \"quotes\"", resume);

    private sealed class RecordingEvents : IEventStore
    {
        public List<string> Types { get; } = [];

        public Task<long> AppendAsync(JobId? jobId, string type, string payloadJson, CancellationToken cancellationToken)
        {
            lock (Types)
            {
                Types.Add(type);
                return Task.FromResult((long)Types.Count);
            }
        }
    }

    private sealed class FakeTokens : IMcpTokenIssuer
    {
        public List<long> Revoked { get; } = [];

        public string Issue(JobId jobId) => $"token-for-{jobId}";

        public JobId? Validate(string token) => null;

        public void Revoke(JobId jobId) => Revoked.Add(jobId.Value);

        public string IssueChat(long chatId) => $"chat-token-{chatId}";

        public long? ValidateChat(string token) => null;

        public void RevokeChat(long chatId)
        {
        }
    }
}
