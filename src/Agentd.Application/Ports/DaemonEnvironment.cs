namespace Agentd.Application.Ports;

/// <summary>
/// agentd's own settings and secrets in its process environment (connection strings, the PAT, API keys, telemetry), which
/// no process running a repository's code gets: an agent, or git running the repository's hooks on agentd's commits.
/// </summary>
public static class DaemonEnvironment
{
    private static readonly string[] s_prefixes =
    [
        "Agentd__", "AGENTD_", "ConnectionStrings__", "ASPNETCORE_", "DOTNET_", "OTEL_", "AZURE_", "services__",
        "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "AZURE_DEVOPS_EXT_PAT",
    ];

    /// <summary>The variable is agentd's own (compared ignoring case, as Windows does).</summary>
    public static bool IsDaemonOnly(string name) =>
        s_prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}
