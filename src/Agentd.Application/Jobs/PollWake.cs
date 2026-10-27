using System.Threading.Channels;

namespace Agentd.Application.Jobs;

/// <summary>What an Azure DevOps service hook can wake before its next poll.</summary>
public enum PollTarget
{
    /// <summary>The work item poll (<c>WorkItemPollingWorker</c>).</summary>
    WorkItems,

    /// <summary>The review monitor's pass over pull requests (<c>ReviewMonitorWorker</c>).</summary>
    PullRequests,
}

/// <summary>
/// Wakes a polling worker early (docs/architect/pr-reviewer-and-monitor.md §2.1). A wake only says "look now": the worker
/// still reads everything through the API, so what a hook's payload says is never trusted. Wakes during a pass add at most
/// one more pass, and passes are at least <see cref="MinimumGap"/> apart, so a burst of hooks can't flood Azure DevOps.
/// </summary>
public sealed class PollWake(TimeSpan? minimumGap = null, TimeProvider? time = null)
{
    /// <summary>The shortest time between two passes of one worker, however many hooks arrive.</summary>
    public static readonly TimeSpan DefaultMinimumGap = TimeSpan.FromSeconds(10);

    private readonly Channel<bool>[] _wakes = [Create(), Create()];

    public TimeSpan MinimumGap { get; } = minimumGap ?? DefaultMinimumGap;

    /// <summary>When the last wake came (a service hook), shown in Settings; null since the start.</summary>
    public DateTimeOffset? LastSignalAt { get; private set; }

    public void Signal(PollTarget target)
    {
        LastSignalAt = (time ?? TimeProvider.System).GetUtcNow();
        _wakes[(int)target].Writer.TryWrite(true);
    }

    /// <summary>Waits <paramref name="delay"/>, or less when <paramref name="target"/> is woken (never less than <see cref="MinimumGap"/>).</summary>
    public async Task WaitAsync(PollTarget target, TimeSpan delay, CancellationToken cancellationToken)
    {
        var gap = delay < MinimumGap ? delay : MinimumGap;
        if (gap > TimeSpan.Zero)
        {
            await Task.Delay(gap, cancellationToken).ConfigureAwait(false);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(delay - gap);
        try
        {
            await _wakes[(int)target].Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The delay passed.
        }
    }

    private static Channel<bool> Create() =>
        Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
}
