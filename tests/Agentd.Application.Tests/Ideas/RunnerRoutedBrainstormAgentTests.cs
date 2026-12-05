using Agentd.Application.Ideas;
using Agentd.Application.Jobs;
using Microsoft.Extensions.DependencyInjection;

namespace Agentd.Application.Tests.Ideas;

[TestClass]
public sealed class RunnerRoutedBrainstormAgentTests
{
    [TestMethod]
    [DataRow(null, "claude")]
    [DataRow("deepseek", "claude")]
    [DataRow("Gemini", "agy")]
    [DataRow("unknown", "claude")]
    public async Task A_turn_runs_on_its_profiles_runner(string? profile, string expected)
    {
        var agent = Router(withAntigravity: true);

        var reply = await agent.RunAsync(Turn(profile, ThreadTurnKind.ReviewSession), CancellationToken.None);

        Assert.AreEqual(expected, reply.Text);
    }

    [TestMethod]
    public async Task Fix_it_never_runs_on_antigravity()
    {
        var agent = Router(withAntigravity: true);

        var reply = await agent.RunAsync(Turn("gemini", ThreadTurnKind.ReviewFix), CancellationToken.None);

        Assert.IsNull(reply.Text);
        Assert.Contains("can't edit code yet", reply.Error ?? string.Empty);
    }

    [TestMethod]
    public async Task A_runner_this_build_lacks_answers_with_an_error()
    {
        var agent = Router(withAntigravity: false);

        var reply = await agent.RunAsync(Turn("gemini", ThreadTurnKind.Chat), CancellationToken.None);

        Assert.IsNull(reply.Text);
        Assert.Contains("isn't available", reply.Error ?? string.Empty);
    }

    private static BrainstormTurn Turn(string? profile, ThreadTurnKind kind) =>
        new(1, "/tmp/wt", Guid.NewGuid(), false, "review it", Kind: kind, Profile: profile);

    private static RunnerRoutedBrainstormAgent Router(bool withAntigravity)
    {
        var models = new ModelsOptions();
        models.Profiles["deepseek"] = new ModelProfile { BaseUrl = "https://api.deepseek.com/anthropic", ApiKey = "sk-test" };
        models.Profiles["gemini"] = new ModelProfile { Runner = "antigravity" };
        var services = new ServiceCollection().AddKeyedSingleton<IBrainstormAgent>(AgentRunners.ClaudeCode, new Named("claude"));
        if (withAntigravity)
        {
            services.AddKeyedSingleton<IBrainstormAgent>(AgentRunners.Antigravity, new Named("agy"));
        }

        return new RunnerRoutedBrainstormAgent(services.BuildServiceProvider(), Microsoft.Extensions.Options.Options.Create(models));
    }

    private sealed class Named(string name) : IBrainstormAgent
    {
        public Task<BrainstormReply> RunAsync(BrainstormTurn turn, CancellationToken cancellationToken) => Task.FromResult(new BrainstormReply(name, null, null));
    }
}
