namespace Agentd.Application.Ports;

public sealed record WorkItemRef(int Id, int Rev);

public sealed record WorkItemComment(string Author, DateTimeOffset CreatedAt, string Text);

public sealed record WorkItemDetails(
    int Id,
    int Rev,
    string Title,
    string State,
    string AreaPath,
    IReadOnlyList<string> Tags,
    string? Description,
    string? AcceptanceCriteria,
    string? ReproSteps,
    IReadOnlyList<WorkItemComment> Comments,
    Uri? Url,
    Guid? AssignedToId = null,
    string? AssignedTo = null,
    string? Type = null,
    int? ParentId = null,
    string? Project = null);

/// <summary>Where tagged work items are polled: an Azure DevOps organization and one of its projects.</summary>
public sealed record WorkItemScope(string Organization, string Project);

/// <summary>
/// Azure DevOps work items (implemented in Infrastructure.AzureDevOps). A work item's number is unique only within its
/// organization, so every call names it; null is the configured organization (<c>Agentd:AzureDevOps:Organization</c>).
/// </summary>
public interface IWorkItemSource
{
    /// <summary>What's polled: the configured organization and project first, then each organization's own projects.</summary>
    IReadOnlyList<WorkItemScope> Scopes { get; }

    Task<IReadOnlyList<WorkItemRef>> QueryTaggedAsync(WorkItemScope scope, string tag, string excludeTag, IReadOnlyList<string> states, CancellationToken cancellationToken);

    Task<WorkItemDetails?> GetAsync(string? organization, int id, CancellationToken cancellationToken);

    /// <summary>Adds the claim tag guarded by the revision; false if someone else changed the item first.</summary>
    Task<bool> TryClaimAsync(string? organization, int id, int rev, string claimTag, CancellationToken cancellationToken);

    Task AddCommentAsync(string? organization, int id, string text, CancellationToken cancellationToken);

    /// <summary>Creates a work item (the only write besides tags and comments) in its organization and project: returns its id and web link.</summary>
    Task<CreatedWorkItem> CreateAsync(NewWorkItem item, CancellationToken cancellationToken);
}

/// <summary>A work item to create. <paramref name="Estimate"/> is story points for stories, hours for tasks.</summary>
/// <param name="Type">"User Story", "Task" or "Bug" (a Bug's description is its repro steps too).</param>
/// <param name="Title">The title.</param>
/// <param name="Description">Markdown-ish text (stored as simple HTML).</param>
/// <param name="AcceptanceCriteria">Markdown-ish text.</param>
/// <param name="Tags">Tags.</param>
/// <param name="Estimate">Story points (stories) or hours (tasks).</param>
/// <param name="ParentId">The parent work item (a task's story).</param>
/// <param name="AreaPath">The area path; null = the project default.</param>
/// <param name="Organization">Where to create it (a repository's organization); null = the configured one.</param>
/// <param name="Project">Its project (the repository's); null = the configured one.</param>
public sealed record NewWorkItem(string Type, string Title, string? Description, string? AcceptanceCriteria, IReadOnlyList<string> Tags, double? Estimate, int? ParentId, string? AreaPath,
    string? Organization = null, string? Project = null);

public sealed record CreatedWorkItem(int Id, Uri? Url);
