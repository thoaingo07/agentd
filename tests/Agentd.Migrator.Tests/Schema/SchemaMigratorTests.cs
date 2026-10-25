using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Agentd.Migrator.Tests.Schema;

[TestClass]
[TestCategory("Integration")]
public sealed class SchemaMigratorTests
{
    private const long InitialSchema = 2026_09_29_0001;

    [TestMethod]
    public async Task First_run_applies_sql_migrations_and_routines()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_first_run");

        var result = await Migrate(cs);

        CollectionAssert.Contains(result.AppliedVersions.ToList(), InitialSchema);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_09_30_0001L);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_09_30_0003L);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_10_01_0001L);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_10_03_0001L);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_10_04_0001L);
        CollectionAssert.Contains(result.AppliedVersions.ToList(), 2026_10_05_0001L);
        await using var db = NpgsqlDataSource.Create(cs);
        Assert.AreEqual(1L, await ScalarAsync<long>(db, "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'agentd' AND p.proname = 'job_save'"), "no stale job_save overload");
        Assert.IsTrue(await ScalarAsync<bool>(db, "SELECT to_regclass('agentd.jobs') IS NOT NULL"));
        Assert.IsTrue(await ScalarAsync<bool>(db, "SELECT to_regclass('agentd.events') IS NOT NULL"));
        Assert.IsTrue(await ScalarAsync<bool>(db, "SELECT to_regclass('agentd.outbound_messages') IS NOT NULL"));
        Assert.IsTrue(await ScalarAsync<bool>(db, "SELECT to_regclass('agentd.schema_version') IS NOT NULL"), "version table lives in the agentd schema");
        Assert.IsTrue(await FunctionExistsAsync(db, "job_insert"));
        Assert.IsTrue(await FunctionExistsAsync(db, "event_append"));
    }

    [TestMethod]
    public async Task Pending_lists_every_known_migration_until_they_are_applied()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_pending");
        var migrator = new SchemaMigrator(cs, NullLoggerFactory.Instance);

        var before = await migrator.PendingAsync(default);
        await migrator.MigrateAsync(default);
        var after = await migrator.PendingAsync(default);

        CollectionAssert.AreEqual(SchemaMigrator.KnownVersions().ToArray(), before.ToArray(), "a new database lacks them all");
        Assert.AreEqual(InitialSchema, SchemaMigrator.KnownVersions()[0]);
        Assert.IsEmpty(after);
    }

    [TestMethod]
    public async Task Second_run_applies_no_migrations()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_second_run");
        await Migrate(cs);

        var second = await Migrate(cs);

        Assert.IsEmpty(second.AppliedVersions);
    }

    [TestMethod]
    public async Task Routines_are_reapplied_on_every_run()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_routines");
        await Migrate(cs);
        await using var db = NpgsqlDataSource.Create(cs);
        await using (var drop = db.CreateCommand("DROP FUNCTION agentd.job_dequeue(text, timestamptz)"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        await Migrate(cs);

        Assert.IsTrue(await FunctionExistsAsync(db, "job_insert"));
    }

    [TestMethod]
    public async Task Concurrent_migrators_apply_each_migration_once()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_concurrent");

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Migrate(cs)));

        Assert.AreEqual(1, results.Count(r => r.AppliedVersions.Contains(InitialSchema)), "exactly one migrator applies the initial schema");
        await using var db = NpgsqlDataSource.Create(cs);
        Assert.AreEqual(1L, await ScalarAsync<long>(db, $"SELECT count(*) FROM agentd.schema_version WHERE version = {InitialSchema}"));
    }

    [TestMethod]
    public void Every_migration_class_has_an_up_script()
    {
        var migrations = typeof(SchemaMigrator).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(Migrations.SqlMigration)))
            .ToList();

        Assert.IsNotEmpty(migrations);
        foreach (var type in migrations)
        {
            var version = ((FluentMigrator.MigrationAttribute)Attribute.GetCustomAttribute(type, typeof(FluentMigrator.MigrationAttribute))!).Version;
            Assert.IsTrue(
                SqlResources.List("Migrations").Any(p => p.StartsWith($"Migrations/{version}_", StringComparison.Ordinal) && p.EndsWith(".up.sql", StringComparison.Ordinal)),
                $"{type.Name} ({version}) has no Migrations/{version}_*.up.sql");
        }
    }

    [TestMethod]
    public async Task Turning_the_PR_Monitor_off_drops_its_routines_and_keeps_its_watches()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_pr_monitor_off");
        await Migrate(cs);
        await using var db = NpgsqlDataSource.Create(cs);
        // As a database from before 2026_11_07_0001 has them: the routines, and a watch.
        await ExecuteAsync(db, "CREATE FUNCTION agentd.pr_watch_get(p_id bigint) RETURNS bigint LANGUAGE sql AS 'SELECT p_id'");
        await ExecuteAsync(db, "CREATE FUNCTION agentd.pr_watch_stop(p_id bigint, p_by text) RETURNS void LANGUAGE sql AS 'SELECT'");
        await ExecuteAsync(db, "INSERT INTO agentd.pr_watches (repo, pull_request_id, title, watched_by, provider, thread_id) VALUES ('sysmin', 3944, 't', 'tngo', 'web', 'w1')");
        await ExecuteAsync(db, "DELETE FROM agentd.schema_version WHERE version = 202611070001");

        var result = await Migrate(cs);

        CollectionAssert.AreEqual(new[] { 2026_11_07_0001L }, result.AppliedVersions.ToArray());
        Assert.AreEqual(0L, await ScalarAsync<long>(db, "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'agentd' AND p.proname LIKE 'pr\\_watch\\_%'"));
        Assert.AreEqual(1L, await ScalarAsync<long>(db, "SELECT count(*) FROM agentd.pr_watches"), "the watches stay for later");
        Assert.IsTrue(await ScalarAsync<bool>(db, "SELECT to_regclass('agentd.pr_watch_messages') IS NOT NULL"));
    }

    [TestMethod]
    public async Task Existing_jobs_take_their_repositorys_organization_as_their_work_items()
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("fm_work_item_org");
        await Migrate(cs);
        await using var db = NpgsqlDataSource.Create(cs);
        await ExecuteAsync(db, SqlResources.Read("Migrations/202611120001_work_item_org.down.sql"));   // back to before organizations
        await ExecuteAsync(db, """
            INSERT INTO agentd.repositories (name, remote_url, organization, project, repo, base_branch) VALUES ('shop', 'https://dev.azure.com/Contoso/Shop/_git/web', 'Contoso', 'Shop', 'web', 'main');
            INSERT INTO agentd.jobs (work_item_id, repo, title, state) VALUES (7, 'shop', 'a', 'Queued'), (7, 'gone', 'b', 'Done');
            """);

        await ExecuteAsync(db, SqlResources.Read("Migrations/202611120001_work_item_org.up.sql"));

        Assert.AreEqual("contoso", await ScalarAsync<string>(db, "SELECT work_item_org FROM agentd.jobs WHERE repo = 'shop'"), "lowercase, from the repository");
        Assert.AreEqual(string.Empty, await ScalarAsync<string>(db, "SELECT work_item_org FROM agentd.jobs WHERE repo = 'gone'"), "a removed repository's job: unknown");
    }

    private static async Task ExecuteAsync(NpgsqlDataSource db, string sql)
    {
        await using var cmd = db.CreateCommand(sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static Task<MigrationResult> Migrate(string connectionString) =>
        new SchemaMigrator(connectionString, NullLoggerFactory.Instance).MigrateAsync(CancellationToken.None);

    private static async Task<bool> FunctionExistsAsync(NpgsqlDataSource db, string name) =>
        await ScalarAsync<bool>(db, $"SELECT EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'agentd' AND p.proname = '{name}')");

    private static async Task<T> ScalarAsync<T>(NpgsqlDataSource db, string sql)
    {
        await using var cmd = db.CreateCommand(sql);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
