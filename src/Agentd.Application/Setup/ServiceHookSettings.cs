using System.Security.Cryptography;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Application.Setup;

/// <summary>
/// Settings → Service hooks: the public URL Azure DevOps posts to (<c>agentd.json</c>), whether the secret is set, and when the
/// last hook came. <see cref="SuggestedUrl"/> is the web UI's public origin + the hook path, only behind Cloudflare Access: with
/// Tailscale or no sign-in the web UI's address isn't on the internet, so Azure DevOps couldn't reach it.
/// </summary>
public sealed record ServiceHookStep(string? Url, string? SuggestedUrl, SecretStatus Secret, DateTimeOffset? LastHookAt);

/// <summary>One project's subscriptions after Connect: how many were made, or why none were.</summary>
public sealed record ServiceHookProject(string Organization, string Project, int Subscriptions, string? Error);

/// <summary>
/// Connects agentd's projects to its hook endpoint (docs/architect/pr-reviewer-and-monitor.md §2.1): each project with a
/// registered repository gets the pull request events, each project agentd picks up work items in gets the work item events.
/// The secret is made once and kept, so Connect can be pressed again to repair the subscriptions.
/// </summary>
public sealed partial class ServiceHookSettings(
    IConfigWriter config,
    ISecrets secrets,
    ISettingsAudit audit,
    IServiceHookSubscriptions hooks,
    IWorkItemSource workItems,
    IRepositoryRegistry repositories,
    PollWake wake,
    TimeProvider time,
    ILogger<ServiceHookSettings>? logger = null)
{
    public const string UrlKey = "AzureDevOps:WebhookUrl";
    public const string PublicOriginKey = "Web:PublicOrigin";
    public const string AuthModeKey = "Auth:Mode";

    private readonly ILogger _logger = logger ?? NullLogger<ServiceHookSettings>.Instance;

    public ServiceHookStep Get() => new(
        Blank(config.Read(UrlKey)),
        string.Equals(Blank(config.Read(AuthModeKey)), "CloudflareAccess", StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(Blank(config.Read(PublicOriginKey)), UriKind.Absolute, out var origin) && origin.Scheme == Uri.UriSchemeHttps ? Hook(origin).AbsoluteUri : null,
        secrets.Status(ServiceHookEvents.SecretKey),
        wake.LastSignalAt);

    /// <summary>
    /// Saves <paramref name="url"/> (an https origin, or the full hook URL), makes the secret if there's none, and replaces each
    /// project's subscriptions. A project that fails doesn't stop the others.
    /// </summary>
    public async Task<Result<IReadOnlyList<ServiceHookProject>>> ConnectAsync(string? url, string by, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(Blank(url), UriKind.Absolute, out var given) || given.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(given.Query) || !string.IsNullOrEmpty(given.UserInfo))
        {
            return DomainError.Validation("Enter agentd's public https address, e.g. https://agentd.example.com (Azure DevOps must reach it).");
        }

        var hook = Hook(given);
        var changes = new List<SettingsChange>();
        if (!string.Equals(Blank(config.Read(UrlKey)), hook.AbsoluteUri, StringComparison.Ordinal))
        {
            await config.SetAsync(new Dictionary<string, string?> { [UrlKey] = hook.AbsoluteUri }, cancellationToken).ConfigureAwait(false);
            changes.Add(new SettingsChange(UrlKey, "setting", "set", by, time.GetUtcNow()));
        }

        if (secrets.TryGet(ServiceHookEvents.SecretKey) is not { Length: > 0 } secret)
        {
            secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            secrets.Store(ServiceHookEvents.SecretKey, secret, by);
            changes.Add(new SettingsChange(ServiceHookEvents.SecretKey, "secret", "set", by, time.GetUtcNow()));
        }

        if (changes.Count > 0)
        {
            await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        }

        var results = new List<ServiceHookProject>();
        foreach (var (project, events) in await ProjectsAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                results.Add(new(project.Organization, project.Project, await hooks.ReplaceAsync(project, hook, secret, events, cancellationToken).ConfigureAwait(false), null));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(_logger, ex, project.Organization, project.Project);
                results.Add(new(project.Organization, project.Project, 0, ex.Message));
            }
        }

        return results;
    }

    /// <summary>Each project agentd knows, with its events: pull request events for registered repositories, work item events for picked-up projects.</summary>
    internal async Task<IReadOnlyList<(WorkItemScope Project, IReadOnlyList<string> Events)>> ProjectsAsync(CancellationToken cancellationToken)
    {
        var repos = await repositories.ListAsync(cancellationToken).ConfigureAwait(false);
        var pullRequests = repos.Select(r => new WorkItemScope(r.AzureDevOps.Organization, r.AzureDevOps.Project));
        return [.. pullRequests.Select(p => (Project: p, Kind: 0)).Concat(workItems.Scopes.Select(p => (Project: p, Kind: 1)))
            .GroupBy(p => (p.Project.Organization.ToUpperInvariant(), p.Project.Project.ToUpperInvariant()))
            .Select(g => (g.First().Project, (IReadOnlyList<string>)[.. g.Select(p => p.Kind).Distinct().Order().SelectMany(k => k == 0 ? ServiceHookEvents.PullRequests : ServiceHookEvents.WorkItems)]))
            .OrderBy(p => p.Project.Organization, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Project.Project, StringComparer.OrdinalIgnoreCase)];
    }

    private static Uri Hook(Uri given) =>
        new(given.GetLeftPart(UriPartial.Authority) + ServiceHookEvents.Path);

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Connecting the service hooks of {Organization}/{Project} failed")]
    private static partial void LogFailed(ILogger logger, Exception exception, string organization, string project);
}
