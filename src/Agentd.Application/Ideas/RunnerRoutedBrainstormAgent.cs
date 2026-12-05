using Agentd.Application.Jobs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Ideas;

/// <summary>
/// The <see cref="IBrainstormAgent"/> everyone gets: sends each thread turn to the agent CLI its profile runs on
/// (<see cref="ModelProfile.Runner"/>), each registered as a keyed <see cref="IBrainstormAgent"/> under its
/// <see cref="AgentRunners"/> name. A turn without a profile runs on Claude Code.
/// </summary>
public sealed class RunnerRoutedBrainstormAgent(IServiceProvider services, IOptions<ModelsOptions>? models = null) : IBrainstormAgent
{
    public async Task<BrainstormReply> RunAsync(BrainstormTurn turn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(turn);
        var runner = Runner(turn.Profile);
        if (!string.Equals(runner, AgentRunners.ClaudeCode, StringComparison.OrdinalIgnoreCase) && turn.Kind == ThreadTurnKind.ReviewFix)
        {
            // Fix it edits the checkout; only Claude Code's turns are set up to edit (agentd commits and pushes).
            return new BrainstormReply(null, null, $"profile '{turn.Profile}' runs on {runner}, which can't edit code yet: pick a Claude profile to fix findings");
        }

        if (services.GetKeyedService<IBrainstormAgent>(Key(runner)) is not { } agent)
        {
            return new BrainstormReply(null, null, $"the {runner} runner isn't available in this agentd build");
        }

        return await agent.RunAsync(turn, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The registered key of a runner's agent (case-insensitive names, one key each).</summary>
    public static string Key(string runner) => AgentRunners.IsAntigravity(runner) ? AgentRunners.Antigravity : AgentRunners.ClaudeCode;

    private string Runner(string? profile) =>
        profile is { Length: > 0 } && models is not null && models.Value.Profiles.TryGetValue(profile, out var p) && p.Runner is { Length: > 0 } runner
            ? runner
            : AgentRunners.ClaudeCode;
}
