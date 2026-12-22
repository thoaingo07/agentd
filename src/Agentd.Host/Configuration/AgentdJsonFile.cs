using System.Text.Json;
using System.Text.Json.Nodes;
using Agentd.Application.Setup;

namespace Agentd.Host.Configuration;

/// <summary>
/// Writes <c>~/.agentd/config/agentd.json</c> for the setup wizard, Settings and <c>agentd init</c>: read-modify-write
/// under a lock file, then an atomic rename of a 0600 temp file. Keys are matched case-insensitively, like
/// configuration; comments in the file don't survive a write.
/// </summary>
internal sealed class AgentdJsonFile(ConfigHome home, IConfiguration? configuration = null) : IConfigWriter, IDisposable
{
    private static readonly JsonSerializerOptions s_write = new() { WriteIndented = true };
    private readonly SemaphoreSlim _lock = new(1, 1);

    public string? Read(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return JsonConfigDocument.Value(Load(), key) ?? configuration?[$"{Options.AgentdOptions.Section}:{key}"];
    }

    public string? OverriddenBy(string key) => ConfigurationLayers.OverriddenBy(configuration, $"{Options.AgentdOptions.Section}:{key}", secret: false);

    public string? SetBelow(string key) => ConfigurationLayers.SetBelow(configuration, $"{Options.AgentdOptions.Section}:{key}");

    public IReadOnlyList<string> Children(string section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return JsonConfigDocument.Children(Load(), section) ?? (configuration is null ? [] : [.. configuration.GetSection($"{Options.AgentdOptions.Section}:{section}").GetChildren().Select(c => c.Key)]);
    }

    public async Task SetAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var dir = Path.GetDirectoryName(home.ConfigFile)!;
            Directory.CreateDirectory(dir);
            using var _ = new FileStream(Path.Combine(dir, "agentd.json.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var root = Load() ?? new JsonObject();
            foreach (var (key, value) in values)
            {
                JsonConfigDocument.Apply(root, key, value);
            }

            var temp = $"{home.ConfigFile}.{Guid.NewGuid():N}.tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(temp, options))
            {
                await JsonSerializer.SerializeAsync(stream, root, s_write, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, home.ConfigFile, overwrite: true);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();

    private JsonObject? Load() => File.Exists(home.ConfigFile) ? JsonConfigDocument.Parse(File.ReadAllText(home.ConfigFile)) : null;
}
