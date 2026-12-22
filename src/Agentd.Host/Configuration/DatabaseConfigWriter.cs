using System.Text.Json.Nodes;
using Agentd.Application.Setup;
using Microsoft.AspNetCore.DataProtection;

namespace Agentd.Host.Configuration;

/// <summary>
/// <see cref="IConfigWriter"/> over the settings document in the database: read-modify-write that saves only over the
/// version it read (another writer's change is never lost: it reads again and re-applies), then reloads the configuration
/// at once. Other agentd processes reload on the change notification.
/// </summary>
internal sealed class DatabaseConfigWriter(DatabaseConfig config, IConfiguration? configuration = null) : IConfigWriter
{
    public const int Attempts = 20;
    public const string SavedBy = "settings";

    public string? Read(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return JsonConfigDocument.Value(config.Document, key) ?? configuration?[$"{Options.AgentdOptions.Section}:{key}"];
    }

    public IReadOnlyList<string> Children(string section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return JsonConfigDocument.Children(config.Document, section)
            ?? (configuration is null ? [] : [.. configuration.GetSection($"{Options.AgentdOptions.Section}:{section}").GetChildren().Select(c => c.Key)]);
    }

    public string? OverriddenBy(string key) => ConfigurationLayers.OverriddenBy(configuration, $"{Options.AgentdOptions.Section}:{key}", secret: false);

    public string? SetBelow(string key) => ConfigurationLayers.SetBelow(configuration, $"{Options.AgentdOptions.Section}:{key}");

    public async Task SetAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        for (var attempt = 1; ; attempt++)
        {
            var stored = await config.Store.GetAsync(cancellationToken).ConfigureAwait(false);
            var root = (stored is null ? null : JsonConfigDocument.Parse(stored.Json)) ?? new JsonObject();
            foreach (var (key, value) in values)
            {
                JsonConfigDocument.Apply(root, key, value);
            }

            if (await config.Store.SaveAsync(root.ToJsonString(), stored?.Version ?? 0, SavedBy, cancellationToken).ConfigureAwait(false) is not null)
            {
                config.Reload();
                return;
            }

            if (attempt == Attempts)
            {
                throw new InvalidOperationException("The settings kept changing while saving; nothing was saved. Try again.");
            }

#pragma warning disable CA5394 // jitter, not security
            await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 50)), cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5394
        }
    }
}

/// <summary>The secrets in the database, encrypted with the same key ring as secrets.json; a change reloads the configuration.</summary>
internal sealed class DatabaseSecretStore(DatabaseConfig config) : ISecretStore
{
    public IReadOnlyList<SecretInfo> List() =>
        DatabaseConfig.Wait(config.Store.SecretsAsync(default)).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => new SecretInfo(s.Key, s.UpdatedAt, s.UpdatedBy)).ToList();

    public void Set(string key, string value, string by)
    {
        SecretStore.Validate(key, value);
        DatabaseConfig.Wait(config.Store.SetSecretAsync(key, config.Protector.Protect(value), by, default));
        config.Reload();
    }

    public bool Remove(string key)
    {
        var removed = DatabaseConfig.Wait(config.Store.RemoveSecretAsync(key, default));
        if (removed)
        {
            config.Reload();
        }

        return removed;
    }

    public (IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Unreadable) Load() =>
        config.Decrypt(DatabaseConfig.Wait(config.Store.SecretsAsync(default)), warn: false);
}
