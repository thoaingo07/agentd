using Agentd.Application.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentd.Infrastructure.Claude;

public static class DependencyInjection
{
    public static IServiceCollection AddClaude(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ClaudeOptions>().Bind(configuration.GetSection(ClaudeOptions.Section));
        services.AddSingleton<PromptRecorder>();   // the prompt log (docs/architect/prompt-log.md)
        services.AddSingleton<IAgentRunner, ClaudeCodeRunner>();
        services.AddSingleton<Application.Permissions.IToolAllowlist, ClaudeToolAllowlist>();
        // Thread turns go to the CLI their profile runs on; Claude Code's agent is the one for the ClaudeCode runner.
        services.AddKeyedSingleton<Application.Ideas.IBrainstormAgent, ClaudeBrainstormAgent>(Application.Jobs.AgentRunners.ClaudeCode);
        services.AddSingleton<Application.Ideas.IBrainstormAgent, Application.Ideas.RunnerRoutedBrainstormAgent>();
        services.AddSingleton<Application.Messaging.ITranscriptReader, TranscriptReader>();
        services.AddSingleton<Application.Setup.IClaudeProbe, ClaudeCliProbe>();
        return services;
    }
}
