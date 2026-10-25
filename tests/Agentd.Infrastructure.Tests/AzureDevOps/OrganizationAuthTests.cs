using System.Net;
using System.Net.Http.Headers;
using Agentd.Infrastructure.AzureDevOps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.Tests.AzureDevOps;

[TestClass]
public sealed class OrganizationAuthTests
{
    [TestMethod]
    public async Task A_call_to_an_organization_with_its_own_sign_in_uses_it_and_the_others_use_the_default()
    {
        var sent = new List<(string Url, string? Auth)>();
        using var handler = new AdoAuthHandler(Provider())
        {
            InnerHandler = new Responder(req => { sent.Add((req.RequestUri!.ToString(), req.Headers.Authorization?.ToString())); return HttpStatusCode.OK; }),
        };
        using var http = new HttpClient(handler);

        foreach (var url in new[]
        {
            "https://dev.azure.com/contoso/Shop/_apis/git/repositories/web/pullrequests/7",
            "https://almsearch.dev.azure.com/CONTOSO/Shop/_apis/search/wikisearchresults",
            "https://contoso.visualstudio.com/Shop/_apis/projects",
            "https://dev.azure.com/ermsystem/Portal/_apis/projects",
        })
        {
            using var response = await http.GetAsync(new Uri(url));
        }

        var contoso = PatAuthProvider.Header("contoso-pat").ToString();
        CollectionAssert.AreEqual(new[] { contoso, contoso, contoso, "Bearer default" }, sent.Select(s => s.Auth).ToList(), "the organization's own, whatever its case or host");
    }

    [TestMethod]
    public async Task Git_over_https_signs_in_as_the_remotes_organization()
    {
        var git = new AdoGitCredentials(Provider());

        var contoso = await git.GetAsync(new Uri("https://dev.azure.com/contoso/Shop/_git/web"), default);
        var other = await git.GetAsync(new Uri("https://dev.azure.com/ermsystem/Portal/_git/sysmin"), default);

        Assert.AreEqual($"Authorization: {PatAuthProvider.Header("contoso-pat")}", contoso.Single().Header);
        Assert.AreEqual("Authorization: Bearer default", other.Single().Header);
    }

    [TestMethod]
    public async Task An_organizations_incomplete_service_principal_says_which_settings_are_missing()
    {
        var options = new AzureDevOpsOptions();
        options.Organizations["fabrikam"] = new AzureDevOpsSignIn { Auth = AzureDevOpsAuth.ServicePrincipal, TenantId = "t" };
        var provider = new OrganizationAuthProvider(new Fixed("Bearer default"), Options.Create(options));

        var error = await Assert.ThrowsExactlyAsync<AdoException>(async () => await provider.GetAsync("fabrikam", false, default));

        StringAssert.Contains(error.Message, "Agentd:AzureDevOps:Organizations:fabrikam:TenantId, ClientId or the secret ClientSecret isn't set");
    }

    [TestMethod]
    public void Organizations_bind_from_configuration_and_match_whatever_the_case()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Agentd:AzureDevOps:Auth"] = "AzCli",
            ["Agentd:AzureDevOps:Organizations:Contoso:Auth"] = "ServicePrincipal",
            ["Agentd:AzureDevOps:Organizations:Contoso:TenantId"] = "tenant-b",
            ["Agentd:AzureDevOps:Organizations:Contoso:ClientId"] = "app-b",
            ["Agentd:AzureDevOps:Organizations:Contoso:ClientSecret"] = "s3cret",
        }).Build();
        var options = configuration.GetSection(AzureDevOpsOptions.Section).Get<AzureDevOpsOptions>()!;

        Assert.IsTrue(options.Organizations.TryGetValue("contoso", out var contoso));
        Assert.AreEqual((AzureDevOpsAuth.ServicePrincipal, "tenant-b", "app-b"), (contoso.Auth, contoso.TenantId, contoso.ClientId));
    }

    [TestMethod]
    public async Task Doctor_learns_who_a_sign_in_is_in_an_organization()
    {
        using var ado = new FakeAdo().On(HttpMethod.Get, "/contoso/_apis/connectionData", HttpStatusCode.OK, """{"authenticatedUser":{"providerDisplayName":"agentd-contoso"}}""");

        Assert.AreEqual("agentd-contoso", await AdoConnection.WhoAsync(ado.Client(), "contoso", default));
    }

    [TestMethod]
    public async Task Inside_the_reviewer_scope_calls_sign_in_as_the_reviewer_account_and_never_fall_back_to_agentds_own()
    {
        var options = new AzureDevOpsOptions();
        options.Organizations["ermsystem"] = new AzureDevOpsSignIn { Reviewer = new ReviewerSignIn { Auth = AzureDevOpsAuth.Pat, Pat = "reviewer-pat" } };
        var reviewer = new Application.AzureDevOps.AdoReviewer();
        var provider = new OrganizationAuthProvider(new Fixed("Bearer default"), Options.Create(options), reviewer);

        var outside = await provider.GetAsync("ermsystem", false, default);
        AuthenticationHeaderValue inside;
        AdoException none;
        using (reviewer.Begin())
        {
            inside = await provider.GetAsync("ErmSystem", false, default);
            none = await Assert.ThrowsExactlyAsync<AdoException>(async () => await provider.GetAsync("contoso", false, default));
        }

        Assert.AreEqual("Bearer default", outside.ToString(), "agentd's own outside the scope");
        Assert.AreEqual(PatAuthProvider.Header("reviewer-pat").ToString(), inside.ToString());
        StringAssert.Contains(none.Message, "contoso has no reviewer account");
        Assert.IsFalse(reviewer.Active, "the scope ends");
    }

    [TestMethod]
    public void The_organizations_with_a_reviewer_account_are_listed_and_an_empty_section_isnt_one()
    {
        var options = new AzureDevOpsOptions();
        options.Organizations["ErmSystem"] = new AzureDevOpsSignIn { Reviewer = new ReviewerSignIn { TenantId = "t", ClientId = "c" } };
        options.Organizations["contoso"] = new AzureDevOpsSignIn { Reviewer = new ReviewerSignIn() };
        options.Organizations["fabrikam"] = new AzureDevOpsSignIn();

        var accounts = new ReviewerAccounts(new NoHttp(), Options.Create(options), new Application.AzureDevOps.AdoReviewer());

        CollectionAssert.AreEqual(new[] { "ermsystem" }, accounts.Organizations.ToList());
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private static OrganizationAuthProvider Provider()
    {
        var options = new AzureDevOpsOptions();
        options.Organizations["contoso"] = new AzureDevOpsSignIn { Auth = AzureDevOpsAuth.Pat, Pat = "contoso-pat" };
        return new OrganizationAuthProvider(new Fixed("Bearer default"), Options.Create(options));
    }

    private sealed class Fixed(string header) : IAdoAuthProvider
    {
        public ValueTask<AuthenticationHeaderValue> GetAsync(bool forceRefresh, CancellationToken cancellationToken) =>
            ValueTask.FromResult(AuthenticationHeaderValue.Parse(header));
    }

    private sealed class Responder(Func<HttpRequestMessage, HttpStatusCode> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status(request)));
    }
}
