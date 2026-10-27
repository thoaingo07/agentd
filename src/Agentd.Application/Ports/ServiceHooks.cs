namespace Agentd.Application.Ports;

/// <summary>The Azure DevOps service hook events agentd subscribes to, and the poll each one wakes (docs/architect/pr-reviewer-and-monitor.md §2.1).</summary>
public static class ServiceHookEvents
{
    /// <summary>Where Azure DevOps sends them: the daemon's public origin + this path.</summary>
    public const string Path = "/hooks/azure-devops";

    /// <summary>The secret store key of the Basic auth password the hooks carry.</summary>
    public const string SecretKey = "AzureDevOps:WebhookSecret";

    /// <summary>Events about pull requests: a project with a registered repository subscribes to these.</summary>
    public static readonly IReadOnlyList<string> PullRequests =
        ["git.pullrequest.created", "git.pullrequest.updated", "git.pullrequest.merged", "ms.vss-code.git-pullrequest-comment-event", "build.complete"];

    /// <summary>Events about work items: a project agentd picks up work items in subscribes to these.</summary>
    public static readonly IReadOnlyList<string> WorkItems = ["workitem.created", "workitem.updated", "workitem.commented"];
}

/// <summary>Azure DevOps service hook subscriptions (REST 7.1), made with agentd's own sign-in for the project's organization.</summary>
public interface IServiceHookSubscriptions
{
    /// <summary>
    /// Replaces the project's subscriptions that post to <paramref name="url"/> with one per event in <paramref name="eventTypes"/>,
    /// each sending <paramref name="secret"/> as its Basic auth password. Returns how many it made.
    /// </summary>
    Task<int> ReplaceAsync(WorkItemScope project, Uri url, string secret, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken);
}
