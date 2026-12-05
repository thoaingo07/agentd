namespace Agentd.Application.Setup;

/// <summary><c>agentd.json</c>: keys relative to the <c>Agentd</c> section (e.g. <c>AzureDevOps:Project</c>).</summary>
public interface IConfigWriter
{
    /// <summary>The value in <c>agentd.json</c>, else the running configuration's.</summary>
    string? Read(string key);

    /// <summary>The names under <paramref name="section"/> (e.g. the profiles under <c>Models:Profiles</c>): agentd.json's when it has the section, else the running configuration's.</summary>
    IReadOnlyList<string> Children(string section);

    /// <summary>Sets (or, for null, removes) the keys in one atomic write.</summary>
    Task SetAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken);

    /// <summary>What supplies <paramref name="key"/> over agentd.json (e.g. "Key Vault (my-vault.vault.azure.net)"), or null: saving it then changes nothing.</summary>
    string? OverriddenBy(string key) => null;

    /// <summary>
    /// What supplies <paramref name="key"/> under agentd.json (e.g. "appsettings.Development.json"), or null. agentd.json
    /// overrides it key by key, list items by index, but can't take it away: a key agentd.json leaves out still has that value.
    /// </summary>
    string? SetBelow(string key) => null;
}

/// <summary>
/// A secret's metadata: whether it's set, when and by whom. Never the value. <see cref="OverriddenBy"/> names what supplies
/// it over the secret store (Key Vault, an environment variable): storing one here then changes nothing.
/// </summary>
public sealed record SecretStatus(bool Set, DateTimeOffset? UpdatedAt = null, string? UpdatedBy = null, string? OverriddenBy = null)
{
    public static SecretStatus Missing { get; } = new(false);
}

/// <summary>The encrypted secret store. Values are only read server-side (to test a connection), never returned.</summary>
public interface ISecrets
{
    SecretStatus Status(string key);

    string? TryGet(string key);

    void Store(string key, string value, string by);

    bool Remove(string key);
}

/// <summary>One audited change: which key, by whom, when. Never the value.</summary>
public sealed record SettingsChange(string Key, string Kind, string Action, string By, DateTimeOffset At);

/// <summary>The <c>settings.changed</c> trail. It works before the database exists (setup configures it).</summary>
public interface ISettingsAudit
{
    Task RecordAsync(IReadOnlyList<SettingsChange> changes, CancellationToken cancellationToken);
}

/// <summary>A step's "Test" result, with a one-line fix when it failed.</summary>
public sealed record StepCheck(bool Ok, string Message, string? Fix = null);

public interface IDatabaseProbe
{
    /// <summary>Why <paramref name="connectionString"/> isn't a PostgreSQL connection string, or null.</summary>
    string? Problem(string connectionString);

    /// <summary>Connects, then reports the schema: missing, out of date, or current.</summary>
    Task<StepCheck> TestAsync(string connectionString, CancellationToken cancellationToken);

    Task<StepCheck> MigrateAsync(string connectionString, CancellationToken cancellationToken);
}

/// <param name="Organization">The organization name (e.g. <c>myorg</c>).</param>
/// <param name="Project">The project name.</param>
/// <param name="UsePat">A personal access token; otherwise the server's <c>az login</c>.</param>
/// <param name="Pat">The token, when <paramref name="UsePat"/>.</param>
/// <param name="Principal">A Microsoft Entra service principal instead of a PAT or <c>az login</c>.</param>
/// <param name="Entra">The machine's own Entra sign-in (Visual Studio, Azure PowerShell, a managed identity, az, …) instead of <c>az login</c> only.</param>
/// <param name="TenantId">The directory for <paramref name="Entra"/>, when the sign-in knows several.</param>
public sealed record AzureDevOpsConnection(string Organization, string Project, bool UsePat, string? Pat, ServicePrincipal? Principal = null, bool Entra = false, string? TenantId = null);

/// <summary>A Microsoft Entra app registration that signs in to Azure DevOps with a client secret.</summary>
/// <param name="TenantId">The directory (tenant) id, or its domain (<c>contoso.onmicrosoft.com</c>).</param>
/// <param name="ClientId">The application (client) id.</param>
/// <param name="ClientSecret">The client secret's value.</param>
public sealed record ServicePrincipal(string TenantId, string ClientId, string ClientSecret)
{
    /// <summary>Never print the secret (records print every property).</summary>
    public override string ToString() => $"ServicePrincipal {{ TenantId = {TenantId}, ClientId = {ClientId} }}";
}

public interface IAzureDevOpsProbe
{
    /// <summary>The daemon's own WIQL query (work items tagged and waiting, per <paramref name="jobs"/>).</summary>
    Task<StepCheck> TestAsync(AzureDevOpsConnection connection, Jobs.JobOptions jobs, CancellationToken cancellationToken);

    /// <summary>Signs in to the organization alone (no project): who Azure DevOps says the sign-in is there.</summary>
    Task<StepCheck> TestSignInAsync(AzureDevOpsConnection connection, CancellationToken cancellationToken) =>
        Task.FromResult(new StepCheck(false, "This probe can't test an organization's sign-in.", null));
}

/// <summary>agentd's own SSH key for git: the public half and its SHA256 fingerprint (the private key never leaves the server).</summary>
public sealed record GitKeyInfo(string Path, string PublicKey, string Fingerprint);

public interface IGitKey
{
    /// <summary>The key, or null when agentd has none yet (git then uses the user's own ~/.ssh setup).</summary>
    GitKeyInfo? Read();

    /// <summary>Creates an ed25519 key without a passphrase (the daemon runs unattended). Never overwrites one.</summary>
    Task<GitKeyInfo> GenerateAsync(string comment, CancellationToken cancellationToken);

    /// <summary><c>git ls-remote</c> against <paramref name="url"/> with agentd's key.</summary>
    Task<StepCheck> TestAsync(string url, CancellationToken cancellationToken);
}

/// <summary>Claude Code on this server: installed (and which version), and whether a subscription is logged in.</summary>
public sealed record ClaudeLogin(bool Installed, string? Version, bool LoggedIn, string? Method, string? Plan);

public interface IClaudeProbe
{
    /// <summary><c>claude --version</c> and <c>claude auth status</c> (the server's own login, not a token).</summary>
    Task<ClaudeLogin> StatusAsync(CancellationToken cancellationToken);

    /// <summary>
    /// A tiny real prompt in exactly the environment agents get, with <paramref name="token"/> (a <c>claude setup-token</c>
    /// token) or, when it's null, the server's own login.
    /// </summary>
    Task<StepCheck> TestAsync(string? token, CancellationToken cancellationToken);

    /// <summary>The same tiny prompt through another provider's profile (<see cref="Jobs.ModelProfile"/>), never the Claude subscription.</summary>
    Task<StepCheck> TestProfileAsync(string name, Jobs.ModelProfile profile, CancellationToken cancellationToken);
}

/// <summary>A Discord bot and the channel agentd works in.</summary>
public sealed record ChatConnection(string BotToken, string GuildId, string ChannelId);

public interface IChatProbe
{
    /// <summary>Checks the token and that the channel is in that server, then posts a short test message there.</summary>
    Task<StepCheck> TestAsync(ChatConnection connection, CancellationToken cancellationToken);
}

/// <summary>The one-time setup link (the token behind <c>/setup?token=…</c>).</summary>
public interface ISetupLink
{
    /// <summary>Kills the link for good: setup is complete.</summary>
    void Revoke();
}

/// <summary>The settings document as saved: <c>agentd.json</c>'s shape (the <c>Agentd</c> section's keys), and its version.</summary>
public sealed record StoredConfig(string Json, long Version, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>One secret as stored: encrypted by the daemon before it reaches the database.</summary>
public sealed record StoredSecret(string Key, string ProtectedValue, DateTimeOffset UpdatedAt, string UpdatedBy);

/// <summary>
/// agentd's configuration in the database (docs/architect/deployment.md §2a): the settings document, the encrypted
/// secrets and the Data Protection key ring. Each change notifies <c>agentd_config</c>.
/// </summary>
public interface IConfigDatabase
{
    /// <summary>The settings, or null before anything was saved.</summary>
    Task<StoredConfig?> GetAsync(CancellationToken cancellationToken);

    /// <summary>Saves <paramref name="json"/> if the stored version is still <paramref name="expectedVersion"/> (0: none yet); the new version, or null when another writer saved first.</summary>
    Task<long?> SaveAsync(string json, long expectedVersion, string by, CancellationToken cancellationToken);

    Task<IReadOnlyList<StoredSecret>> SecretsAsync(CancellationToken cancellationToken);

    Task SetSecretAsync(string key, string protectedValue, string by, CancellationToken cancellationToken);

    Task<bool> RemoveSecretAsync(string key, CancellationToken cancellationToken);

    /// <summary>The Data Protection key ring's elements (XML, as stored).</summary>
    IReadOnlyList<(string FriendlyName, string Xml)> DataProtectionKeys();

    void AddDataProtectionKey(string friendlyName, string xml);
}
