using System.Text.Json.Nodes;
using Agentd.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace Agentd.Infrastructure.Tests.Persistence;

[TestClass]
[TestCategory("Integration")]
public sealed class ConfigDatabaseTests
{
    [TestMethod]
    public async Task The_settings_document_saves_only_over_the_version_it_read()
    {
        await using var db = await Database.CreateMigratedAsync("config_document_versions");
        var store = new ConfigDatabase(db);

        var empty = await store.GetAsync(default);
        var first = await store.SaveAsync("""{"Scheduler":{"Enabled":true}}""", 0, "setup", default);
        var again = await store.SaveAsync("""{"Scheduler":{"Enabled":false}}""", 0, "import", default);
        var second = await store.SaveAsync("""{"Scheduler":{"Enabled":false},"Repositories":{"Items":[{"Name":"sysmin"}]}}""", 1, "admin", default);
        var stale = await store.SaveAsync("""{}""", 1, "other", default);
        var saved = (await store.GetAsync(default))!;

        Assert.IsNull(empty, "nothing saved yet");
        Assert.AreEqual((1L, (long?)null, 2L, (long?)null), (first, again, second, stale), "0 only creates; a stale version never overwrites");
        Assert.AreEqual((2L, "admin"), (saved.Version, saved.UpdatedBy));
        Assert.AreEqual("sysmin", JsonNode.Parse(saved.Json)!["Repositories"]!["Items"]![0]!["Name"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task Concurrent_saves_of_one_version_let_exactly_one_win()
    {
        await using var db = await Database.CreateMigratedAsync("config_document_race");
        var store = new ConfigDatabase(db);
        await store.SaveAsync("{}", 0, "setup", default);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => store.SaveAsync($$"""{"Writer":{{i}}}""", 1, $"w{i}", default)));

        Assert.AreEqual(1, results.Count(r => r == 2));
        Assert.AreEqual(19, results.Count(r => r is null));
    }

    [TestMethod]
    public async Task Secrets_are_set_replaced_and_removed_by_case_insensitive_key()
    {
        await using var db = await Database.CreateMigratedAsync("config_secrets");
        var store = new ConfigDatabase(db);

        await store.SetSecretAsync("AzureDevOps:Pat", "cipher-1", "admin", default);
        await store.SetSecretAsync("Claude:OAuthToken", "cipher-2", "admin", default);
        await store.SetSecretAsync("azuredevops:PAT", "cipher-3", "cli", default);
        var listed = await store.SecretsAsync(default);
        var removed = await store.RemoveSecretAsync("AZUREDEVOPS:pat", default);
        var missing = await store.RemoveSecretAsync("AzureDevOps:Pat", default);

        Assert.HasCount(2, listed);
        Assert.AreEqual(("azuredevops:PAT", "cipher-3", "cli"), (listed[0].Key, listed[0].ProtectedValue, listed[0].UpdatedBy), "one row per key; the latest write's casing");
        Assert.AreEqual((true, false), (removed, missing));
        Assert.HasCount(1, await store.SecretsAsync(default));
    }

    [TestMethod]
    public async Task A_bad_secret_key_is_refused()
    {
        await using var db = await Database.CreateMigratedAsync("config_secret_key");
        var store = new ConfigDatabase(db);

        await Assert.ThrowsAsync<PostgresException>(() => store.SetSecretAsync("bad key!", "x", "admin", default));
    }

    [TestMethod]
    public async Task Data_protection_keys_are_kept_once_in_order()
    {
        await using var db = await Database.CreateMigratedAsync("config_dp_keys");
        var store = new ConfigDatabase(db);

        store.AddDataProtectionKey("key-a", "<key id='a'/>");
        store.AddDataProtectionKey("key-b", "<key id='b'/>");
        store.AddDataProtectionKey("key-a", "<key id='changed'/>");

        CollectionAssert.AreEqual(new[] { ("key-a", "<key id='a'/>"), ("key-b", "<key id='b'/>") }, store.DataProtectionKeys().ToArray());
    }

    [TestMethod]
    public async Task Each_change_notifies_running_daemons_on_commit()
    {
        await using var db = await Database.CreateMigratedAsync("config_notify");
        var store = new ConfigDatabase(db);
        await using var listener = await db.OpenConnectionAsync();
        var payloads = new List<string>();
        listener.Notification += (_, e) => payloads.Add(e.Payload);
        await using (var listen = new NpgsqlCommand($"LISTEN {ConfigDatabase.Channel}", listener))
        {
            await listen.ExecuteNonQueryAsync();
        }

        await store.SaveAsync("{}", 0, "setup", default);
        await store.SaveAsync("{}", 0, "late", default);   // lost: no change, no notification
        await store.SetSecretAsync("AzureDevOps:Pat", "c", "admin", default);
        await store.RemoveSecretAsync("Nope", default);     // nothing removed, no notification
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (payloads.Count < 2)
        {
            await listener.WaitAsync(timeout.Token);
        }

        await listener.WaitAsync(TimeSpan.FromMilliseconds(300));
        CollectionAssert.AreEqual(new[] { "settings", "secrets" }, payloads);
    }
}
