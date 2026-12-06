using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace Agentd.Host.Configuration;

/// <summary>
/// Which configuration source wins for a key (see <see cref="AgentdConfiguration.AddConfigHome"/>): Settings says so when
/// a source above agentd.json or secrets.json (or the database's settings and secrets) supplies the running value, since saving there then changes nothing.
/// </summary>
internal static class ConfigurationLayers
{
    /// <summary>What supplies <paramref name="key"/> (a full path, <c>Agentd:…</c>) over agentd.json (<paramref name="secret"/>: over secrets.json), or null.</summary>
    public static string? OverriddenBy(IConfiguration? configuration, string key, bool secret)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return null;
        }

        var providers = root.Providers.ToList();
        if (Layers(providers) is not { } layers)
        {
            return null;
        }

        var layer = secret ? layers.Secrets : layers.Settings;
        var winner = providers.FindLastIndex(p => p.TryGet(key, out var value) && !string.IsNullOrEmpty(value));
        return winner <= layer ? null : providers[winner] switch
        {
            KeyVaultConfigurationSource.Provider vault => $"Key Vault ({vault.Vault})",
            SecretsConfigurationSource.Provider or DatabaseConfigurationProvider => "the secret store",
            _ => "an environment variable or the command line",
        };
    }

    /// <summary>What supplies <paramref name="key"/> (a full path, <c>Agentd:…</c>) under agentd.json, or null.</summary>
    public static string? SetBelow(IConfiguration? configuration, string key)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return null;
        }

        var providers = root.Providers.ToList();
        return providers.Take(Math.Max(Layers(providers)?.Settings ?? 0, 0)).LastOrDefault(p => p.TryGet(key, out var value) && !string.IsNullOrEmpty(value)) switch
        {
            null => null,
            FileConfigurationProvider file => file.Source.Path ?? "a settings file",
            EnvironmentVariablesConfigurationProvider => "an environment variable",
            CommandLineConfigurationProvider => "the command line",
            _ => "agentd's built-in defaults",
        };
    }

    /// <summary>
    /// The providers' positions of the settings and the secrets: agentd.json just before secrets.json, or the database's
    /// one provider for both. Null when neither is there.
    /// </summary>
    private static (int Settings, int Secrets)? Layers(List<IConfigurationProvider> providers)
    {
        var database = providers.FindIndex(p => p is DatabaseConfigurationProvider);
        if (database >= 0)
        {
            return (database, database);
        }

        var secrets = providers.FindIndex(p => p is SecretsConfigurationSource.Provider);
        return secrets < 0 ? null : (secrets - 1, secrets);
    }
}
