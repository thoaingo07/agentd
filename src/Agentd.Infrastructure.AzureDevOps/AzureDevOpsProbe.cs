using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Setup;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.AzureDevOps;

/// <summary>
/// The setup step's Test: a one-off client for settings that may not be saved yet, running the daemon's own WIQL
/// query. Never follows redirects (a redirect means the credential was rejected).
/// </summary>
/// <param name="primary">The transport (tests); default: sockets without redirects.</param>
/// <param name="azCli">The <c>az login</c> credential (tests); default: the machine's az CLI.</param>
/// <param name="principal">Signs a service principal in (tests); default: Entra with its client secret.</param>
/// <param name="entra">The machine's own Entra sign-in (tests); default: DefaultAzureCredential without a browser.</param>
public sealed class AzureDevOpsProbe(Func<HttpMessageHandler>? primary = null, IAdoAuthProvider? azCli = null, Func<ServicePrincipal, IAdoAuthProvider>? principal = null,
    Func<string?, IAdoAuthProvider>? entra = null) : IAzureDevOpsProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public async Task<StepCheck> TestAsync(AzureDevOpsConnection connection, JobOptions jobs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(jobs);
        var options = new AzureDevOpsOptions { Organization = connection.Organization, Project = connection.Project };
        return await RunAsync(connection, async http =>
        {
            var waiting = await new AzureDevOpsWorkItemSource(http, Options.Create(options))
                .QueryTaggedAsync(new WorkItemScope(connection.Organization, connection.Project), jobs.Tag, jobs.ClaimTag, [.. jobs.States], cancellationToken).ConfigureAwait(false);
            return new StepCheck(true, $"Signed in to {connection.Organization}/{connection.Project}. {waiting.Count} work item(s) tagged '{jobs.Tag}' are waiting.");
        }, "check the organization and project names", cancellationToken).ConfigureAwait(false);
    }

    public async Task<StepCheck> TestSignInAsync(AzureDevOpsConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return await RunAsync(connection, async http =>
            new StepCheck(true, $"Signed in to {connection.Organization} as {await AdoConnection.WhoAsync(http, connection.Organization, cancellationToken).ConfigureAwait(false)}."),
            "check the organization's name", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Signs in as <paramref name="connection"/> says and runs <paramref name="check"/>; a refusal becomes what to fix.</summary>
    private async Task<StepCheck> RunAsync(AzureDevOpsConnection connection, Func<HttpClient, Task<StepCheck>> check, string names, CancellationToken cancellationToken)
    {
        var auth = connection switch
        {
            { UsePat: true, Pat: var pat } => new PatAuthProvider(() => pat, "the token"),
            { Principal: { } sp } => principal?.Invoke(sp) ?? AzCliAuthProvider.ForServicePrincipal(sp.TenantId, sp.ClientId, sp.ClientSecret),
            { Entra: true } => entra?.Invoke(connection.TenantId) ?? AzCliAuthProvider.ForEntra(connection.TenantId),
            _ => azCli ?? new AzCliAuthProvider(),
        };
        try
        {
            using var handler = new AdoAuthHandler(auth) { InnerHandler = primary?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false } };
            using var http = new HttpClient(handler) { BaseAddress = new AzureDevOpsOptions().BaseUrl, Timeout = Timeout };
            return await check(http).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AdoException or HttpRequestException or TaskCanceledException or Azure.Identity.CredentialUnavailableException or Azure.Identity.AuthenticationFailedException
                                   && !cancellationToken.IsCancellationRequested)
        {
            return new StepCheck(false, ex is TaskCanceledException ? "Azure DevOps didn't answer in time." : ex.Message, connection switch
            {
                { UsePat: true } => $"{names}, and that the token has Work Items (read & write), Code (read & write) and Build (read)",
                { Principal: not null } => "check the tenant, client id and secret (not the secret's id), that the organization is connected to this Entra tenant, " +
                    "and that the app is added to the organization (Users) with a Basic license and project access",
                { Entra: true } => "sign in to Azure as the user agentd runs as (Visual Studio, Azure PowerShell `Connect-AzAccount`, `az login` or `azd auth login`), " +
                    "or give an Azure VM a managed identity added to the organization; set the tenant if the sign-in knows several",
                _ => $"run `az login` on the server as the user agentd runs as, and {names}",
            });
        }
        finally
        {
            (auth as IDisposable)?.Dispose();
        }
    }
}
