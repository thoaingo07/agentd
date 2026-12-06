using Agentd.Host.Configuration;
using Agentd.Host.Setup;
using Agentd.Host.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Agentd.Host.Tests.Configuration;

[TestClass]
[TestCategory("Integration")]
public sealed class DatabaseConfigTests : IDisposable
{
    private const string Pat = "pat-SECRET-0123456789";
    private static PostgreSqlContainer? s_container;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "agentd-dbconfig-" + Guid.NewGuid().ToString("N"));
    private readonly ConfigHome _home;
    private readonly List<DatabaseConfig> _configs = [];

    public DatabaseConfigTests() => _home = new ConfigHome(_root).EnsureCreated();

    public TestContext TestContext { get; set; } = null!;

    [ClassInitialize]
    public static async Task StartAsync(TestContext _)
    {
        s_container = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await s_container.StartAsync();
    }

    [ClassCleanup]
    public static async Task StopAsync()
    {
        if (s_container is not null)
        {
            await s_container.DisposeAsync();
        }
    }

    public void Dispose()
    {
        foreach (var config in _configs)
        {
            config.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task The_first_start_imports_agentd_json_and_secrets_json_once()
    {
        var cs = await CreateDatabaseAsync("dbconfig_import");
        File.WriteAllText(_home.ConfigFile, """{ /* by hand */ "AzureDevOps": { "Organization": "myorg" }, "Repositories": { "Items": [ { "Name": "sysmin" } ] }, }""");
        new SecretStore(_home).Set("AzureDevOps:Pat", Pat, "tngo");

        var config = Configure(cs);
        File.WriteAllText(_home.ConfigFile, """{ "AzureDevOps": { "Organization": "changed-on-disk" } }""");
        new SecretStore(_home).Set("Late:Secret", "late", "tngo");
        var again = Configure(cs);

        Assert.AreEqual("myorg", config["Agentd:AzureDevOps:Organization"]);
        Assert.AreEqual("sysmin", config["Agentd:Repositories:Items:0:Name"]);
        Assert.AreEqual(Pat, config["Agentd:AzureDevOps:Pat"], "imported encrypted, decrypts with the same key ring");
        Assert.AreEqual("myorg", again["Agentd:AzureDevOps:Organization"], "the files aren't read once imported");
        Assert.IsNull(again["Agentd:Late:Secret"]);
        var stored = (await DatabaseConfig.In(config)!.Store.SecretsAsync(default)).Single();
        Assert.AreEqual(("AzureDevOps:Pat", "tngo"), (stored.Key, stored.UpdatedBy));
        Assert.DoesNotContain(Pat, stored.ProtectedValue, "never in plain text in the database");
    }

    [TestMethod]
    public async Task Settings_saved_through_the_writer_apply_at_once_and_the_environment_still_wins()
    {
        var cs = await CreateDatabaseAsync("dbconfig_writer");
        var config = Configure(cs, "--Agentd:Scheduler:Enabled=false");
        var database = DatabaseConfig.In(config)!;
        var writer = new DatabaseConfigWriter(database, config);
        var reloaded = false;
        ((IConfiguration)config).GetReloadToken().RegisterChangeCallback(_ => reloaded = true, null);

        await writer.SetAsync(new Dictionary<string, string?> { ["Models:Profiles:fable:Kind"] = "ClaudeSubscription", ["Scheduler:Enabled"] = "true" }, default);
        await writer.SetAsync(new Dictionary<string, string?> { ["models:profiles:FABLE:Model"] = "claude-fable-5-2" }, default);

        Assert.IsTrue(reloaded, "IOptionsMonitor sees the change");
        Assert.AreEqual("claude-fable-5-2", config["Agentd:Models:Profiles:fable:Model"]);
        Assert.AreEqual("ClaudeSubscription", writer.Read("Models:Profiles:fable:Kind"));
        CollectionAssert.AreEqual(new[] { "fable" }, writer.Children("Models:Profiles").ToArray(), "one profile: keys match case-insensitively");
        Assert.AreEqual("false", config["Agentd:Scheduler:Enabled"], "the command line beats the database");
        Assert.AreEqual("an environment variable or the command line", writer.OverriddenBy("Scheduler:Enabled"));
        Assert.IsNull(writer.OverriddenBy("Models:Profiles:fable:Model"));
        Assert.AreEqual(3, database.Version, "the import saved version 1");
    }

    [TestMethod]
    public async Task Two_processes_saving_at_once_both_keep_their_change()
    {
        var cs = await CreateDatabaseAsync("dbconfig_race");
        var writers = Enumerable.Range(0, 8).Select(_ => Configure(cs)).Select(c => new DatabaseConfigWriter(DatabaseConfig.In(c)!, c)).ToList();

        await Task.WhenAll(writers.Select((w, i) => w.SetAsync(new Dictionary<string, string?> { [$"Writers:w{i}"] = "yes" }, default)));

        var settings = DatabaseConfig.In(Configure(cs))!.Settings();
        Assert.AreEqual(8, settings.GetSection("Writers").GetChildren().Count(), "a stale save reads again and re-applies");
    }

    [TestMethod]
    public async Task Secrets_are_stored_encrypted_and_apply_at_once()
    {
        var cs = await CreateDatabaseAsync("dbconfig_secrets");
        var config = Configure(cs);
        var store = new DatabaseSecretStore(DatabaseConfig.In(config)!);
        var secrets = new StoredSecrets(store, config);

        secrets.Store("AzureDevOps:Pat", Pat, "admin");

        Assert.AreEqual(Pat, config["Agentd:AzureDevOps:Pat"]);
        Assert.AreEqual(Pat, secrets.TryGet("AzureDevOps:Pat"));
        Assert.AreEqual("admin", secrets.Status("AzureDevOps:Pat").UpdatedBy);
        Assert.ThrowsExactly<ArgumentException>(() => store.Set("bad key", "x", "admin"));
        Assert.IsTrue(secrets.Remove("AzureDevOps:Pat"));
        Assert.IsNull(config["Agentd:AzureDevOps:Pat"]);
        Assert.IsFalse(secrets.Remove("AzureDevOps:Pat"));
    }

    [TestMethod]
    public async Task A_change_from_another_process_reloads_through_the_listener()
    {
        var cs = await CreateDatabaseAsync("dbconfig_listen");
        var config = Configure(cs);
        var other = Configure(cs);
        using var listener = new ConfigChangeListener(DatabaseConfig.In(config)!, NullLogger<ConfigChangeListener>.Instance);
        await listener.StartAsync(TestContext.CancellationToken);
        try
        {
            using var reloaded = new SemaphoreSlim(0);
            ((IConfiguration)config).GetReloadToken().RegisterChangeCallback(_ => reloaded.Release(), null);
            await reloaded.WaitAsync(TimeSpan.FromSeconds(10), TestContext.CancellationToken);   // the reload after connecting

            new DatabaseSecretStore(DatabaseConfig.In(other)!).Set("Messaging:Providers:discord:BotToken", "bot-token", "cli");

            for (var i = 0; i < 100 && config["Agentd:Messaging:Providers:discord:BotToken"] is null; i++)
            {
                await Task.Delay(100, TestContext.CancellationToken);
            }

            Assert.AreEqual("bot-token", config["Agentd:Messaging:Providers:discord:BotToken"]);
        }
        finally
        {
            await listener.StopAsync(CancellationToken.None);
        }
    }

    [TestMethod]
    public void The_store_needs_a_connection_string_and_a_known_name()
    {
        var missing = Assert.ThrowsExactly<InvalidOperationException>(() => new ConfigurationManager().AddConfigHome(_home, ["--Agentd:Config:Store=database"]));
        var typo = Assert.ThrowsExactly<InvalidOperationException>(() => new ConfigurationManager().AddConfigHome(_home, ["--Agentd:Config:Store=Databse"]));
        var files = new ConfigurationManager();
        files.AddConfigHome(_home, ["--Agentd:Config:Store=Files"]);

        Assert.Contains("no connection string", missing.Message);
        Assert.Contains("'Databse'", typo.Message);
        Assert.IsNull(DatabaseConfig.In(files));
    }

    private ConfigurationManager Configure(string connectionString, params string[] args)
    {
        var config = new ConfigurationManager();
        config.AddConfigHome(_home, ["--Agentd:Config:Store=Database", $"--ConnectionStrings:agentd={connectionString}", .. args], _ => null);
        _configs.Add(DatabaseConfig.In(config)!);
        return config;
    }

    private static async Task<string> CreateDatabaseAsync(string name)
    {
        var admin = s_container!.GetConnectionString();
        await using (var source = NpgsqlDataSource.Create(admin))
        await using (var command = source.CreateCommand($"CREATE DATABASE \"{name}\""))
        {
            await command.ExecuteNonQueryAsync();
        }

        var cs = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
        var migrated = await new NpgsqlDatabaseProbe(NullLoggerFactory.Instance).MigrateAsync(cs, CancellationToken.None);
        Assert.IsTrue(migrated.Ok, migrated.Message);
        return cs;
    }
}
