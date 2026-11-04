using Agentd.Application.Messaging;
using Microsoft.Extensions.Options;

namespace Agentd.Host.Workers;

/// <summary>
/// Says agentd is back in the main channel of each provider with <see cref="MessagingProviderSettings.AnnounceStart"/>. It waits
/// until agentd has stayed up for <see cref="Settle"/>, so a crash loop doesn't flood the channel. A failure is logged only.
/// </summary>
internal sealed partial class StartAnnouncer(IMessagingProviderRegistry providers, IOptions<MessagingOptions> options, ILogger<StartAnnouncer> logger) : BackgroundService
{
    public const string Text = "✅ **agentd is back online.**";

    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Settle, stoppingToken).ConfigureAwait(false);
            await AnnounceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopped before it settled: nothing to say.
        }
    }

    internal async Task AnnounceAsync(CancellationToken ct)
    {
        foreach (var provider in providers.Enabled)
        {
            if (!options.Value.Providers.TryGetValue(provider.Key.Value, out var settings) || !settings.AnnounceStart)
            {
                continue;
            }

            try
            {
                await provider.AnnounceAsync(new OutboundMessage(MessageKind.Info, Text), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex, provider.Key.Value);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't announce the start on {Provider}")]
    private static partial void LogFailed(ILogger logger, Exception exception, string provider);
}
