using Agentd.Infrastructure.Claude;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.Tests.Claude;

[TestClass]
public sealed class ClaudeOptionsTests
{
    [TestMethod]
    public void Git_fetch_is_allowed_in_both_modes_and_push_in_neither()
    {
        var options = new ClaudeOptions();

        CollectionAssert.Contains(options.AllowedTools.ToList(), "Bash(git fetch:*)");
        CollectionAssert.Contains(options.ReadOnlyTools.ToList(), "Bash(git fetch:*)");
        Assert.IsFalse(options.AllowedTools.Concat(options.ReadOnlyTools).Any(t => t.Contains("git push", StringComparison.Ordinal)), "pushing stays with agentd");
    }

    [TestMethod]
    public void With_mcp_the_cli_sends_permission_prompts_to_agentd()
    {
        var request = new Agentd.Application.Ports.AgentRunRequest(new Agentd.Domain.Jobs.ValueObjects.JobId(1), Agentd.Domain.Jobs.ValueObjects.WorkItemId.From(5615),
            new Agentd.Domain.Jobs.ValueObjects.WorktreePath("/wt"), Agentd.Domain.Jobs.ValueObjects.ClaudeSessionId.New(), "go", false);

        var withMcp = ClaudeArgs.Build(request, new ClaudeOptions(), "/tmp/mcp.json").ToList();
        var without = ClaudeArgs.Build(request, new ClaudeOptions(), null).ToList();

        Assert.AreEqual("mcp__agentd__permission", withMcp[withMcp.IndexOf("--permission-prompt-tool") + 1]);
        CollectionAssert.Contains(withMcp, "--strict-mcp-config", "only agentd's MCP server, no claude.ai connectors");
        CollectionAssert.Contains(without, "--strict-mcp-config", "and no MCP at all without agentd's");
        CollectionAssert.DoesNotContain(without, "--permission-prompt-tool", "no MCP server: nothing could answer");
    }

    [TestMethod]
    public void Brainstorm_turns_are_read_only_isolated_and_use_the_ideas_model_and_effort()
    {
        var args = ClaudeBrainstormAgent.Args(new Agentd.Application.Ideas.BrainstormTurn(1, "/wt", Guid.NewGuid(), false, "hi", "opus", "high"), new ClaudeOptions()).ToList();

        Assert.AreEqual("opus", args[args.IndexOf("--model") + 1]);
        Assert.AreEqual("high", args[args.IndexOf("--effort") + 1]);
        CollectionAssert.Contains(args, "--strict-mcp-config");
        Assert.AreEqual("Edit,Write,MultiEdit,NotebookEdit", args[args.IndexOf("--disallowedTools") + 1]);
        var tools = args[args.IndexOf("--allowedTools") + 1];
        Assert.DoesNotContain("mcp__", tools, "no agentd tools: ideas aren't jobs");
        Assert.DoesNotContain("git commit", tools);
        CollectionAssert.DoesNotContain(args, "--mcp-config");
    }

    [TestMethod]
    [DataRow(Agentd.Application.Ideas.ThreadTurnKind.Review, ClaudeBrainstormAgent.ReviewMaxTurns)]
    [DataRow(Agentd.Application.Ideas.ThreadTurnKind.ReviewSession, ClaudeBrainstormAgent.ReviewMaxTurns)]
    [DataRow(Agentd.Application.Ideas.ThreadTurnKind.ReviewAsk, ClaudeBrainstormAgent.MaxTurns)]
    [DataRow(Agentd.Application.Ideas.ThreadTurnKind.Chat, ClaudeBrainstormAgent.MaxTurns)]
    [DataRow(Agentd.Application.Ideas.ThreadTurnKind.Brainstorm, ClaudeBrainstormAgent.MaxTurns)]
    public void Reviews_get_more_turns_than_other_thread_turns(Agentd.Application.Ideas.ThreadTurnKind kind, int expected)
    {
        var args = ClaudeBrainstormAgent.Args(new Agentd.Application.Ideas.BrainstormTurn(1, "/wt", Guid.NewGuid(), false, "hi", Kind: kind), new ClaudeOptions()).ToList();
        var wrapUp = ClaudeBrainstormAgent.Args(new Agentd.Application.Ideas.BrainstormTurn(1, "/wt", Guid.NewGuid(), true, "hi", Kind: kind), new ClaudeOptions(), maxTurns: 5).ToList();

        Assert.AreEqual(expected.ToString(System.Globalization.CultureInfo.InvariantCulture), args[args.IndexOf("--max-turns") + 1]);
        Assert.AreEqual("5", wrapUp[wrapUp.IndexOf("--max-turns") + 1]);
    }

    [TestMethod]
    public void Review_turns_get_the_reviewer_instructions_and_stay_read_only()
    {
        var turn = new Agentd.Application.Ideas.BrainstormTurn(7, "/wt", Guid.NewGuid(), true, "review PR 12", "sonnet", null, Agentd.Application.Ideas.ThreadTurnKind.Review);
        var args = ClaudeBrainstormAgent.Args(turn, new ClaudeOptions()).ToList();

        Assert.AreEqual(ClaudeBrainstormAgent.ReviewRules, args[args.IndexOf("--append-system-prompt") + 1]);
        StringAssert.Contains(ClaudeBrainstormAgent.ReviewRules, "```review-findings");
        StringAssert.Contains(ClaudeBrainstormAgent.ReviewRules, Agentd.Application.Reviews.ReviewRubric.Text, "the shared rubric, the same for every runner");
        StringAssert.Contains(ClaudeBrainstormAgent.ReviewRules, Agentd.Application.Reviews.ReviewRubric.Format);
        Assert.AreEqual("Edit,Write,MultiEdit,NotebookEdit", args[args.IndexOf("--disallowedTools") + 1]);
        Assert.AreEqual(("--resume", "sonnet"), (args[args.IndexOf("--resume")], args[args.IndexOf("--model") + 1]));
        CollectionAssert.DoesNotContain(args, "--effort", "no effort given: the CLI default");
    }

    [TestMethod]
    public void Follow_up_turns_after_a_merge_are_talk_only()
    {
        var turn = new Agentd.Application.Ideas.BrainstormTurn(7, "/wt", Guid.NewGuid(), true, "q", Kind: Agentd.Application.Ideas.ThreadTurnKind.FollowUp);
        var args = ClaudeBrainstormAgent.Args(turn, new ClaudeOptions()).ToList();

        Assert.AreEqual(ClaudeBrainstormAgent.FollowUpRules, args[args.IndexOf("--append-system-prompt") + 1]);
        StringAssert.Contains(ClaudeBrainstormAgent.FollowUpRules, "!run <work item id>");
        Assert.AreEqual("Edit,Write,MultiEdit,NotebookEdit", args[args.IndexOf("--disallowedTools") + 1]);
        CollectionAssert.DoesNotContain(args, "--mcp-config", "no agentd job tools: no finish, no publish");
    }

    [TestMethod]
    public void Configured_tools_are_added_to_the_defaults()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentd:Claude:AllowedTools:0"] = "Bash(git rev-parse:*)",
            ["Agentd:Claude:ReadOnlyTools:0"] = "Bash(git branch:*)",
        }).Build();
        using var services = new ServiceCollection().AddOptions<ClaudeOptions>().Bind(config.GetSection(ClaudeOptions.Section)).Services.BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<ClaudeOptions>>().Value;

        CollectionAssert.Contains(options.AllowedTools.ToList(), "Bash(git rev-parse:*)");
        CollectionAssert.Contains(options.AllowedTools.ToList(), "Bash(git fetch:*)", "defaults are kept");
        CollectionAssert.Contains(options.ReadOnlyTools.ToList(), "Bash(git branch:*)");
        CollectionAssert.Contains(options.ReadOnlyTools.ToList(), "Read");
    }

    [TestMethod]
    public void A_chat_turn_gets_the_chat_rules_and_one_add_dir_per_repository()
    {
        var turn = new Agentd.Application.Ideas.BrainstormTurn(1, "/wt/sysmin/chat-1", Guid.NewGuid(), false, "where?", Kind: Agentd.Application.Ideas.ThreadTurnKind.Chat,
            AddDirs: ["/wt/portal/chat-1", "/wt/api/chat-1"]);

        var args = ClaudeBrainstormAgent.Args(turn, new ClaudeOptions()).ToList();

        Assert.AreEqual(ClaudeBrainstormAgent.ChatRules, args[args.IndexOf("--append-system-prompt") + 1]);
        var dirs = args.Select((a, i) => (a, i)).Where(x => x.a == "--add-dir").Select(x => args[x.i + 1]).ToList();
        CollectionAssert.AreEqual(new[] { "/wt/portal/chat-1", "/wt/api/chat-1" }, dirs);
        CollectionAssert.Contains(args, "Edit,Write,MultiEdit,NotebookEdit", "read-only");
    }

    [TestMethod]
    public void Only_fix_it_may_edit_and_it_still_never_commits_or_pushes()
    {
        var fix = ClaudeBrainstormAgent.Args(new Agentd.Application.Ideas.BrainstormTurn(1, "/wt/sysmin/review-fix-1", Guid.NewGuid(), false, "fix",
            Kind: Agentd.Application.Ideas.ThreadTurnKind.ReviewFix), new ClaudeOptions()).ToList();
        var review = ClaudeBrainstormAgent.Args(new Agentd.Application.Ideas.BrainstormTurn(1, "/wt/sysmin/review-session-1", Guid.NewGuid(), false, "review",
            Kind: Agentd.Application.Ideas.ThreadTurnKind.ReviewSession), new ClaudeOptions()).ToList();

        Assert.AreEqual(ClaudeBrainstormAgent.ReviewFixRules, fix[fix.IndexOf("--append-system-prompt") + 1]);
        Assert.AreEqual("acceptEdits", fix[fix.IndexOf("--permission-mode") + 1]);
        var tools = fix[fix.IndexOf("--allowedTools") + 1].Split(',');
        CollectionAssert.IsSubsetOf(new[] { "Edit", "Write", "Read" }, tools);
        Assert.IsFalse(tools.Any(t => t.Contains("git commit", StringComparison.Ordinal) || t.Contains("git push", StringComparison.Ordinal)), "agentd commits and pushes, never the agent");
        CollectionAssert.DoesNotContain(fix, "Edit,Write,MultiEdit,NotebookEdit");
        CollectionAssert.Contains(review, "Edit,Write,MultiEdit,NotebookEdit", "every other turn stays read-only");
        CollectionAssert.DoesNotContain(review, "acceptEdits");
    }

    [TestMethod]
    public void Only_a_turn_with_a_token_gets_agentds_tools()
    {
        var chat = new Agentd.Application.Ideas.BrainstormTurn(1, "/wt", Guid.NewGuid(), false, "q", Kind: Agentd.Application.Ideas.ThreadTurnKind.Chat, McpToken: "chat-token");
        var idea = new Agentd.Application.Ideas.BrainstormTurn(1, "/wt", Guid.NewGuid(), false, "q");

        var withTools = ClaudeBrainstormAgent.Args(chat, new ClaudeOptions(), "/logs/chat-1/mcp.json").ToList();
        var without = ClaudeBrainstormAgent.Args(idea, new ClaudeOptions(), null).ToList();

        Assert.AreEqual("/logs/chat-1/mcp.json", withTools[withTools.IndexOf("--mcp-config") + 1]);
        StringAssert.Contains(withTools[withTools.IndexOf("--allowedTools") + 1], "mcp__agentd");
        CollectionAssert.Contains(withTools, "--strict-mcp-config", "only agentd's server, never the user's");
        CollectionAssert.DoesNotContain(without, "--mcp-config");
        Assert.DoesNotContain("mcp__", without[without.IndexOf("--allowedTools") + 1]);
        StringAssert.EndsWith(withTools[withTools.IndexOf("--append-system-prompt") + 1], ClaudeBrainstormAgent.ArtifactRule, "a turn with tools is told to publish artifacts when asked");
        Assert.AreEqual(ClaudeBrainstormAgent.Rules, without[without.IndexOf("--append-system-prompt") + 1]);
        StringAssert.Contains(new ClaudeOptions().SystemPromptRules, "publish it with `publish_artifact` right away");
    }
}
