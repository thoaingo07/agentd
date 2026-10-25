using System.CommandLine;
using Agentd.Application.Abstractions;
using Agentd.Application.Jobs;
using Agentd.Domain.Jobs.ValueObjects;

namespace Agentd.Host.Cli.Commands;

internal static class RunCommand
{
    public static Command Create(CliContext context)
    {
        var workItem = new Argument<string>("workItemId") { Description = "The Azure DevOps work item ID (or <organization>#<id>, or its link)." };
        var repo = new Option<string?>("--repo") { Description = "Use this registered repository instead of matching by tag or area path." };
        var org = new Option<string?>("--org") { Description = "The work item's organization, when it isn't the configured one (or the --repo's)." };
        var command = new Command("run", "Queue a job for a work item now, even without the ai-workflow tag.") { workItem, repo, org };
        command.SetAction(async (parse, ct) =>
        {
            if (!WorkItemAddress.TryParse(parse.GetValue(workItem), out var organization, out var id))
            {
                await context.Error.WriteLineAsync("The work item ID must be a positive number (or <organization>#<id>). Run 'agentd --help' for usage.").ConfigureAwait(false);
                return ExitCodes.Usage;
            }

            organization = string.IsNullOrWhiteSpace(parse.GetValue(org)) ? organization : parse.GetValue(org)!.Trim();

            RepositoryName? repository = null;
            if (parse.GetValue(repo) is { } name)
            {
                if (RepositoryName.Create(name) is not { IsSuccess: true } parsed)
                {
                    await context.Error.WriteLineAsync("--repo must not be empty.").ConfigureAwait(false);
                    return ExitCodes.Usage;
                }

                repository = parsed.Value;
            }

            using (var daemon = Control.DaemonClient.TryCreate(context.Home))
            {
                if (daemon is not null && await daemon.RunAsync(id.Value, repository?.Value, ct, organization).ConfigureAwait(false) is { } answer)
                {
                    if (answer.Error is { } refused)
                    {
                        await context.Error.WriteLineAsync(refused.Message).ConfigureAwait(false);
                        return refused.Code == "validation" ? ExitCodes.NotFound : ExitCodes.From(new Domain.Common.DomainError(refused.Code, refused.Message));
                    }

                    await context.Out.WriteLineAsync($"Queued job #{answer.Run!.JobId} for work item {WorkItemAddress.Format(organization, id.Value)}; the daemon is starting it.").ConfigureAwait(false);
                    return ExitCodes.Ok;
                }
            }

            var scope = context.CreateScope();
            await using (scope.ConfigureAwait(false))
            {
                var result = await scope.ServiceProvider.GetRequiredService<ICommandHandler<ClaimWorkItem, JobId>>()
                    .Handle(new ClaimWorkItem(id, Force: true, repository, organization), ct).ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    await context.Error.WriteLineAsync(result.Error.Message).ConfigureAwait(false);
                    // An ambiguous repository match is a "no repo match" for the operator: pass --repo.
                    return result.Error.Code == "validation" ? ExitCodes.NotFound : ExitCodes.From(result.Error);
                }

                await context.Out.WriteLineAsync($"Queued job #{result.Value} for work item {WorkItemAddress.Format(organization, id.Value)} (daemon not running; it starts the job when it runs).").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
        });
        return command;
    }
}
