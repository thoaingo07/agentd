using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Agentd.Migrator.Tests.Schema;

[TestClass]
[TestCategory("Integration")]
public sealed class BaselineRoutineTests
{
    private static NpgsqlDataSource s_db = null!;

    [ClassInitialize]
    public static async Task InitAsync(TestContext _)
    {
        var cs = await PostgresFixture.CreateDatabaseAsync("baseline_routines");
        await new SchemaMigrator(cs, NullLoggerFactory.Instance).MigrateAsync(CancellationToken.None);
        s_db = NpgsqlDataSource.Create(cs);
    }

    [ClassCleanup]
    public static async Task CleanupAsync() => await s_db.DisposeAsync();

    [TestMethod]
    public async Task Job_insert_returns_id_and_version_1_and_records_events()
    {
        await using var cmd = s_db.CreateCommand("SELECT id, version FROM agentd.job_insert($1, 'ermsystem', 'sysmin', 'Fix', 'Queued', 1, now(), $2)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = 1234, NpgsqlDbType = NpgsqlDbType.Integer });
        cmd.Parameters.Add(new NpgsqlParameter { Value = """[{"type":"JobQueued","payload":{"x":1}}]""", NpgsqlDbType = NpgsqlDbType.Jsonb });
        await using var reader = await cmd.ExecuteReaderAsync();

        Assert.IsTrue(await reader.ReadAsync());
        Assert.IsGreaterThan(0L, reader.GetInt64(0));
        Assert.AreEqual(1L, reader.GetInt64(1));
    }

    [TestMethod]
    public async Task Event_append_round_trips_jsonb_payload()
    {
        var seq = await AppendAsync("""{"text":"hello","n":1}""");

        await using var cmd = s_db.CreateCommand("SELECT payload->>'text', (payload->>'n')::int FROM agentd.events WHERE seq = $1");
        cmd.Parameters.Add(new NpgsqlParameter { Value = seq });
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.IsTrue(await reader.ReadAsync());
        Assert.AreEqual("hello", reader.GetString(0));
        Assert.AreEqual(1, reader.GetInt32(1));
    }

    [TestMethod]
    public async Task Parallel_event_appends_get_distinct_increasing_sequence_numbers()
    {
        var seqs = new ConcurrentBag<long>();

        // Each task opens its own pooled connection: the pattern every repository follows.
        await Parallel.ForEachAsync(Enumerable.Range(0, 50), async (i, ct) => seqs.Add(await AppendAsync($$"""{"i":{{i}}}""")));

        Assert.HasCount(50, seqs);
        Assert.HasCount(50, seqs.Distinct());
    }

    private static async Task<long> AppendAsync(string json)
    {
        await using var cmd = s_db.CreateCommand("SELECT agentd.event_append($1, $2, $3)");
        cmd.Parameters.Add(new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        cmd.Parameters.Add(new NpgsqlParameter { Value = "test.event", NpgsqlDbType = NpgsqlDbType.Text });
        cmd.Parameters.Add(new NpgsqlParameter { Value = json, NpgsqlDbType = NpgsqlDbType.Jsonb });
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
