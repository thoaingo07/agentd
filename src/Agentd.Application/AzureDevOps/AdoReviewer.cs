namespace Agentd.Application.AzureDevOps;

/// <summary>
/// "As the reviewer account" for the Azure DevOps calls in the current flow (docs/architect/review-sessions.md §11): inside
/// <see cref="Begin"/>, they sign in as the organization's reviewer account (<c>Agentd:AzureDevOps:Organizations:&lt;org&gt;:Reviewer</c>),
/// never as agentd's own identity: a call to an organization without one fails, so nothing is posted under the wrong name.
/// Like <see cref="AdoActor"/>, call <see cref="Begin"/> from the method that makes the calls.
/// </summary>
public sealed class AdoReviewer
{
    private readonly AsyncLocal<bool> _active = new();

    /// <summary>Whether the calls run as the reviewer account.</summary>
    public bool Active => _active.Value;

    public IDisposable Begin()
    {
        var previous = _active.Value;
        _active.Value = true;
        return new Scope(_active, previous);
    }

    private sealed class Scope(AsyncLocal<bool> active, bool previous) : IDisposable
    {
        public void Dispose() => active.Value = previous;
    }
}

/// <summary>Who the reviewer account is in an organization (its Azure DevOps identity, the PRs it's asked to review).</summary>
public sealed record ReviewerIdentity(string Organization, Guid Id, string DisplayName);

/// <summary>The reviewer accounts agentd has, one per organization at most.</summary>
public interface IReviewerAccounts
{
    /// <summary>The organizations with a reviewer account configured.</summary>
    IReadOnlyList<string> Organizations { get; }

    /// <summary>Signs in as the organization's reviewer account and asks who it is (remembered once known); throws when it can't.</summary>
    Task<ReviewerIdentity> WhoAsync(string organization, CancellationToken cancellationToken);
}
