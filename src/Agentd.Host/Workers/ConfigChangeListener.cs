using Agentd.Host.Configuration;
using Agentd.Infrastructure.Persistence.Repositories;
using Npgsql;

namespace Agentd.Host.Workers;

/// <summary>
/// With the configuration in the database: <c>LISTEN agentd_config</c> on a dedicated connection and reload the
/// configuration on each change, whoever made it (another agentd process, <c>agentd secrets set</c>). After every
/// (re)connect it reloads once too, since changes made while the connection was down sent no notification it heard.
/// </summary>
internal sealed partial class ConfigChangeListener(DatabaseConfig config, ILogger<ConfigChangeListener> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await config.DataSource.OpenConnectionAsync(stoppingToken).ConfigureAwait(false);
                var changed = false;
                connection.Notification += (_, _) => changed = true;
                await using (var listen = new NpgsqlCommand($"LISTEN {ConfigDatabase.Channel}", connection))
                {
                    await listen.ExecuteNonQueryAsync(stoppingToken).ConfigureAwait(false);
                }

                config.Reload();
                delay = TimeSpan.FromSeconds(1);
                while (!stoppingToken.IsCancellationRequested)
                {
                    await connection.WaitAsync(stoppingToken).ConfigureAwait(false);
                    if (changed)
                    {
                        changed = false;
                        config.Reload();
                        LogReloaded(logger, config.Version);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is NpgsqlException or IOException or InvalidOperationException)
            {
                LogReconnecting(logger, ex, delay);
                await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Configuration reloaded from the database (settings version {Version})")]
    private static partial void LogReloaded(ILogger logger, long version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Configuration listener connection lost; reconnecting in {Delay}")]
    private static partial void LogReconnecting(ILogger logger, Exception exception, TimeSpan delay);
}
