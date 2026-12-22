using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Agentd.Application.Setup;
using Agentd.Infrastructure.Persistence.Repositories;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Agentd.Host.Configuration;

/// <summary>
/// agentd's settings and secrets in PostgreSQL (docs/architect/deployment.md §2a), when <c>Agentd:Config:Store</c> is
/// <c>Database</c> (an environment variable or the command line: it decides where everything else is read from). The
/// settings document takes <c>agentd.json</c>'s place and the secrets table <c>secrets.json</c>'s; the first start imports
/// both files once. One per process: the configuration source, the writer, the secret store and the change listener share it.
/// </summary>
internal sealed class DatabaseConfig : IAsyncDisposable
{
    public const string StoreKey = "Agentd:Config:Store";
    public const string Files = "Files";
    public const string Database = "Database";
    public const string ImportedBy = "import";

    private readonly NpgsqlDataSource _dataSource;
    private readonly TextWriter _warnings;
    private readonly Lock _reload = new();
    private volatile Snapshot _current = new(new JsonObject(), "{}", 0);

    public DatabaseConfig(string connectionString, ConfigHome home, TextWriter? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(home);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        Store = new ConfigDatabase(_dataSource);
        Home = home;
        Protector = SecretStore.CreateProtector(home);
        Provider = new DatabaseConfigurationProvider(this);
        _warnings = warnings ?? Console.Error;
    }

    public IConfigDatabase Store { get; }

    public ConfigHome Home { get; }

    /// <summary>Encrypts the secrets before they reach the database (the key ring in <c>~/.agentd/keys</c>).</summary>
    public IDataProtector Protector { get; }

    /// <summary>For the change listener's own connection.</summary>
    public NpgsqlDataSource DataSource => _dataSource;

    public DatabaseConfigurationProvider Provider { get; }

    /// <summary>The settings document as last loaded (read it, don't change it).</summary>
    public JsonObject Document => _current.Document;

    /// <summary>The last loaded document's version; 0 before anything was saved.</summary>
    public long Version => _current.Version;

    /// <summary>
    /// Whether <paramref name="configuration"/> (environment and command line included) selects the database. Throws for
    /// a value that's neither <c>Files</c> nor <c>Database</c>, so a typo never quietly falls back to the files.
    /// </summary>
    public static bool IsSelected(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration[StoreKey] switch
        {
            null or "" => false,
            var v when string.Equals(v, Files, StringComparison.OrdinalIgnoreCase) => false,
            var v when string.Equals(v, Database, StringComparison.OrdinalIgnoreCase) => true,
            var v => throw new InvalidOperationException($"{StoreKey} is '{v}': use {Files} (agentd.json and secrets.json, the default) or {Database}."),
        };
    }

    /// <summary>The instance behind <paramref name="configuration"/>'s database source, or null when it reads the files.</summary>
    public static DatabaseConfig? In(IConfiguration? configuration) =>
        (configuration as IConfigurationRoot)?.Providers.OfType<DatabaseConfigurationProvider>().FirstOrDefault()?.Config;

    /// <summary>The settings as configuration, without the <c>Agentd</c> prefix (like reading agentd.json alone).</summary>
    public IConfiguration Settings() =>
        new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(_current.Json))).Build();

    /// <summary>Loads again and tells the configuration's listeners (<c>IOptionsMonitor</c>): after a change, from here or another process.</summary>
    public void Reload()
    {
        lock (_reload)
        {
            Provider.Reload();
        }
    }

    /// <summary>
    /// The first start only (no settings saved yet): copies <c>agentd.json</c> and the secrets in <c>secrets.json</c> (still
    /// encrypted: the same key ring) into the database. The files stay where they are but aren't read any more.
    /// </summary>
    public bool ImportFiles()
    {
        if (Wait(Store.GetAsync(default)) is not null)
        {
            return false;
        }

        var have = Wait(Store.SecretsAsync(default)).Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var secrets = new SecretStore(Home).Encrypted().Where(s => !have.Contains(s.Info.Key)).ToList();
        foreach (var (info, protectedValue) in secrets)
        {
            Wait(Store.SetSecretAsync(info.Key, protectedValue, info.UpdatedBy, default));
        }

        // Settings last: they mark the import done, so a start that fails half-way imports again.
        var file = File.Exists(Home.ConfigFile);
        var json = file
            ? (JsonConfigDocument.Parse(File.ReadAllText(Home.ConfigFile)) ?? throw new InvalidDataException($"{Home.ConfigFile} isn't a JSON object.")).ToJsonString()
            : "{}";
        if (Wait(Store.SaveAsync(json, 0, ImportedBy, default)) is not null && (file || secrets.Count > 0))
        {
            _warnings.WriteLine($"agentd: {(file ? Home.ConfigFile : "no settings file")} and {secrets.Count} secret(s) imported into the database; agentd.json and secrets.json aren't read any more.");
        }

        return true;
    }

    /// <summary>The settings (prefixed <c>Agentd:</c>) and the secrets that decrypt, as configuration data.</summary>
    internal Dictionary<string, string?> Fetch()
    {
        var stored = Wait(Store.GetAsync(default));
        var json = stored?.Json ?? "{}";
        var snapshot = new Snapshot(JsonConfigDocument.Parse(json) ?? new JsonObject(), json, stored?.Version ?? 0);
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build().AsEnumerable())
        {
            if (value is not null)
            {
                data[$"{Options.AgentdOptions.Section}:{key}"] = value;
            }
        }

        foreach (var (key, value) in Decrypt(Wait(Store.SecretsAsync(default))).Values)
        {
            data[SecretStore.ConfigKey(key)] = value;
        }

        _current = snapshot;
        return data;
    }

    /// <summary>Decrypts each secret; the names of those that don't (another key ring) are reported, never the values.</summary>
    internal (IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Unreadable) Decrypt(IReadOnlyList<StoredSecret> secrets, bool warn = true)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new List<string>();
        foreach (var secret in secrets)
        {
            try
            {
                values[secret.Key] = Protector.Unprotect(secret.ProtectedValue);
            }
            catch (CryptographicException)
            {
                unreadable.Add(secret.Key);
                if (warn)
                {
                    _warnings.WriteLine($"warning: secret '{secret.Key}' can't be decrypted (was {Home.Keys} replaced?); skipped. Set it again with: agentd secrets set {secret.Key}");
                }
            }
        }

        return (values, unreadable);
    }

    public ValueTask DisposeAsync() => _dataSource.DisposeAsync();

    /// <summary>Configuration loads synchronously, and <see cref="ISecrets"/> is synchronous: no synchronization context in agentd.</summary>
    internal static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();

    internal static void Wait(Task task) => task.GetAwaiter().GetResult();

    private sealed record Snapshot(JsonObject Document, string Json, long Version);
}

/// <summary>Adds <see cref="DatabaseConfig"/>'s settings and secrets to the configuration, importing the files on the first start.</summary>
internal sealed class DatabaseConfigurationSource(DatabaseConfig config) : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder) => config.Provider;
}

internal sealed class DatabaseConfigurationProvider(DatabaseConfig config) : ConfigurationProvider
{
    private bool _imported;

    public DatabaseConfig Config => config;

    public override void Load()
    {
        try
        {
            if (!_imported)
            {
                config.ImportFiles();
                _imported = true;
            }

            Data = config.Fetch();
        }
        catch (NpgsqlException ex)
        {
            throw new InvalidOperationException($"agentd's configuration couldn't be read from the database ({DatabaseConfig.StoreKey} is {DatabaseConfig.Database}): {ex.Message}", ex);
        }
    }

    /// <summary>Loads again and fires the reload token (<see cref="DatabaseConfig.Reload"/>).</summary>
    public void Reload()
    {
        Load();
        OnReload();
    }
}
