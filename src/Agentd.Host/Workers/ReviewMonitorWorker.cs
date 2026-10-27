using Agentd.Application.Abstractions;
using Agentd.Application.Jobs;
using Microsoft.Extensions.Options;

namespace Agentd.Host.Workers;

/// <summary>
/// Every <see cref="JobOptions.ReviewPollInterval"/> while the scheduler is enabled: <see cref="ReviewPullRequests"/> for agentd's own PRs
/// (with <see cref="JobOptions.ReviewLoop"/>), the re-checks of posted <c>!review</c>s, and review sessions a restart interrupted.
/// An Azure DevOps service hook about a pull request starts the next pass early (<see cref="PollWake"/>).
/// </summary>
internal sealed partial class ReviewMonitorWorker(
    IServiceScopeFactory scopes,
    IOptions<JobOptions> jobOptions,
    IOptions<SchedulerOptions> schedulerOptions,
    PollWake wake,
    ILogger<ReviewMonitorWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!schedulerOptions.Value.Enabled)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await wake.WaitAsync(PollTarget.PullRequests, jobOptions.Value.ReviewPollInterval, stoppingToken).ConfigureAwait(false);
                try
                {
                    var scope = scopes.CreateAsyncScope();
                    await using (scope.ConfigureAwait(false))
                    {
                        if (jobOptions.Value.ReviewLoop)
                        {
                            await scope.ServiceProvider.GetRequiredService<ICommandHandler<ReviewPullRequests, int>>()
                                .Handle(new ReviewPullRequests(), stoppingToken).ConfigureAwait(false);
                        }

                        var chatReviews = scope.ServiceProvider.GetRequiredService<Application.Reviews.ReviewService>();
                        await chatReviews.MonitorAsync(stoppingToken).ConfigureAwait(false);
                        await chatReviews.ResumeAsync(stoppingToken).ConfigureAwait(false);   // chat reviews a restart interrupted
                        await scope.ServiceProvider.GetRequiredService<Application.Reviews.ReviewSessionReviewer>().ResumeAsync(stoppingToken).ConfigureAwait(false);
                        await scope.ServiceProvider.GetRequiredService<Application.Reviews.ReviewSessionRechecker>().MonitorAsync(stoppingToken).ConfigureAwait(false);   // page Sends
                        if (scope.ServiceProvider.GetService<Application.Reviews.ReviewOnRequest>() is { } onRequest)
                        {
                            await onRequest.MonitorAsync(stoppingToken).ConfigureAwait(false);   // PRs the reviewer accounts were added to
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogFailed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Checking pull requests in review failed; retrying next interval")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
