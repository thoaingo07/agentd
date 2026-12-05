using Agentd.Application.Setup;
using Npgsql;
using NpgsqlTypes;

namespace Agentd.Infrastructure.Persistence.Repositories;

/// <summary>agentd's configuration via the <c>agentd.config_*</c> and <c>agentd.data_protection_key_*</c> routines.</summary>
public sealed class ConfigDatabase(NpgsqlDataSource dataSource) : IConfigDatabase
{
    /// <summary>The channel every change notifies (payload <c>settings</c> or <c>secrets</c>), on commit.</summary>
    public const string Channel = "agentd_config";

    public async Task<StoredConfig?> GetAsync(CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT document::text, version, updated_at, updated_by FROM agentd.config_get()");
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? new StoredConfig(r.GetString(0), r.GetInt64(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3))
            : null;
    }

    public async Task<long?> SaveAsync(string json, long expectedVersion, string by, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expectedVersion);
        await using var cmd = dataSource.CreateCommand("SELECT agentd.config_save($1, $2, $3)");
        cmd.Parameters.AddRange(new[] { Json(json), new NpgsqlParameter { Value = expectedVersion, NpgsqlDbType = NpgsqlDbType.Bigint }, T(by) });
        return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is long version ? version : null;
    }

    public async Task<IReadOnlyList<StoredSecret>> SecretsAsync(CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT key, protected_value, updated_at, updated_by FROM agentd.config_secret_list()");
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var secrets = new List<StoredSecret>();
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            secrets.Add(new StoredSecret(r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2), r.GetString(3)));
        }

        return secrets;
    }

    public async Task SetSecretAsync(string key, string protectedValue, string by, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT agentd.config_secret_set($1, $2, $3)");
        cmd.Parameters.AddRange(new[] { T(key), T(protectedValue), T(by) });
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveSecretAsync(string key, CancellationToken cancellationToken)
    {
        await using var cmd = dataSource.CreateCommand("SELECT agentd.config_secret_remove($1)");
        cmd.Parameters.Add(T(key));
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    }

    // Synchronous: Data Protection's IXmlRepository is.
    public IReadOnlyList<(string FriendlyName, string Xml)> DataProtectionKeys()
    {
        using var cmd = dataSource.CreateCommand("SELECT friendly_name, xml FROM agentd.data_protection_key_list()");
        using var r = cmd.ExecuteReader();
        var keys = new List<(string, string)>();
        while (r.Read())
        {
            keys.Add((r.GetString(0), r.GetString(1)));
        }

        return keys;
    }

    public void AddDataProtectionKey(string friendlyName, string xml)
    {
        using var cmd = dataSource.CreateCommand("SELECT agentd.data_protection_key_add($1, $2)");
        cmd.Parameters.AddRange(new[] { T(friendlyName), T(xml) });
        cmd.ExecuteNonQuery();
    }

    private static NpgsqlParameter T(string value) => PgParameter.Of(value, NpgsqlDbType.Text);

    private static NpgsqlParameter Json(string value) => PgParameter.Of(PgParameter.Json(value), NpgsqlDbType.Jsonb);
}
