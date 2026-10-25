using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>Produces the Authorization header for Azure DevOps.</summary>
public interface IAdoAuthProvider
{
    ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken);

    /// <summary>The header for a call to <paramref name="organization"/>; the same for every organization unless a provider says otherwise.</summary>
    ValueTask<AuthenticationHeaderValue> GetAsync(string? organization, bool forceRefresh, CancellationToken cancellationToken) =>
        GetAsync(forceRefresh, cancellationToken);
}

/// <summary>
/// agentd's own sign-in, per organization: an organization in <see cref="AzureDevOpsOptions.Organizations"/> signs in its own
/// way (each provider built once, so its token is cached), any other one with <paramref name="fallback"/> (the Auth setting).
/// Inside an <see cref="Application.AzureDevOps.AdoReviewer"/> scope, the organization's reviewer account instead, and never
/// agentd's own: an organization without one fails.
/// </summary>
public sealed class OrganizationAuthProvider(IAdoAuthProvider fallback, IOptions<AzureDevOpsOptions> options, Application.AzureDevOps.AdoReviewer? reviewer = null) : IAdoAuthProvider
{
    private readonly ConcurrentDictionary<string, IAdoAuthProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IAdoAuthProvider> _reviewers = new(StringComparer.OrdinalIgnoreCase);

    public ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken) =>
        reviewer?.Active == true ? throw new AdoException("A call as the reviewer account must name its organization.") : fallback.GetAsync(forceRefresh, cancellationToken);

    public ValueTask<AuthenticationHeaderValue> GetAsync(string? organization, bool forceRefresh, CancellationToken cancellationToken) =>
        (reviewer?.Active == true ? ReviewerFor(organization) : For(organization)).GetAsync(forceRefresh, cancellationToken);

    /// <summary>The organization's reviewer account (<see cref="AzureDevOpsSignIn.Reviewer"/>); one that fails when it has none.</summary>
    public IAdoAuthProvider ReviewerFor(string? organization)
    {
        var name = organization?.Trim() ?? string.Empty;
        return name.Length > 0 && options.Value.Organizations.TryGetValue(name, out var own) && own.Reviewer is { IsSet: true } account
            ? _reviewers.GetOrAdd(name, n => Create(new AzureDevOpsSignIn { Auth = account.Auth, TenantId = account.TenantId, ClientId = account.ClientId, ClientSecret = account.ClientSecret, Pat = account.Pat },
                $"Agentd:AzureDevOps:Organizations:{n}:Reviewer"))
            : new MissingAuthProvider($"The organization {(name.Length > 0 ? name : "(none)")} has no reviewer account (Agentd:AzureDevOps:Organizations:{name}:Reviewer).");
    }

    /// <summary>The sign-in calls to <paramref name="organization"/> use.</summary>
    public IAdoAuthProvider For(string? organization) =>
        string.IsNullOrWhiteSpace(organization) || !options.Value.Organizations.TryGetValue(organization.Trim(), out var own) || own.Auth is null
            ? fallback
            : _providers.GetOrAdd(organization.Trim(), name => Create(own, $"Agentd:AzureDevOps:Organizations:{name}"));

    /// <summary>A provider for one sign-in; <paramref name="settings"/> names where its settings live, for the errors.</summary>
    internal static IAdoAuthProvider Create(AzureDevOpsSignIn signIn, string settings) => signIn.Auth switch
    {
        AzureDevOpsAuth.Pat => new PatAuthProvider(() => signIn.Pat, $"{settings}:Pat"),
        AzureDevOpsAuth.ServicePrincipal => AzCliAuthProvider.ForServicePrincipal(signIn.TenantId, signIn.ClientId, signIn.ClientSecret, settings),
        AzureDevOpsAuth.Entra => AzCliAuthProvider.ForEntra(signIn.TenantId),
        _ => new AzCliAuthProvider(),
    };
}

/// <summary>
/// A Microsoft Entra bearer token, cached until 5 minutes before expiry: the machine's <c>az login</c> by default, or
/// any <see cref="TokenCredential"/> (a service principal, <see cref="ForServicePrincipal"/>).
/// </summary>
public sealed class AzCliAuthProvider(TokenCredential credential) : IAdoAuthProvider, IDisposable
{
    /// <summary>The Azure DevOps resource (application) id.</summary>
    public const string Scope = "499b84ac-1321-427f-aa17-267ca6975798/.default";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private AccessToken? _token;

    public AzCliAuthProvider()
        : this(new AzureCliCredential())
    {
    }

    /// <summary>A service principal's client-secret sign-in; missing settings fail on first use with what to set.</summary>
    public static IAdoAuthProvider ForServicePrincipal(string? tenantId, string? clientId, string? clientSecret, string settings = "Agentd:AzureDevOps") =>
        string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret)
            ? new MissingAuthProvider($"Azure DevOps auth is 'ServicePrincipal' but {settings}:TenantId, ClientId or the secret ClientSecret isn't set.")
            : new AzCliAuthProvider(new ClientSecretCredential(tenantId.Trim(), clientId.Trim(), clientSecret.Trim()));

    /// <summary>
    /// The machine's own Microsoft Entra sign-in, never a browser prompt (agentd runs unattended): the environment, a
    /// managed identity, Visual Studio, Azure PowerShell, the az CLI or azd, in that order (DefaultAzureCredential).
    /// </summary>
    public static IAdoAuthProvider ForEntra(string? tenantId) =>
        new AzCliAuthProvider(new DefaultAzureCredential(new DefaultAzureCredentialOptions
        {
            ExcludeInteractiveBrowserCredential = true,
            TenantId = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim(),
        }));

    public async ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (forceRefresh || _token is not { } t || t.ExpiresOn <= DateTimeOffset.UtcNow.AddMinutes(5))
            {
                _token = await credential.GetTokenAsync(new TokenRequestContext([Scope]), cancellationToken).ConfigureAwait(false);
            }

            return new AuthenticationHeaderValue("Bearer", _token.Value.Token);
        }
        finally
        {
            _lock.Release();
        }
    }

    public void Dispose() => _lock.Dispose();
}

/// <summary>
/// agentd's own auth, except inside an <see cref="Application.AzureDevOps.AdoActor"/> scope: then the person's delegated
/// token (docs/architect/ado-user-delegation.md). A person's call never falls back to agentd once it's under way.
/// </summary>
public sealed class ActingAsAuthProvider(IAdoAuthProvider own, Application.AzureDevOps.AdoActor actor, Application.AzureDevOps.AdoUserTokens tokens,
    Application.AzureDevOps.AdoReviewer? reviewer = null) : IAdoAuthProvider
{
    public ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken) => GetAsync(null, forceRefresh, cancellationToken);

    public async ValueTask<AuthenticationHeaderValue> GetAsync(string? organization, bool forceRefresh, CancellationToken cancellationToken)
    {
        if (actor.Current is not { } person || reviewer?.Active == true)   // the reviewer account is never a person
        {
            return await own.GetAsync(organization, forceRefresh, cancellationToken).ConfigureAwait(false);
        }

        return await tokens.GetCredentialAsync(person, forceRefresh, cancellationToken).ConfigureAwait(false) switch
        {
            { IsPat: true, Token: var pat } => PatAuthProvider.Header(pat),
            { Token: var token } => new AuthenticationHeaderValue("Bearer", token),
            null => throw new AdoException("The person's Azure DevOps sign-in stopped working during this action; they need to reconnect (Settings → Your Azure DevOps).", 401),
        };
    }
}

/// <summary>Auth that isn't configured: every request fails with <paramref name="message"/>.</summary>
internal sealed class MissingAuthProvider(string message) : IAdoAuthProvider
{
    public ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken) => throw new AdoException(message);
}

/// <summary>Basic auth with a personal access token (empty user name); <paramref name="setting"/> names where it's configured.</summary>
public sealed class PatAuthProvider(Func<string?> pat, string setting) : IAdoAuthProvider
{
    public PatAuthProvider(IOptions<AzureDevOpsOptions> options)
        : this(() => options.Value.Pat, "Agentd:AzureDevOps:Pat")
    {
    }

    public ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var token = pat();
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new AdoException($"Azure DevOps auth is 'Pat' but no PAT is configured ({setting}).");
        }

        return ValueTask.FromResult(Header(token));
    }

    /// <summary>A PAT as Basic auth with an empty user name.</summary>
    internal static AuthenticationHeaderValue Header(string pat) => new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));
}

/// <summary>
/// Adds the Authorization header plus two Azure DevOps headers, and on 401 refreshes once and retries
/// (az CLI token rotation):
/// <list type="bullet">
/// <item><c>X-TFS-FedAuthRedirect: Suppress</c>: a rejected credential gets a 401 with a reason instead of a 302 to the sign-in page.</item>
/// <item><c>X-VSS-ForceMsaPassThrough: true</c>: lets a Microsoft-account (MSA) identity that signed in to Entra as a guest
/// (<c>live.com#…</c>) use its MSA identity in MSA-backed organizations. The Azure DevOps SDKs send the same header.
/// An organization connected to Entra ID refuses it (TF400813), so when the refreshed retry is still 401 the request is
/// tried once more with the header flipped, and what worked is remembered per organization.</item>
/// </list>
/// </summary>
public sealed class AdoAuthHandler(IAdoAuthProvider auth) : DelegatingHandler
{
    /// <summary>Whether each organization takes <c>X-VSS-ForceMsaPassThrough</c>: learned from responses, shared by every handler.</summary>
    private static readonly ConcurrentDictionary<string, bool> s_msaPassThrough = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var organization = Organization(request.RequestUri);
        var msa = s_msaPassThrough.GetValueOrDefault(organization, true);
        AddAdoHeaders(request, msa);
        request.Headers.Authorization = await auth.GetAsync(OrganizationName(request.RequestUri), forceRefresh: false, cancellationToken).ConfigureAwait(false);
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        using var retry = await CloneAsync(request).ConfigureAwait(false);
        AddAdoHeaders(retry, msa);
        retry.Headers.Authorization = await auth.GetAsync(OrganizationName(request.RequestUri), forceRefresh: true, cancellationToken).ConfigureAwait(false);
        response = await base.SendAsync(retry, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            return response;
        }

        response.Dispose();
        using var flipped = await CloneAsync(request).ConfigureAwait(false);
        AddAdoHeaders(flipped, !msa);
        flipped.Headers.Authorization = retry.Headers.Authorization;
        response = await base.SendAsync(flipped, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.Unauthorized)
        {
            s_msaPassThrough[organization] = !msa;
        }

        return response;
    }

    /// <summary>The organization a request goes to: <c>[vssps.]dev.azure.com/{org}</c>, or the host (<c>{org}.visualstudio.com</c>).</summary>
    internal static string Organization(Uri? uri) =>
        uri is null ? string.Empty
        : uri.Host.EndsWith("dev.azure.com", StringComparison.OrdinalIgnoreCase) ? uri.Host + "/" + uri.Segments.ElementAtOrDefault(1)?.Trim('/')
        : uri.Host;

    /// <summary>
    /// The organization's name: the first path segment on <c>dev.azure.com</c> and its subdomains (<c>vssps.</c>, <c>almsearch.</c>),
    /// or the first label of <c>{org}.visualstudio.com</c>; null for anything else.
    /// </summary>
    internal static string? OrganizationName(Uri? uri) =>
        uri is null ? null
        : uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".dev.azure.com", StringComparison.OrdinalIgnoreCase)
            ? uri.Segments.ElementAtOrDefault(1)?.Trim('/') is { Length: > 0 } org ? Uri.UnescapeDataString(org) : null
        : uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase) ? uri.Host[..uri.Host.IndexOf('.', StringComparison.Ordinal)]
        : null;

    private static void AddAdoHeaders(HttpRequestMessage request, bool msaPassThrough)
    {
        // Set, not append: a value repeated by another handler ("true, true") is not recognized.
        request.Headers.Remove("X-TFS-FedAuthRedirect");
        request.Headers.Remove("X-VSS-ForceMsaPassThrough");
        request.Headers.TryAddWithoutValidation("X-TFS-FedAuthRedirect", "Suppress");
        if (msaPassThrough)
        {
            request.Headers.TryAddWithoutValidation("X-VSS-ForceMsaPassThrough", "true");
        }

        if (!request.Headers.Accept.Any(a => a.MediaType == "application/json"))
        {
            request.Headers.Accept.ParseAdd("application/json");
        }
    }

    private static async Task<HttpRequestMessage> CloneAsync(HttpRequestMessage request)
    {
        var clone = new HttpRequestMessage(request.Method, request.RequestUri);
        if (request.Content is not null)
        {
            var body = await request.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            clone.Content = new ByteArrayContent(body);
            foreach (var header in request.Content.Headers)
            {
                clone.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        return clone;
    }
}
