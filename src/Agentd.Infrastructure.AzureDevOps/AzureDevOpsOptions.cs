namespace Agentd.Infrastructure.AzureDevOps;

public enum AzureDevOpsAuth
{
    /// <summary>The machine's <c>az login</c> (AzureCliCredential).</summary>
    AzCli,

    /// <summary>A personal access token (secret <c>Agentd:AzureDevOps:Pat</c>).</summary>
    Pat,

    /// <summary>A Microsoft Entra service principal: <c>TenantId</c>, <c>ClientId</c> and the secret <c>Agentd:AzureDevOps:ClientSecret</c>.</summary>
    ServicePrincipal,

    /// <summary>
    /// Whatever Microsoft Entra sign-in the machine already has, without a browser: a service principal in the
    /// environment (<c>AZURE_CLIENT_ID</c>…), a managed identity (an Azure VM), Visual Studio, Azure PowerShell,
    /// <c>az login</c> or <c>azd</c> (DefaultAzureCredential). For a Windows machine without the az CLI. <c>TenantId</c>
    /// picks the directory when the sign-in knows several.
    /// </summary>
    Entra,
}

/// <summary>Configuration section <c>Agentd:AzureDevOps</c>. Work items are polled from <see cref="Organization"/>/<see cref="Project"/>.</summary>
public sealed class AzureDevOpsOptions
{
    public const string Section = "Agentd:AzureDevOps";

    /// <summary>Organization name (e.g. "ermsystem"); API calls go to https://dev.azure.com/{organization}/.</summary>
    public string Organization { get; set; } = "";

    public string Project { get; set; } = "";

    public AzureDevOpsAuth Auth { get; set; } = AzureDevOpsAuth.AzCli;

    /// <summary>PAT when <see cref="Auth"/> is <see cref="AzureDevOpsAuth.Pat"/>. From secrets/env only, never from a committed file.</summary>
    public string? Pat { get; set; }

    /// <summary>The service principal's directory (tenant) id or domain, when <see cref="Auth"/> is <see cref="AzureDevOpsAuth.ServicePrincipal"/>.</summary>
    public string? TenantId { get; set; }

    /// <summary>The service principal's application (client) id.</summary>
    public string? ClientId { get; set; }

    /// <summary>The service principal's client secret. From secrets/env only, never from a committed file.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// The password Azure DevOps service hooks send to <c>/hooks/azure-devops</c> (Basic auth), for every organization; unset:
    /// no hooks, polling only. From secrets/env only.
    /// </summary>
    public string? WebhookSecret { get; set; }

    public Uri BaseUrl { get; set; } = new("https://dev.azure.com/");

    /// <summary>
    /// Organizations that sign in their own way (another tenant's service principal, a PAT, …), by name, e.g.
    /// <c>Agentd:AzureDevOps:Organizations:contoso:ClientId</c>; the others use the settings above. Every call goes to one
    /// organization (its URL names it), so a repository's PRs, builds and git use its organization's sign-in.
    /// </summary>
    public Dictionary<string, AzureDevOpsSignIn> Organizations { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One organization's own sign-in (<see cref="AzureDevOpsOptions.Organizations"/>); secrets from secrets/env/Key Vault only.</summary>
public sealed class AzureDevOpsSignIn
{
    /// <summary>How it signs in; null: like the default settings (an entry only for its <see cref="Projects"/>).</summary>
    public AzureDevOpsAuth? Auth { get; set; }

    /// <summary>Its projects whose tagged work items agentd picks up (none: it only signs in, for its repositories' PRs).</summary>
    public List<string> Projects { get; set; } = [];

    public string? Pat { get; set; }

    public string? TenantId { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>The organization's reviewer account, if it has one: agentd reviews the PRs it's added to, as it.</summary>
    public ReviewerSignIn? Reviewer { get; set; }
}

/// <summary>
/// A reviewer account's sign-in (<see cref="AzureDevOpsSignIn.Reviewer"/>): a service principal (the default) or a dedicated
/// user's PAT. Secrets from secrets/env/Key Vault only.
/// </summary>
public sealed class ReviewerSignIn
{
    public AzureDevOpsAuth Auth { get; set; } = AzureDevOpsAuth.ServicePrincipal;

    public string? TenantId { get; set; }

    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    public string? Pat { get; set; }

    /// <summary>Whether anything is set (an empty section binds as an object too).</summary>
    public bool IsSet => !string.IsNullOrWhiteSpace(ClientId) || !string.IsNullOrWhiteSpace(Pat);
}
