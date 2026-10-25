using System.Collections.Concurrent;
using Agentd.Application.Abstractions;
using Agentd.Application.Ports;
using Agentd.Application.Repositories;
using Agentd.Domain.Common;
using Agentd.Domain.Jobs;
using Agentd.Domain.Jobs.ValueObjects;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Jobs;

/// <summary>
/// Claim a work item and queue a job for it. <paramref name="Force"/> is used by <c>agentd run</c>;
/// <paramref name="Repository"/> (<c>--repo</c>) picks a registered repository instead of matching.
/// <paramref name="Organization"/> is the work item's (a number is unique only within one): null is the chosen repository's,
/// else the configured organization. It matches only repositories in that organization.
/// </summary>
public sealed record ClaimWorkItem(WorkItemId WorkItemId, bool Force = false, RepositoryName? Repository = null, string? Organization = null);

/// <summary>Remembers work items already told "no repository matches", so polling doesn't repeat the comment.</summary>
public sealed class NoMatchNotices
{
    private readonly ConcurrentDictionary<(string, int), byte> _notified = new();

    public bool TryMark(string? organization, WorkItemId id) => _notified.TryAdd((organization?.ToUpperInvariant() ?? string.Empty, id.Value), 0);
}

public sealed class ClaimWorkItemHandler(
    IWorkItemSource workItems,
    IRepositoryRegistry repositories,
    IJobRepository jobs,
    IClock clock,
    NoMatchNotices notices,
    IOptions<JobOptions> options,
    AzureDevOps.AdoOnBehalf? onBehalf = null,
    AzureDevOps.AdoActor? actor = null) : ICommandHandler<ClaimWorkItem, JobId>
{
    public async Task<Result<JobId>> Handle(ClaimWorkItem command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        Domain.Repositories.Repository? chosen = null;
        if (command.Repository is { } name && (chosen = await repositories.GetAsync(name, cancellationToken).ConfigureAwait(false)) is null)
        {
            return DomainError.NotFound($"Repository '{name}'");
        }

        var org = string.IsNullOrWhiteSpace(command.Organization) ? chosen?.AzureDevOps.Organization ?? (workItems.Scopes is [var first, ..] ? first.Organization : null) : command.Organization.Trim();
        if (chosen is not null && !InOrganization(chosen, org))
        {
            return DomainError.Validation($"Repository '{chosen.Name}' is in the organization {chosen.AzureDevOps.Organization}, not {org}: a work item can only go to a repository in its own organization.");
        }

        var item = await workItems.GetAsync(org, command.WorkItemId.Value, cancellationToken).ConfigureAwait(false);
        if (item is null)
        {
            return DomainError.NotFound($"Work item {command.WorkItemId}{(org is null ? string.Empty : $" in {org}")}");
        }

        var match = chosen is not null
            ? new RepositoryMatch.Matched(chosen)
            : RepositoryMatcher.Match([.. (await repositories.ListAsync(cancellationToken).ConfigureAwait(false)).Where(r => InOrganization(r, org))], item);

        switch (match)
        {
            case RepositoryMatch.Matched { Repository: var repository }:
                // The work item is in its repository's organization: a number is unique only there.
                if (await jobs.FindActiveByWorkItemAsync(repository.AzureDevOps.Organization, command.WorkItemId, cancellationToken).ConfigureAwait(false) is { } active)
                {
                    return DomainError.Conflict($"Work item {command.WorkItemId} already has active job {active.Id}.");
                }

                // The claim tag and the comment go under the work item's Assigned To when they've connected.
                var assignee = onBehalf is null ? null : await onBehalf.ResolveAsync(item.AssignedToId, item.AssignedTo, null, cancellationToken).ConfigureAwait(false);
                using (actor?.Begin(assignee))
                {
                    if (!await workItems.TryClaimAsync(org, item.Id, item.Rev, options.Value.ClaimTag, cancellationToken).ConfigureAwait(false))
                    {
                        return DomainError.Conflict($"Work item {item.Id} changed while claiming it; will retry on the next poll.");
                    }

                    var job = Job.Create(command.WorkItemId, repository.Name, item.Title, clock, repository.AzureDevOps.Organization);
                    var added = await jobs.AddAsync(job, cancellationToken).ConfigureAwait(false);
                    if (!added.IsSuccess)
                    {
                        return added.Error;
                    }

                    await workItems.AddCommentAsync(org, item.Id, $"agentd picked this up (job #{job.Id}, repository `{repository.Name}`).", cancellationToken).ConfigureAwait(false);
                    return job.Id;
                }

            case RepositoryMatch.Ambiguous { Candidates: var candidates }:
                await NotifyOnceAsync(org, command.WorkItemId, $"agentd: several repositories match this item ({string.Join(", ", candidates)}). Add a `repo:<name>` tag to choose one.", cancellationToken).ConfigureAwait(false);
                return DomainError.Validation($"Work item {item.Id} matches several repositories: {string.Join(", ", candidates)}.");

            default:
                var known = (await repositories.ListAsync(cancellationToken).ConfigureAwait(false)).Where(r => InOrganization(r, org)).Select(r => r.Name.Value).ToList();
                var message = NoMatchMessage(item.Tags, known);
                await NotifyOnceAsync(org, command.WorkItemId, message, cancellationToken).ConfigureAwait(false);
                return new DomainError("not_found", message.Replace("agentd: ", string.Empty, StringComparison.Ordinal));
        }
    }

    /// <summary>Names the unknown repository when the item has a <c>repo:</c> tag, and says how to add it.</summary>
    internal static string NoMatchMessage(IReadOnlyList<string> tags, IReadOnlyList<string> known)
    {
        var registered = known.Count == 0 ? "none yet" : string.Join(", ", known.Select(k => $"`{k}`"));
        var tag = tags.Select(t => t.Trim()).FirstOrDefault(t => t.StartsWith("repo:", StringComparison.OrdinalIgnoreCase) && t.Length > 5);
        return tag is null
            ? $"agentd: no registered repository matches this item (registered: {registered}). Add a `repo:<name>` tag."
            : $"agentd: this item is tagged `{tag}`, but agentd doesn't know that repository (registered: {registered}). An admin can add it with `!repo add <clone url> --name {tag[5..]}` in chat, or `agentd repo add` on the server.";
    }

    private async Task NotifyOnceAsync(string? organization, WorkItemId id, string text, CancellationToken ct)
    {
        if (notices.TryMark(organization, id))
        {
            await workItems.AddCommentAsync(organization, id.Value, text, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The repository is in <paramref name="organization"/> (any, when it isn't known).</summary>
    private static bool InOrganization(Domain.Repositories.Repository repository, string? organization) =>
        organization is null || string.Equals(repository.AzureDevOps.Organization, organization, StringComparison.OrdinalIgnoreCase);
}
