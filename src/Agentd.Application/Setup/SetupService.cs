using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Domain.Common;
using Agentd.Domain.Repositories;
using Microsoft.Extensions.Options;

namespace Agentd.Application.Setup;

/// <summary>The database step: the connection string is a secret, so only its status is shown.</summary>
public sealed record DatabaseStep(SecretStatus ConnectionString);

/// <summary>The Azure DevOps step. <see cref="Auth"/> is <c>Pat</c>, <c>AzCli</c>, <c>Entra</c> or <c>ServicePrincipal</c>.</summary>
public sealed record AzureDevOpsStep(string? Organization, string? Project, string Auth, SecretStatus Pat, string? TenantId = null, string? ClientId = null, SecretStatus? ClientSecret = null,
    IReadOnlyList<OrganizationView>? Organizations = null);

/// <summary>
/// An organization's own settings (<c>AzureDevOps:Organizations:&lt;name&gt;</c>): its sign-in (<c>Default</c>: the one above)
/// and the projects whose tagged work items agentd picks up; its secrets as statuses only.
/// </summary>
public sealed record OrganizationView(string Name, string Auth, string? TenantId, string? ClientId, SecretStatus Pat, SecretStatus ClientSecret, IReadOnlyList<string>? Projects = null,
    ReviewerView? Reviewer = null);

/// <summary>An organization's reviewer account (a service principal): agentd reviews the PRs it's added to, as it.</summary>
public sealed record ReviewerView(string? TenantId, string? ClientId, SecretStatus ClientSecret);

/// <summary>
/// An organization's settings to save or test; an empty <c>Pat</c> or <c>ClientSecret</c> keeps the saved one. A null
/// <paramref name="Reviewer"/> means it has no reviewer account.
/// </summary>
public sealed record OrganizationInput(string Name, string Auth, string? TenantId, string? ClientId, string? Pat, string? ClientSecret, IReadOnlyList<string>? Projects = null,
    ReviewerInput? Reviewer = null);

/// <summary>A reviewer account's service principal; an empty <c>ClientSecret</c> keeps the saved one.</summary>
public sealed record ReviewerInput(string? TenantId, string? ClientId, string? ClientSecret);

/// <param name="Organization">A name or URL (<c>https://dev.azure.com/myorg</c>, <c>https://myorg.visualstudio.com</c>).</param>
/// <param name="Project">The project name.</param>
/// <param name="Auth"><c>Pat</c>, <c>AzCli</c>, <c>Entra</c> or <c>ServicePrincipal</c>.</param>
/// <param name="Pat">A new token; null keeps the stored one.</param>
/// <param name="TenantId">The service principal's tenant (<c>ServicePrincipal</c>).</param>
/// <param name="ClientId">The service principal's application (client) id.</param>
/// <param name="ClientSecret">A new client secret; null keeps the stored one.</param>
public sealed record AzureDevOpsInput(string Organization, string Project, string Auth, string? Pat, string? TenantId = null, string? ClientId = null, string? ClientSecret = null);

/// <summary>The git step: agentd's public key, when it has one. <see cref="OverHttps"/>: Azure DevOps goes over HTTPS with agentd's sign-in, so the key is only for SSH remotes.</summary>
public sealed record GitKeyStep(bool Exists, string? PublicKey, string? Fingerprint, string? Path, bool OverHttps = false)
{
    public static GitKeyStep From(GitKeyInfo? key) => key is null ? new(false, null, null, null) : new(true, key.PublicKey, key.Fingerprint, key.Path);
}

/// <summary>The Claude step: a stored <c>claude setup-token</c> token, and the server's own Claude Code login.</summary>
public sealed record ClaudeStep(SecretStatus Token, ClaudeLogin Server);

/// <summary>A user in <c>Agentd:Users</c> with a Discord identity (agentd only answers people it knows).</summary>
public sealed record ChatUser(string Name, string DiscordId);

/// <summary>The chat step (Discord): the channel agentd works in, the bot token's status, and who it answers.</summary>
public sealed record ChatStep(bool Enabled, string? GuildId, string? ChannelId, SecretStatus BotToken, IReadOnlyList<ChatUser> Users);

/// <param name="Enabled">Off: agentd works without chat (the web UI only).</param>
/// <param name="GuildId">The Discord server's ID.</param>
/// <param name="ChannelId">The channel's ID.</param>
/// <param name="BotToken">A new token; null keeps the saved one.</param>
/// <param name="UserName">Your name in agentd (with <paramref name="UserDiscordId"/>: added as an Admin, or the ID added to that user).</param>
/// <param name="UserDiscordId">Your Discord user ID.</param>
public sealed record ChatInput(bool Enabled, string? GuildId, string? ChannelId, string? BotToken, string? UserName, string? UserDiscordId);

/// <summary>A repository in <c>Agentd:Repositories:Items</c> (the daemon registers and clones these at start, and when agentd.json changes).</summary>
public sealed record RepositoryEntry(string Url, string? Name, string? BaseBranch, string? MatchTag, IReadOnlyList<string> MatchAreaPaths);

/// <param name="Url">The clone URL (Azure DevOps, SSH or HTTPS).</param>
/// <param name="Name">Optional; default: the repository's name.</param>
/// <param name="BaseBranch">Optional; default: the remote's default branch.</param>
/// <param name="MatchTag">Optional; default <c>repo:&lt;name&gt;</c> unless area paths are given.</param>
/// <param name="MatchAreaPaths">Work items under these area paths go to this repository.</param>
public sealed record RepositoryInput(string Url, string? Name, string? BaseBranch, string? MatchTag, IReadOnlyList<string>? MatchAreaPaths);

/// <summary>One line of the review: a step, whether it's required to finish, and its check.</summary>
public sealed record ReviewItem(string Step, string Title, bool Required, StepCheck Check);

/// <summary>Setup is finished: the daemon must restart to use the new settings.</summary>
public sealed record FinishResult(DateTimeOffset CompletedAt);

/// <summary>Another provider (DeepSeek, …): where it is and which models; the API key's status only.</summary>
public sealed record ProfileView(string Name, string? BaseUrl, string? Model, string? SmallModel, SecretStatus ApiKey);

/// <summary>One step's model, effort and provider (empty: the defaults).</summary>
public sealed record StepView(string Step, string? Model, string? Effort, string? Profile);

/// <summary>The models step: the providers, and which runs each step.</summary>
public sealed record ModelsStep(IReadOnlyList<ProfileView> Profiles, IReadOnlyList<StepView> Steps);

/// <param name="Name">The provider's name in agentd (e.g. <c>deepseek</c>).</param>
/// <param name="BaseUrl">Its Anthropic-compatible endpoint.</param>
/// <param name="Model">The model ID at the provider.</param>
/// <param name="SmallModel">The cheaper model for background tasks; default: <paramref name="Model"/>.</param>
/// <param name="ApiKey">A new key; null keeps the saved one.</param>
public sealed record ProfileInput(string Name, string? BaseUrl, string? Model, string? SmallModel, string? ApiKey);

/// <summary>A saved step. The daemon reads these settings at start, so they apply after a restart.</summary>
public sealed record SaveResult(bool RestartRequired);

/// <summary>
/// The setup and settings use cases, shared by the web wizard, Settings and <c>agentd init</c>
/// (docs/architect/deployment.md §5a). Each step has a Save and a Test; secrets are write-only and
/// every change is audited without its value.
/// </summary>
public sealed class SetupService(
    IConfigWriter config,
    ISecrets secrets,
    ISettingsAudit audit,
    IDatabaseProbe database,
    IAzureDevOpsProbe azureDevOps,
    IGitKey gitKey,
    IClaudeProbe claude,
    IChatProbe chat,
    IGitRemote remote,
    ISetupLink link,
    IOptions<JobOptions> jobs,
    TimeProvider time)
{
    public const string ConnectionStringSecret = "ConnectionStrings:agentd";
    public const string PatSecret = "AzureDevOps:Pat";
    public const string ClientSecretSecret = "AzureDevOps:ClientSecret";
    public const string ClaudeTokenSecret = "Claude:OAuthToken";
    public const string DiscordTokenSecret = "Messaging:Providers:Discord:BotToken";
    private const string Discord = "Messaging:Providers:Discord";
    public const string PatAuth = "Pat";
    public const string AzCliAuth = "AzCli";
    public const string ServicePrincipalAuth = "ServicePrincipal";
    public const string EntraAuth = "Entra";

    public DatabaseStep GetDatabase() => new(secrets.Status(ConnectionStringSecret));

    public async Task<Result<SaveResult>> SaveDatabaseAsync(string connectionString, string by, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return DomainError.Validation("Enter the PostgreSQL connection string.");
        }

        if (database.Problem(connectionString) is { } problem)
        {
            return DomainError.Validation(problem);
        }

        secrets.Store(ConnectionStringSecret, connectionString.Trim(), by);
        await audit.RecordAsync([Change(ConnectionStringSecret, "secret", "set", by)], cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>Tests <paramref name="connectionString"/>, or the stored one when it's null.</summary>
    public Task<StepCheck> TestDatabaseAsync(string? connectionString, CancellationToken cancellationToken)
    {
        var value = string.IsNullOrWhiteSpace(connectionString) ? secrets.TryGet(ConnectionStringSecret) : connectionString.Trim();
        if (value is null)
        {
            return Task.FromResult(new StepCheck(false, "No connection string saved yet.", "enter one and save it"));
        }

        return database.Problem(value) is { } problem
            ? Task.FromResult(new StepCheck(false, problem, "check the connection string"))
            : database.TestAsync(value, cancellationToken);
    }

    /// <summary>Creates or updates the schema with the stored connection string.</summary>
    public async Task<StepCheck> MigrateDatabaseAsync(string by, CancellationToken cancellationToken)
    {
        if (secrets.TryGet(ConnectionStringSecret) is not { } value)
        {
            return new StepCheck(false, "No connection string saved yet.", "save the connection string first");
        }

        var result = await database.MigrateAsync(value, cancellationToken).ConfigureAwait(false);
        if (result.Ok)
        {
            await audit.RecordAsync([Change("Database:Schema", "action", "migrated", by)], cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    public AzureDevOpsStep GetAzureDevOps() => new(
        config.Read("AzureDevOps:Organization"),
        config.Read("AzureDevOps:Project"),
        AuthOf(config.Read("AzureDevOps:Auth")) ?? AzCliAuth,
        secrets.Status(PatSecret),
        config.Read("AzureDevOps:TenantId"),
        config.Read("AzureDevOps:ClientId"),
        secrets.Status(ClientSecretSecret),
        [.. config.Children(OrganizationsSection).Order(StringComparer.OrdinalIgnoreCase).Select(Organization)]);

    /// <summary>Where the organizations with their own sign-in are (each one's Auth, TenantId, ClientId, and the Pat or ClientSecret secret).</summary>
    public const string OrganizationsSection = "AzureDevOps:Organizations";

    /// <summary>
    /// Sets an organization's own settings: its sign-in (another tenant's service principal, its own PAT, …, or <c>Default</c>:
    /// the one above) and the projects agentd polls there. The default organization keeps its sign-in above, so here it can
    /// only add projects. A secret is needed the first time; one the sign-in no longer uses is removed.
    /// </summary>
    public async Task<Result<SaveResult>> SaveOrganizationAsync(OrganizationInput input, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var settings = OrganizationSettings(input);
        if (!settings.IsSuccess)
        {
            return settings.Error;
        }

        var (name, c, projects) = settings.Value;
        var (pat, secret) = ($"{OrganizationsSection}:{name}:Pat", $"{OrganizationsSection}:{name}:ClientSecret");
        if (c is not null && c.UsePat && string.IsNullOrWhiteSpace(input.Pat) && !secrets.Status(pat).Set)
        {
            return DomainError.Validation($"Enter a personal access token for {name}.");
        }

        if (c?.Principal is not null && string.IsNullOrWhiteSpace(input.ClientSecret) && !secrets.Status(secret).Set)
        {
            return DomainError.Validation($"Enter the client secret of {name}'s app (Certificates & secrets in its app registration).");
        }

        var reviewer = ReviewerSettings(name, input.Reviewer);
        if (!reviewer.IsSuccess)
        {
            return reviewer.Error;
        }

        var reviewerSecret = $"{OrganizationsSection}:{name}:Reviewer:ClientSecret";
        if (reviewer.Value is not null && string.IsNullOrWhiteSpace(input.Reviewer!.ClientSecret) && !secrets.Status(reviewerSecret).Set)
        {
            return DomainError.Validation($"Enter the client secret of {name}'s reviewer app.");
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [$"{OrganizationsSection}:{name}:Auth"] = c is null ? null : c.UsePat ? PatAuth : c.Principal is not null ? ServicePrincipalAuth : c.Entra ? EntraAuth : AzCliAuth,
            [$"{OrganizationsSection}:{name}:TenantId"] = c?.Principal?.TenantId ?? c?.TenantId,
            [$"{OrganizationsSection}:{name}:ClientId"] = c?.Principal?.ClientId,
            [$"{OrganizationsSection}:{name}:Projects"] = null,   // the old list goes first, then the new one
            [$"{OrganizationsSection}:{name}:Reviewer"] = null,
        };
        if (reviewer.Value is { } account)
        {
            values[$"{OrganizationsSection}:{name}:Reviewer:Auth"] = ServicePrincipalAuth;
            values[$"{OrganizationsSection}:{name}:Reviewer:TenantId"] = account.TenantId;
            values[$"{OrganizationsSection}:{name}:Reviewer:ClientId"] = account.ClientId;
        }

        for (var i = 0; i < projects.Count; i++)
        {
            values[string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{OrganizationsSection}:{name}:Projects:{i}")] = projects[i];
        }

        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        var changes = values.Keys.Select(k => Change(k, "config", "set", by)).ToList();
        foreach (var (key, value, used) in new[] { (pat, input.Pat, c?.UsePat == true), (secret, input.ClientSecret, c?.Principal is not null), (reviewerSecret, input.Reviewer?.ClientSecret, reviewer.Value is not null) })
        {
            if (used && !string.IsNullOrWhiteSpace(value))
            {
                secrets.Store(key, value.Trim(), by);
                changes.Add(Change(key, "secret", "set", by));
            }
            else if (!used && secrets.Remove(key))
            {
                changes.Add(Change(key, "secret", "removed", by));
            }
        }

        await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>
    /// The organization's lowercase name, its own sign-in (null: the default one, <see cref="DefaultAuth"/>) and its projects,
    /// or why they can't work.
    /// </summary>
    private Result<(string Name, AzureDevOpsConnection? Connection, List<string> Projects)> OrganizationSettings(OrganizationInput input)
    {
        if (OrganizationName(input.Name)?.ToLowerInvariant() is not { } name)
        {
            return DomainError.Validation("Enter the organization: its name or URL (https://dev.azure.com/<name>).");
        }

        var projects = new List<string>();
        foreach (var project in (input.Projects ?? []).Select(p => p?.Trim() ?? string.Empty).Where(p => p.Length > 0))
        {
            if (project.Length > 64 || project.IndexOfAny(['/', '\\', ':', '?', '#']) >= 0)
            {
                return DomainError.Validation($"`{project}` isn't a project name: at most 64 characters, without / \\ : ? #.");
            }

            if (!projects.Contains(project, StringComparer.OrdinalIgnoreCase))
            {
                projects.Add(project);
            }
        }

        var defaultOrganization = string.Equals(name, OrganizationName(config.Read("AzureDevOps:Organization")), StringComparison.OrdinalIgnoreCase);
        if (string.Equals(input.Auth?.Trim(), DefaultAuth, StringComparison.OrdinalIgnoreCase))
        {
            return projects.Count == 0 && input.Reviewer is null
                ? DomainError.Validation($"Add a project of {name} to poll or a reviewer account, or choose how {name} signs in.")
                : (name, null, projects);
        }

        if (defaultOrganization)
        {
            return DomainError.Validation($"{name} is the default organization: change its sign-in above (here it can only poll more projects).");
        }

        var connection = Validate(new AzureDevOpsInput(name, string.Empty, input.Auth ?? string.Empty, input.Pat, input.TenantId, input.ClientId, input.ClientSecret), project: false);
        return connection.IsSuccess ? (name, connection.Value with { Organization = name }, projects) : connection.Error!;
    }

    /// <summary>The reviewer account's tenant and client ids (null: none), or why they can't work.</summary>
    private static Result<ServicePrincipal?> ReviewerSettings(string name, ReviewerInput? input)
    {
        if (input is null)
        {
            return (ServicePrincipal?)null;
        }

        var tenant = input.TenantId?.Trim() ?? string.Empty;
        var client = input.ClientId?.Trim() ?? string.Empty;
        if (!Guid.TryParse(tenant, out _) && !IsDomain(tenant))
        {
            return DomainError.Validation($"Enter the tenant of {name}'s reviewer app: the Directory (tenant) ID from its app registration.");
        }

        return Guid.TryParse(client, out _)
            ? new ServicePrincipal(tenant, client, string.Empty)
            : DomainError.Validation($"Enter the Application (client) ID of {name}'s reviewer app.");
    }

    /// <summary>
    /// Signs in to the organization as its reviewer account (<paramref name="input"/>'s, an empty secret: the saved one) and
    /// says who it is there. Nothing is saved.
    /// </summary>
    public async Task<StepCheck> TestReviewerAsync(OrganizationInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (OrganizationName(input.Name)?.ToLowerInvariant() is not { } name)
        {
            return new StepCheck(false, "Enter the organization: its name or URL (https://dev.azure.com/<name>).", null);
        }

        var reviewer = ReviewerSettings(name, input.Reviewer ?? new ReviewerInput(null, null, null));
        if (!reviewer.IsSuccess)
        {
            return new StepCheck(false, reviewer.Error!.Message, "copy them from the reviewer app's Overview");
        }

        if ((Blank(input.Reviewer?.ClientSecret) ?? secrets.TryGet($"{OrganizationsSection}:{name}:Reviewer:ClientSecret")) is not { } secret)
        {
            return new StepCheck(false, $"No client secret given or saved for {name}'s reviewer app.", "create one under Certificates & secrets in its app registration");
        }

        return await azureDevOps.TestSignInAsync(new AzureDevOpsConnection(name, string.Empty, false, null, reviewer.Value! with { ClientSecret = secret }), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>An organization entry without its own sign-in: it uses the default one above, and only adds projects.</summary>
    public const string DefaultAuth = "Default";

    /// <summary>Takes an organization's own sign-in away (and its secrets): it signs in with the default settings again.</summary>
    public async Task<Result<SaveResult>> RemoveOrganizationAsync(string name, string by, CancellationToken cancellationToken)
    {
        var organization = OrganizationName(name)?.ToLowerInvariant() ?? string.Empty;
        if (!config.Children(OrganizationsSection).Contains(organization, StringComparer.OrdinalIgnoreCase))
        {
            return DomainError.NotFound($"The organization {name}'s own sign-in");
        }

        await config.SetAsync(new Dictionary<string, string?> { [$"{OrganizationsSection}:{organization}"] = null }, cancellationToken).ConfigureAwait(false);
        var changes = new List<SettingsChange> { Change($"{OrganizationsSection}:{organization}", "config", "removed", by) };
        foreach (var key in new[] { $"{OrganizationsSection}:{organization}:Pat", $"{OrganizationsSection}:{organization}:ClientSecret", $"{OrganizationsSection}:{organization}:Reviewer:ClientSecret" })
        {
            if (secrets.Remove(key))
            {
                changes.Add(Change(key, "secret", "removed", by));
            }
        }

        await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>
    /// Signs in to the organization with <paramref name="input"/> (an empty secret: the saved one; <c>Default</c>: the saved
    /// default sign-in) and, for each of its projects, runs the daemon's work item query there. Nothing is saved.
    /// </summary>
    public async Task<StepCheck> TestOrganizationAsync(OrganizationInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var settings = OrganizationSettings(input);
        if (!settings.IsSuccess)
        {
            return new StepCheck(false, settings.Error!.Message, "fill in the organization, its sign-in and its projects");
        }

        var (name, own, projects) = settings.Value;
        var (patKey, secretKey) = own is null ? (PatSecret, ClientSecretSecret) : ($"{OrganizationsSection}:{name}:Pat", $"{OrganizationsSection}:{name}:ClientSecret");
        AzureDevOpsConnection c;
        if (own is null)
        {
            var saved = GetAzureDevOps();
            var fallback = Validate(new AzureDevOpsInput(name, string.Empty, saved.Auth, null, saved.TenantId, saved.ClientId), project: false);
            if (!fallback.IsSuccess)
            {
                return new StepCheck(false, $"The default sign-in isn't set up: {fallback.Error!.Message}", "save the sign-in above first");
            }

            c = fallback.Value with { Organization = name };
        }
        else
        {
            c = own;
        }

        if (c.UsePat)
        {
            c = c with { Pat = (own is null ? null : Blank(input.Pat)) ?? secrets.TryGet(patKey) };
            if (c.Pat is null)
            {
                return new StepCheck(false, $"No personal access token given or saved for {name}.", "create one in that organization (User settings → Personal access tokens)");
            }
        }

        if (c.Principal is { } principal)
        {
            if (((own is null ? null : Blank(input.ClientSecret)) ?? secrets.TryGet(secretKey)) is not { } secret)
            {
                return new StepCheck(false, $"No client secret given or saved for {name}.", "create one under Certificates & secrets in the app registration");
            }

            c = c with { Principal = principal with { ClientSecret = secret } };
        }

        if (projects.Count == 0)
        {
            return await azureDevOps.TestSignInAsync(c, cancellationToken).ConfigureAwait(false);
        }

        var found = new List<string>();
        foreach (var project in projects)
        {
            var check = await azureDevOps.TestAsync(c with { Project = project }, jobs.Value, cancellationToken).ConfigureAwait(false);
            if (!check.Ok)
            {
                return check with { Message = $"{project}: {check.Message}" };
            }

            found.Add(check.Message);
        }

        return new StepCheck(true, string.Join(" ", found));
    }

    private OrganizationView Organization(string name)
    {
        var prefix = $"{OrganizationsSection}:{name}";
        return new(name, AuthOf(config.Read($"{prefix}:Auth")) ?? DefaultAuth, config.Read($"{prefix}:TenantId"), config.Read($"{prefix}:ClientId"),
            secrets.Status($"{prefix}:Pat"), secrets.Status($"{prefix}:ClientSecret"),
            [.. config.Children($"{prefix}:Projects").OrderBy(i => int.TryParse(i, out var n) ? n : int.MaxValue).Select(i => config.Read($"{prefix}:Projects:{i}")).OfType<string>().Where(p => p.Length > 0)],
            config.Read($"{prefix}:Reviewer:ClientId") is { Length: > 0 } reviewerClient
                ? new ReviewerView(config.Read($"{prefix}:Reviewer:TenantId"), reviewerClient, secrets.Status($"{prefix}:Reviewer:ClientSecret"))
                : null);
    }

    public async Task<Result<SaveResult>> SaveAzureDevOpsAsync(AzureDevOpsInput input, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var connection = Validate(input);
        if (!connection.IsSuccess)
        {
            return connection.Error;
        }

        var c = connection.Value!;
        if (c.UsePat && string.IsNullOrWhiteSpace(input.Pat) && !secrets.Status(PatSecret).Set)
        {
            return DomainError.Validation("Enter a personal access token, or choose az login.");
        }

        if (c.Principal is not null && string.IsNullOrWhiteSpace(input.ClientSecret) && !secrets.Status(ClientSecretSecret).Set)
        {
            return DomainError.Validation("Enter the app's client secret (Certificates & secrets in its app registration).");
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["AzureDevOps:Organization"] = c.Organization,
            ["AzureDevOps:Project"] = c.Project,
            ["AzureDevOps:Auth"] = c.UsePat ? PatAuth : c.Principal is not null ? ServicePrincipalAuth : c.Entra ? EntraAuth : AzCliAuth,
        };
        if (c.Principal is { } principal)
        {
            values["AzureDevOps:TenantId"] = principal.TenantId;
            values["AzureDevOps:ClientId"] = principal.ClientId;
        }
        else if (c.Entra)
        {
            values["AzureDevOps:TenantId"] = c.TenantId;
        }

        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        var changes = values.Keys.Select(k => Change(k, "config", "set", by)).ToList();
        if (!string.IsNullOrWhiteSpace(input.Pat))
        {
            secrets.Store(PatSecret, input.Pat.Trim(), by);
            changes.Add(Change(PatSecret, "secret", "set", by));
        }

        if (c.Principal is not null && !string.IsNullOrWhiteSpace(input.ClientSecret))
        {
            secrets.Store(ClientSecretSecret, input.ClientSecret.Trim(), by);
            changes.Add(Change(ClientSecretSecret, "secret", "set", by));
        }

        await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>Tests <paramref name="input"/> (a PAT left empty: the stored one), or the saved settings when it's null.</summary>
    public async Task<StepCheck> TestAzureDevOpsAsync(AzureDevOpsInput? input, CancellationToken cancellationToken)
    {
        var saved = GetAzureDevOps();
        input ??= new AzureDevOpsInput(saved.Organization ?? string.Empty, saved.Project ?? string.Empty, saved.Auth, null, saved.TenantId, saved.ClientId);
        var connection = Validate(input);
        if (!connection.IsSuccess)
        {
            return new StepCheck(false, connection.Error!.Message, "fill in the organization and project");
        }

        var c = connection.Value!;
        if (c.UsePat)
        {
            c = c with { Pat = string.IsNullOrWhiteSpace(input.Pat) ? secrets.TryGet(PatSecret) : input.Pat.Trim() };
            if (string.IsNullOrWhiteSpace(c.Pat))
            {
                return new StepCheck(false, "No personal access token given or saved.", "create one with Work Items (read & write), Code (read & write) and Build (read)");
            }
        }

        if (c.Principal is { } principal)
        {
            var secret = string.IsNullOrWhiteSpace(input.ClientSecret) ? secrets.TryGet(ClientSecretSecret) : input.ClientSecret.Trim();
            if (string.IsNullOrWhiteSpace(secret))
            {
                return new StepCheck(false, "No client secret given or saved.", "create one under Certificates & secrets in the app registration");
            }

            c = c with { Principal = principal with { ClientSecret = secret } };
        }

        return await azureDevOps.TestAsync(c, jobs.Value, cancellationToken).ConfigureAwait(false);
    }

    public GitKeyStep GetGitKey() => GitKeyStep.From(gitKey.Read()) with { OverHttps = OverHttps() };

    /// <summary>Generates agentd's SSH key; an existing key is never replaced (repositories may already trust it).</summary>
    public async Task<Result<GitKeyStep>> GenerateGitKeyAsync(string by, CancellationToken cancellationToken)
    {
        if (gitKey.Read() is { } existing)
        {
            return DomainError.Conflict($"agentd already has an SSH key ({existing.Path}). To replace it, delete it and its .pub on the server first.");
        }

        var key = await gitKey.GenerateAsync($"agentd@{Environment.MachineName}", cancellationToken).ConfigureAwait(false);
        await audit.RecordAsync([Change("Git:SshKey", "key", "generated", by)], cancellationToken).ConfigureAwait(false);
        return GitKeyStep.From(key) with { OverHttps = OverHttps() };
    }

    /// <summary>Tests access to a repository (its SSH clone URL) with agentd's key, or the user's own when there's none.</summary>
    public Task<StepCheck> TestGitAccessAsync(string? url, CancellationToken cancellationToken)
    {
        var value = url?.Trim();
        if (string.IsNullOrEmpty(value) || value.StartsWith('-') || value.Any(char.IsWhiteSpace))
        {
            return Task.FromResult(new StepCheck(false, "Enter a repository's clone URL.", "e.g. git@ssh.dev.azure.com:v3/<org>/<project>/<repo>"));
        }

        return gitKey.TestAsync(value, cancellationToken);
    }

    public async Task<ClaudeStep> GetClaudeAsync(CancellationToken cancellationToken) =>
        new(secrets.Status(ClaudeTokenSecret), await claude.StatusAsync(cancellationToken).ConfigureAwait(false));

    /// <summary>Stores a <c>claude setup-token</c> token (agents get it as <c>CLAUDE_CODE_OAUTH_TOKEN</c>, nothing else).</summary>
    public async Task<Result<SaveResult>> SaveClaudeTokenAsync(string token, string by, CancellationToken cancellationToken)
    {
        var value = token?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length < 20 || value.Any(char.IsWhiteSpace))
        {
            return DomainError.Validation("Paste the whole token that claude setup-token printed (one line, no spaces).");
        }

        secrets.Store(ClaudeTokenSecret, value, by);
        await audit.RecordAsync([Change(ClaudeTokenSecret, "secret", "set", by)], cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>Forgets the token: agents then use the server's own login.</summary>
    public async Task<SaveResult> RemoveClaudeTokenAsync(string by, CancellationToken cancellationToken)
    {
        if (secrets.Remove(ClaudeTokenSecret))
        {
            await audit.RecordAsync([Change(ClaudeTokenSecret, "secret", "removed", by)], cancellationToken).ConfigureAwait(false);
        }

        return new SaveResult(RestartRequired: true);
    }

    /// <summary>A test prompt with the given token, else the saved one, else the server's login. Nothing is saved.</summary>
    public Task<StepCheck> TestClaudeAsync(string? token, CancellationToken cancellationToken) =>
        claude.TestAsync(string.IsNullOrWhiteSpace(token) ? secrets.TryGet(ClaudeTokenSecret) : token.Trim(), cancellationToken);

    public ChatStep GetChat() => new(
        string.Equals(config.Read($"{Discord}:Enabled"), "true", StringComparison.OrdinalIgnoreCase),
        config.Read($"{Discord}:GuildId"),
        config.Read($"{Discord}:ChannelId"),
        secrets.Status(DiscordTokenSecret),
        [.. Users().Where(u => u.DiscordId is not null).Select(u => new ChatUser(u.Name, u.DiscordId!))]);

    public async Task<Result<SaveResult>> SaveChatAsync(ChatInput input, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!input.Enabled)
        {
            await config.SetAsync(new Dictionary<string, string?> { [$"{Discord}:Enabled"] = "false" }, cancellationToken).ConfigureAwait(false);
            await audit.RecordAsync([Change($"{Discord}:Enabled", "config", "set", by)], cancellationToken).ConfigureAwait(false);
            return new SaveResult(RestartRequired: true);
        }

        if (ValidateChat(input) is { } problem)
        {
            return DomainError.Validation(problem);
        }

        if (string.IsNullOrWhiteSpace(input.BotToken) && !secrets.Status(DiscordTokenSecret).Set)
        {
            return DomainError.Validation("Enter the bot token.");
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [$"{Discord}:Enabled"] = "true",
            [$"{Discord}:GuildId"] = input.GuildId!.Trim(),
            [$"{Discord}:ChannelId"] = input.ChannelId!.Trim(),
        };
        if (!string.IsNullOrWhiteSpace(input.UserDiscordId))
        {
            AddUser(values, input.UserName!.Trim(), input.UserDiscordId.Trim());
        }

        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        var changes = values.Keys.Select(k => Change(k, "config", "set", by)).ToList();
        if (!string.IsNullOrWhiteSpace(input.BotToken))
        {
            secrets.Store(DiscordTokenSecret, input.BotToken.Trim(), by);
            changes.Add(Change(DiscordTokenSecret, "secret", "set", by));
        }

        await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>Posts a test message with the given settings (an empty token: the saved one). Nothing is saved.</summary>
    public async Task<StepCheck> TestChatAsync(ChatInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (ValidateChat(input with { UserName = null, UserDiscordId = null }) is { } problem)
        {
            return new StepCheck(false, problem, "fill in the server and channel IDs");
        }

        var token = string.IsNullOrWhiteSpace(input.BotToken) ? secrets.TryGet(DiscordTokenSecret) : input.BotToken.Trim();
        return token is null
            ? new StepCheck(false, "No bot token given or saved.", "Discord Developer Portal → your application → Bot → Reset Token")
            : await chat.TestAsync(new ChatConnection(token, input.GuildId!.Trim(), input.ChannelId!.Trim()), cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<RepositoryEntry> GetRepositories()
    {
        var entries = new List<RepositoryEntry>();
        for (var i = 0; config.Read($"Repositories:Items:{i}:Url") is { } url; i++)
        {
            var paths = new List<string>();
            for (var j = 0; config.Read($"Repositories:Items:{i}:MatchAreaPaths:{j}") is { } path; j++)
            {
                paths.Add(path);
            }

            entries.Add(new RepositoryEntry(url, config.Read($"Repositories:Items:{i}:Name"), config.Read($"Repositories:Items:{i}:BaseBranch"), config.Read($"Repositories:Items:{i}:MatchTag"), paths));
        }

        return entries;
    }

    /// <summary>
    /// Takes repository <paramref name="name"/> (its name, or its Azure DevOps name when it has none) out of <c>agentd.json</c>,
    /// moving the ones after it up, so the daemon doesn't register it again at its next start. False when it isn't there; an
    /// error when a source under agentd.json would bring it (or one of its values) back.
    /// </summary>
    public async Task<Result<bool>> RemoveRepositoryAsync(string name, string by, CancellationToken cancellationToken)
    {
        var existing = GetRepositories();
        var index = existing.ToList().FindIndex(r => string.Equals(NameOf(r), name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            return false;
        }

        var left = existing.Where((_, i) => i != index).ToList();
        if (await WriteRepositoriesAsync(left, existing.Count, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        await audit.RecordAsync([Change($"Repositories:Items:{index}", "config", "removed", by)], cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Writes the whole list to agentd.json, every key of every repository, and drops the slots after it. Configuration
    /// merges lists by index, so a list that is partly in appsettings (or another source under agentd.json) is copied into
    /// agentd.json first; an add then lands right after it instead of leaving a gap. agentd.json can't take a value away
    /// from those sources, so when one would still supply a key this list leaves empty, nothing is written.
    /// </summary>
    private async Task<DomainError?> WriteRepositoriesAsync(List<RepositoryEntry> list, int before, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        var stuck = new List<string>();
        for (var i = 0; i < list.Count; i++)
        {
            var (r, at) = (list[i], $"Repositories:Items:{i}");
            foreach (var (key, value) in new[] { ("Url", r.Url), ("Name", r.Name), ("BaseBranch", r.BaseBranch), ("MatchTag", r.MatchTag) })
            {
                values[$"{at}:{key}"] = value;
                if (value is null && config.SetBelow($"{at}:{key}") is { } source)
                {
                    stuck.Add($"{at}:{key} ({source})");
                }
            }

            values[$"{at}:MatchAreaPaths"] = null;
            for (var j = 0; j < r.MatchAreaPaths.Count; j++)
            {
                values[$"{at}:MatchAreaPaths:{j}"] = r.MatchAreaPaths[j];
            }

            if (config.SetBelow($"{at}:MatchAreaPaths:{r.MatchAreaPaths.Count}") is { } paths)
            {
                stuck.Add($"{at}:MatchAreaPaths ({paths})");
            }
        }

        // From the end, so each removal leaves the ones before it where they are.
        for (var i = before - 1; i >= list.Count; i--)
        {
            values[$"Repositories:Items:{i}"] = null;
        }

        if (config.SetBelow($"Repositories:Items:{list.Count}:Url") is { } more)
        {
            stuck.Add($"Repositories:Items:{list.Count} ({more})");
        }

        if (stuck.Count > 0)
        {
            return DomainError.Validation($"agentd.json can't change the repository list: {string.Join(", ", stuck)} would still be set. Edit Agentd:Repositories:Items there.");
        }

        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        return null;
    }

    /// <summary>A listed repository's name: its own, else its Azure DevOps name (what <c>agentd repo add</c> registers it as).</summary>
    private static string? NameOf(RepositoryEntry r) => r.Name ?? (RemoteUrl.Parse(r.Url) is { IsSuccess: true } url ? url.Value.AzureDevOps.Name : null);

    /// <summary>
    /// Adds a repository to <c>agentd.json</c> after reaching it (the default branch is detected, as in <c>agentd repo add</c>).
    /// The running daemon registers and clones it within seconds (<c>RepositoryConfigWatcher</c>).
    /// </summary>
    public async Task<Result<RepositoryEntry>> AddRepositoryAsync(RepositoryInput input, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var url = RemoteUrl.Parse(input.Url);
        if (!url.IsSuccess)
        {
            return url.Error;
        }

        var existing = GetRepositories();
        if (existing.Any(r => string.Equals(r.Url, url.Value.Value, StringComparison.OrdinalIgnoreCase)))
        {
            return DomainError.Conflict($"{url.Value} is already added.");
        }

        string baseBranch;
        try
        {
            baseBranch = string.IsNullOrWhiteSpace(input.BaseBranch)
                ? await remote.GetDefaultBranchAsync(url.Value.Value, cancellationToken).ConfigureAwait(false)
                : input.BaseBranch.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return DomainError.Validation($"Cannot reach {url.Value}: {ex.Message}");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? url.Value.AzureDevOps.Name : input.Name.Trim();
        var paths = (input.MatchAreaPaths ?? []).Select(p => p.Trim()).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var tag = string.IsNullOrWhiteSpace(input.MatchTag) ? (paths.Count == 0 ? $"repo:{name}" : null) : input.MatchTag.Trim();
        var added = new RepositoryEntry(url.Value.Value, name, baseBranch, tag, paths);
        if (await WriteRepositoriesAsync([.. existing, added], existing.Count, cancellationToken).ConfigureAwait(false) is { } refused)
        {
            return refused;
        }

        var at = $"Repositories:Items:{existing.Count}";
        await audit.RecordAsync([Change(at, "config", "added", by)], cancellationToken).ConfigureAwait(false);
        return added;
    }

    /// <summary>Reaches the repository with agentd's git setup and reports its default branch. Nothing is saved.</summary>
    public async Task<StepCheck> TestRepositoryAsync(string? url, CancellationToken cancellationToken)
    {
        var parsed = RemoteUrl.Parse(url);
        if (!parsed.IsSuccess)
        {
            return new StepCheck(false, parsed.Error.Message, "use the repository's Azure DevOps clone URL (SSH or HTTPS)");
        }

        try
        {
            var branch = await remote.GetDefaultBranchAsync(parsed.Value.Value, cancellationToken).ConfigureAwait(false);
            var repo = parsed.Value.AzureDevOps;
            return new StepCheck(true, $"Reached {repo.Organization}/{repo.Project}/{repo.Name}; its default branch is {branch}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StepCheck(false, ex.Message, OverHttps(parsed.Value.Value)
                ? "agentd reaches it over HTTPS with its Azure DevOps sign-in (the Azure DevOps step): check that sign-in can read this repository"
                : "check the Git access step: agentd's key must be added where the repository lives");
        }
    }

    /// <summary>
    /// Whether git reaches <paramref name="url"/> over HTTPS with agentd's Azure DevOps sign-in, needing no SSH key: an
    /// HTTPS URL always, an SSH one while <c>Git:AzureDevOpsOverHttps</c> is on (the default).
    /// </summary>
    private bool OverHttps(string? url = null) =>
        url?.StartsWith("https://", StringComparison.OrdinalIgnoreCase) == true
        || !string.Equals(config.Read("Git:AzureDevOpsOverHttps"), "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Every step's own Test against the saved settings (not the running daemon's, which a restart replaces). Chat is
    /// only checked for completeness: a test message on every review would be noise.
    /// </summary>
    public async Task<IReadOnlyList<ReviewItem>> ReviewAsync(CancellationToken cancellationToken)
    {
        var items = new List<ReviewItem>
        {
            new("database", "Database", true, await TestDatabaseAsync(null, cancellationToken).ConfigureAwait(false)),
            new("azure-devops", "Azure DevOps", true, await TestAzureDevOpsAsync(null, cancellationToken).ConfigureAwait(false)),
            new("git", "Git access", false, gitKey.Read() is { } key
                ? new StepCheck(true, $"agentd's SSH key {key.Fingerprint}.")
                : OverHttps() ? new StepCheck(true, "Azure DevOps over HTTPS with agentd's Azure DevOps sign-in: no SSH key needed.")
                : new StepCheck(false, "agentd has no SSH key: git uses the SSH setup of the user it runs as.", "generate one in the Git access step, unless that setup already works")),
            new("claude", "Claude", true, await TestClaudeAsync(null, cancellationToken).ConfigureAwait(false)),
        };

        var chat = GetChat();
        items.Add(new("chat", "Chat", false, !chat.Enabled
            ? new StepCheck(true, "Off: everything happens in the web UI.")
            : chat.BotToken.Set && chat.Users.Count > 0
                ? new StepCheck(true, $"Discord, answering {string.Join(", ", chat.Users.Select(u => u.Name))}.")
                : new StepCheck(false, "Discord is on, but the bot token or a user with a Discord ID is missing.", "finish the Chat step")));

        var repositories = GetRepositories();
        if (repositories.Count == 0)
        {
            items.Add(new("repositories", "Repositories", false, new StepCheck(false, "No repositories yet.", "add one in the Repositories step, or later with agentd repo add")));
        }

        foreach (var repository in repositories)
        {
            items.Add(new("repositories", repository.Name ?? repository.Url, false, await TestRepositoryAsync(repository.Url, cancellationToken).ConfigureAwait(false)));
        }

        return items;
    }

    /// <summary>
    /// Finishes setup when every required check passes: <c>Setup:CompletedAt</c> goes into agentd.json and the
    /// one-time link is revoked, which also ends the setup session. Settings stay editable by an Admin.
    /// </summary>
    public async Task<Result<FinishResult>> FinishAsync(string by, CancellationToken cancellationToken)
    {
        var failing = (await ReviewAsync(cancellationToken).ConfigureAwait(false)).Where(i => i.Required && !i.Check.Ok).Select(i => i.Title).ToList();
        if (failing.Count > 0)
        {
            return DomainError.Validation($"Not finished yet: {string.Join(", ", failing)} must pass first.");
        }

        var at = time.GetUtcNow();
        await config.SetAsync(new Dictionary<string, string?> { ["Setup:CompletedAt"] = at.ToString("O", System.Globalization.CultureInfo.InvariantCulture) }, cancellationToken).ConfigureAwait(false);
        link.Revoke();
        await audit.RecordAsync([Change("Setup:CompletedAt", "config", "set", by)], cancellationToken).ConfigureAwait(false);
        return new FinishResult(at);
    }

    private static string? ValidateChat(ChatInput input)
    {
        if (!IsSnowflake(input.GuildId) || !IsSnowflake(input.ChannelId))
        {
            return "The server and channel IDs are long numbers (Discord: Developer Mode, then right-click → Copy ID).";
        }

        if (!string.IsNullOrWhiteSpace(input.UserDiscordId) && (!IsSnowflake(input.UserDiscordId) || string.IsNullOrWhiteSpace(input.UserName)))
        {
            return "Your Discord user ID is a long number, and agentd needs a name for you.";
        }

        return null;
    }

    private static bool IsSnowflake(string? value) => value?.Trim() is { Length: >= 15 and <= 22 } v && v.All(char.IsAsciiDigit);

    /// <summary>The users in agentd.json / the configuration, in order (<c>Users:0</c>, <c>Users:1</c>, …).</summary>
    private List<(string Name, string? DiscordId)> Users()
    {
        var users = new List<(string, string?)>();
        for (var i = 0; config.Read($"Users:{i}:Name") is { } name; i++)
        {
            users.Add((name, config.Read($"Users:{i}:Identities:Discord")));
        }

        return users;
    }

    /// <summary>Adds the Discord ID to the user with that name, or appends a new Admin.</summary>
    private void AddUser(Dictionary<string, string?> values, string name, string discordId)
    {
        var users = Users();
        var index = users.FindIndex(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            index = users.Count;
            values[$"Users:{index}:Name"] = name;
            values[$"Users:{index}:Roles:0"] = "Admin";
        }

        values[$"Users:{index}:Identities:Discord"] = discordId;
    }

    /// <summary>The steps the models page sets: the job cycle's, then !review and !chat (which run on Claude only).</summary>
    public static readonly IReadOnlyList<string> ModelSteps = [Jobs.JobSteps.Plan, Jobs.JobSteps.Implement, Jobs.JobSteps.Fix, Jobs.JobSteps.Handoff, Jobs.JobSteps.Review, Jobs.JobSteps.Chat];

    public ModelsStep GetModels() => new(
        [.. config.Children("Models:Profiles").Order(StringComparer.OrdinalIgnoreCase).Select(Profile)],
        [.. ModelSteps.Select(step => new StepView(step, config.Read($"Jobs:Steps:{step}:Model"), config.Read($"Jobs:Steps:{step}:Effort"), config.Read($"Jobs:Steps:{step}:Profile")))]);

    /// <summary>Adds or changes a provider (an Anthropic-compatible endpoint). The key is required the first time.</summary>
    public async Task<Result<SaveResult>> SaveProfileAsync(ProfileInput input, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name?.Trim().ToLowerInvariant() ?? string.Empty;
        if (name.Length is 0 or > 32 || !name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
        {
            return DomainError.Validation("A provider's name is 1–32 lowercase letters, digits or dashes, e.g. deepseek.");
        }

        if (!Uri.TryCreate(input.BaseUrl?.Trim(), UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
        {
            return DomainError.Validation("The base URL must be https (or http on this machine, for a gateway), e.g. https://api.deepseek.com/anthropic.");
        }

        var key = $"Models:Profiles:{name}:ApiKey";
        if (string.IsNullOrWhiteSpace(input.ApiKey) && !secrets.Status(key).Set)
        {
            return DomainError.Validation("Enter the provider's API key.");
        }

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [$"Models:Profiles:{name}:Kind"] = Jobs.ModelProfile.AnthropicCompatible,
            [$"Models:Profiles:{name}:BaseUrl"] = url.ToString().TrimEnd('/'),
            [$"Models:Profiles:{name}:Model"] = Blank(input.Model),
            [$"Models:Profiles:{name}:SmallModel"] = Blank(input.SmallModel),
        };
        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        var changes = values.Keys.Select(k => Change(k, "config", "set", by)).ToList();
        if (!string.IsNullOrWhiteSpace(input.ApiKey))
        {
            secrets.Store(key, input.ApiKey.Trim(), by);
            changes.Add(Change(key, "secret", "set", by));
        }

        await audit.RecordAsync(changes, cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>Removes a provider and its key; refused while a step uses it.</summary>
    public async Task<Result<SaveResult>> RemoveProfileAsync(string name, string by, CancellationToken cancellationToken)
    {
        var profile = name?.Trim().ToLowerInvariant() ?? string.Empty;
        if (GetModels().Steps.FirstOrDefault(s => string.Equals(s.Profile, profile, StringComparison.OrdinalIgnoreCase)) is { } user)
        {
            return DomainError.Conflict($"The {user.Step} step uses {profile}: pick another provider for it first.");
        }

        await config.SetAsync(new Dictionary<string, string?> { [$"Models:Profiles:{profile}"] = null }, cancellationToken).ConfigureAwait(false);
        var removed = secrets.Remove($"Models:Profiles:{profile}:ApiKey");
        await audit.RecordAsync([Change($"Models:Profiles:{profile}", "config", "removed", by), .. removed ? [Change($"Models:Profiles:{profile}:ApiKey", "secret", "removed", by)] : Array.Empty<SettingsChange>()], cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    /// <summary>A tiny prompt through the given provider (an empty key: the saved one). Nothing is saved.</summary>
    public async Task<StepCheck> TestProfileAsync(ProfileInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var name = input.Name?.Trim().ToLowerInvariant() ?? "profile";
        var apiKey = string.IsNullOrWhiteSpace(input.ApiKey) ? secrets.TryGet($"Models:Profiles:{name}:ApiKey") : input.ApiKey.Trim();
        if (!Uri.TryCreate(input.BaseUrl?.Trim(), UriKind.Absolute, out _) || apiKey is null)
        {
            return new StepCheck(false, "Enter the base URL and the API key first.", "copy them from the provider's Claude Code guide");
        }

        var profile = new Jobs.ModelProfile { BaseUrl = input.BaseUrl!.Trim(), Model = Blank(input.Model), SmallModel = Blank(input.SmallModel), ApiKey = apiKey };
        return await claude.TestProfileAsync(name, profile, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sets each step's model, effort and provider (empty values clear them, so the defaults apply).</summary>
    public async Task<Result<SaveResult>> SaveStepsAsync(IReadOnlyList<StepView> steps, string by, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(steps);
        var profiles = config.Children("Models:Profiles").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var s in steps)
        {
            var step = s.Step?.Trim().ToLowerInvariant() ?? string.Empty;
            if (!ModelSteps.Contains(step))
            {
                return DomainError.Validation($"`{s.Step}` isn't a step ({string.Join(", ", ModelSteps)}).");
            }

            if (Blank(s.Effort) is { } effort && !s_efforts.Contains(effort.ToLowerInvariant()))
            {
                return DomainError.Validation($"`{effort}` isn't an effort level ({string.Join(", ", s_efforts)}).");
            }

            if (Blank(s.Profile) is { } profile)
            {
                if (step is Jobs.JobSteps.Chat)
                {
                    return DomainError.Validation($"The {step} step runs on Claude for now: leave its provider empty.");
                }

                if (!profiles.Contains(profile))
                {
                    return DomainError.Validation($"There's no provider `{profile}`: add it first.");
                }
            }

            values[$"Jobs:Steps:{step}:Model"] = Blank(s.Model);
            values[$"Jobs:Steps:{step}:Effort"] = Blank(s.Effort)?.ToLowerInvariant();
            values[$"Jobs:Steps:{step}:Profile"] = Blank(s.Profile)?.ToLowerInvariant();
        }

        await config.SetAsync(values, cancellationToken).ConfigureAwait(false);
        await audit.RecordAsync([.. values.Keys.Select(k => Change(k, "config", "set", by))], cancellationToken).ConfigureAwait(false);
        return new SaveResult(RestartRequired: true);
    }

    private static readonly string[] s_efforts = ["low", "medium", "high", "xhigh", "max"];

    private ProfileView Profile(string name) => new(
        name, config.Read($"Models:Profiles:{name}:BaseUrl"), config.Read($"Models:Profiles:{name}:Model"), config.Read($"Models:Profiles:{name}:SmallModel"),
        secrets.Status($"Models:Profiles:{name}:ApiKey"));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>"https://dev.azure.com/myorg/", "https://myorg.visualstudio.com" or "myorg" → "myorg".</summary>
    public static string? OrganizationName(string? value)
    {
        var text = value?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var url))
        {
            return text.Contains('/', StringComparison.Ordinal) || text.Contains(' ', StringComparison.Ordinal) ? null : text;
        }

        if (url.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            return url.Host[..^".visualstudio.com".Length];
        }

        return string.Equals(url.Host, "dev.azure.com", StringComparison.OrdinalIgnoreCase) && url.Segments.Length >= 2
            ? Uri.UnescapeDataString(url.Segments[1].TrimEnd('/'))
            : null;
    }

    /// <summary>The organization, project (unless <paramref name="project"/> is false: an organization's own sign-in) and sign-in.</summary>
    private static Result<AzureDevOpsConnection> Validate(AzureDevOpsInput input, bool project = true)
    {
        if (OrganizationName(input.Organization) is not { } organization)
        {
            return DomainError.Validation("Enter the organization: its name or URL (https://dev.azure.com/<name>).");
        }

        if (project && string.IsNullOrWhiteSpace(input.Project))
        {
            return DomainError.Validation("Enter the project name.");
        }

        input = input with { Project = input.Project?.Trim() ?? string.Empty };

        switch (AuthOf(input.Auth))
        {
            case PatAuth:
                return new AzureDevOpsConnection(organization, input.Project.Trim(), true, null);
            case AzCliAuth:
                return new AzureDevOpsConnection(organization, input.Project.Trim(), false, null);
            case EntraAuth:
                var directory = string.IsNullOrWhiteSpace(input.TenantId) ? null : input.TenantId.Trim();
                if (directory is not null && !Guid.TryParse(directory, out _) && !IsDomain(directory))
                {
                    return DomainError.Validation("The tenant is a Directory (tenant) ID or a domain (contoso.onmicrosoft.com); leave it empty for the sign-in's own.");
                }

                return new AzureDevOpsConnection(organization, input.Project.Trim(), false, null, Entra: true, TenantId: directory);
            case ServicePrincipalAuth:
                var tenant = input.TenantId?.Trim() ?? string.Empty;
                var client = input.ClientId?.Trim() ?? string.Empty;
                if (!Guid.TryParse(tenant, out _) && !IsDomain(tenant))
                {
                    return DomainError.Validation("Enter the tenant: the Directory (tenant) ID from the app registration's Overview.");
                }

                if (!Guid.TryParse(client, out _))
                {
                    return DomainError.Validation("Enter the Application (client) ID from the app registration's Overview.");
                }

                return new AzureDevOpsConnection(organization, input.Project.Trim(), false, null, new ServicePrincipal(tenant, client, string.Empty));
            default:
                return DomainError.Validation("Auth is Pat, AzCli, Entra or ServicePrincipal.");
        }
    }

    private static string? AuthOf(string? value) =>
        new[] { PatAuth, AzCliAuth, ServicePrincipalAuth, EntraAuth }.FirstOrDefault(a => string.Equals(a, value?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>A tenant's domain, e.g. <c>contoso.onmicrosoft.com</c>: letters, digits, dots and hyphens.</summary>
    private static bool IsDomain(string value) =>
        value.Length is > 3 and <= 253 && value.Contains('.', StringComparison.Ordinal) && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-');

    private SettingsChange Change(string key, string kind, string action, string by) => new(key, kind, action, by, time.GetUtcNow());
}
