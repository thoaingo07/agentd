using Agentd.Application.Abstractions;
using Agentd.Application.Repositories;

namespace Agentd.Host.Workers;

/// <summary>
/// Registers repositories added to agentd.json while the daemon runs (Settings → Repositories, or an edit by hand), without
/// a restart: every <see cref="Interval"/> it checks the file's write time (or, with the settings in the database, their
/// version) and, when it changed, seeds its
/// <c>Repositories:Items</c> again (<see cref="SeedRepositories"/> skips the ones already registered unchanged). The start-up
/// seed is <see cref="StartupRecovery"/>'s; the file is read directly because the running configuration doesn't reload it.
/// </summary>
internal sealed partial class RepositoryConfigWatcher(
    ConfigHome home,
    IServiceScopeFactory scopes,
    ILogger<RepositoryConfigWatcher> logger,
    TimeProvider? time = null,
    Configuration.DatabaseConfig? database = null) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private long? _seen;
    private long? _failed;   // the write whose failure was already logged

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Prime();
        using var timer = new PeriodicTimer(Interval, time ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    /// <summary>Takes agentd.json as it is now as already seeded (start-up seeded it).</summary>
    internal void Prime() => _seen = WriteTime();

    /// <summary>Seeds again when agentd.json was written since the last check. True when it seeded.</summary>
    internal async Task<bool> CheckAsync(CancellationToken cancellationToken)
    {
        var written = WriteTime();
        if (written is null || written == _seen)
        {
            return false;
        }

        try
        {
            var items = Read();
            var scope = scopes.CreateAsyncScope();
            await using (scope.ConfigureAwait(false))
            {
                var seeded = await scope.ServiceProvider.GetRequiredService<ICommandHandler<SeedRepositories, SeedResult>>()
                    .Handle(new SeedRepositories(items), cancellationToken).ConfigureAwait(false);
                foreach (var name in seeded.Value?.Seeded ?? [])
                {
                    LogSeeded(logger, name);
                }

                foreach (var error in seeded.Value?.Errors ?? [])
                {
                    LogSeedFailed(logger, error);
                }
            }

            _seen = written;
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or FormatException or IOException)
        {
            LogUnreadable(logger, ex.Message);   // mid-edit or invalid JSON: try again at the next write
            _seen = written;
            return false;
        }
#pragma warning disable CA1031 // a failed pass (database down, …) is retried on the next tick
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            // Retried every tick (a database restarting, or setup not finished yet), but logged once per write.
            if (_failed != written)
            {
                _failed = written;
                LogFailed(logger, ex);
            }

            return false;
        }
    }

    /// <summary>agentd.json's write time, or the database's settings version (it changes with every save).</summary>
    private long? WriteTime() =>
        database is not null ? (database.Version == 0 ? null : database.Version)
        : File.Exists(home.ConfigFile) ? File.GetLastWriteTimeUtc(home.ConfigFile).Ticks : null;

    private List<RepositorySeed> Read()
    {
        var file = database?.Settings() ?? new ConfigurationBuilder().AddJsonFile(home.ConfigFile, optional: true, reloadOnChange: false).Build();
        var options = new RepositorySeedOptions();
        file.GetSection("Repositories").Bind(options);
        return [.. options.Items.Where(i => !string.IsNullOrWhiteSpace(i.Url))];
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Repository {Name} registered from agentd.json")]
    private static partial void LogSeeded(ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Repository in agentd.json not registered: {Error}")]
    private static partial void LogSeedFailed(ILogger logger, string error);

    [LoggerMessage(Level = LogLevel.Warning, Message = "agentd.json couldn't be read for its repositories: {Reason}")]
    private static partial void LogUnreadable(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Registering agentd.json's repositories failed; retrying")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
