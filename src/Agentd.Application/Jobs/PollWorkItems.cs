using Agentd.Application.Abstractions;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs.ValueObjects;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Jobs;

/// <summary>Query tagged, unclaimed work items in every polled organization and project, and claim each one.</summary>
public sealed record PollWorkItems;

public sealed class PollWorkItemsHandler(
    IWorkItemSource workItems,
    ICommandHandler<ClaimWorkItem, JobId> claim,
    IOptions<JobOptions> options) : ICommandHandler<PollWorkItems, int>
{
    public async Task<Result<int>> Handle(PollWorkItems command, CancellationToken cancellationToken)
    {
        var o = options.Value;
        var claimed = 0;
        foreach (var scope in workItems.Scopes)
        {
            IReadOnlyList<WorkItemRef> candidates;
            try
            {
                candidates = await workItems.QueryTaggedAsync(scope, o.Tag, o.ClaimTag, o.States.ToList(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && workItems.Scopes.Count > 1)
            {
                continue;   // one organization refusing (its sign-in) must not stop the others; the next poll tries again
            }

            foreach (var candidate in candidates)
            {
                if (WorkItemId.Create(candidate.Id) is not { IsSuccess: true } id)
                {
                    continue;
                }

                var result = await claim.Handle(new ClaimWorkItem(id.Value, Organization: scope.Organization), cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    claimed++;
                }
            }
        }

        return claimed;
    }
}
