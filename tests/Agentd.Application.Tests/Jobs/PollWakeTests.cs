using System.Diagnostics;
using Agentd.Application.Jobs;

namespace Agentd.Application.Tests.Jobs;

[TestClass]
public sealed class PollWakeTests
{
    [TestMethod]
    public async Task A_signal_ends_the_wait_early_and_only_for_its_target()
    {
        var wake = new PollWake(TimeSpan.Zero);
        wake.Signal(PollTarget.PullRequests);

        var watch = Stopwatch.StartNew();
        await wake.WaitAsync(PollTarget.PullRequests, TimeSpan.FromSeconds(30), CancellationToken.None);
        Assert.IsLessThan(TimeSpan.FromSeconds(5), watch.Elapsed);

        watch.Restart();
        await wake.WaitAsync(PollTarget.WorkItems, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(150), watch.Elapsed, "the other target still waits its delay");
    }

    [TestMethod]
    public async Task Many_signals_add_one_early_pass()
    {
        var wake = new PollWake(TimeSpan.Zero);
        for (var i = 0; i < 5; i++)
        {
            wake.Signal(PollTarget.WorkItems);
        }

        await wake.WaitAsync(PollTarget.WorkItems, TimeSpan.FromSeconds(30), CancellationToken.None);
        var watch = Stopwatch.StartNew();
        await wake.WaitAsync(PollTarget.WorkItems, TimeSpan.FromMilliseconds(200), CancellationToken.None);
        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(150), watch.Elapsed);
    }

    [TestMethod]
    public async Task Passes_stay_the_minimum_gap_apart()
    {
        var wake = new PollWake(TimeSpan.FromMilliseconds(300));
        wake.Signal(PollTarget.PullRequests);

        var watch = Stopwatch.StartNew();
        await wake.WaitAsync(PollTarget.PullRequests, TimeSpan.FromSeconds(30), CancellationToken.None);

        Assert.IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(250), watch.Elapsed);
        Assert.IsLessThan(TimeSpan.FromSeconds(5), watch.Elapsed);
    }

    [TestMethod]
    public async Task Cancelling_ends_the_wait()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAsync<OperationCanceledException>(() => new PollWake(TimeSpan.Zero).WaitAsync(PollTarget.WorkItems, TimeSpan.FromSeconds(30), cts.Token), "TaskCanceledException derives from it");
    }
}
