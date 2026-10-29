using System.Net;
using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using Agentd.Infrastructure.AzureDevOps;
using Azure.Core;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.Tests.AzureDevOps;

[TestClass]
public sealed class PullRequestsAndAuthTests
{
    private static readonly Repository s_repo = Repository.From(RemoteUrl.Parse("git@erm-azdo:v3/ermsystem/Portal/sysmin").Value!, null, "develop", "repo:sysmin", []);
    private static readonly Uri s_remote = new("https://dev.azure.com/ermsystem/Portal/_git/sysmin");
    private const string PrPath = "/ermsystem/Portal/_apis/git/repositories/sysmin/pullrequests";

    [TestMethod]
    public async Task Create_sends_refs_title_and_work_item_link_and_returns_the_web_url()
    {
        var ado = new FakeAdo().On(HttpMethod.Post, PrPath, HttpStatusCode.Created, """{ "pullRequestId": 77 }""");

        var pr = await new AzureDevOpsPullRequests(ado.Client()).CreateAsync(
            s_repo, BranchName.From("ai/1234-fix"), "develop", "Fix login", new string('x', 5000), WorkItemId.From(1234), draft: true, default);

        Assert.AreEqual("https://dev.azure.com/ermsystem/Portal/_git/sysmin/pullrequest/77", pr.Url.ToString());
        var body = JsonNode.Parse(ado.Requests.Single().Body!)!;
        Assert.AreEqual("refs/heads/ai/1234-fix", body["sourceRefName"]!.GetValue<string>());
        Assert.AreEqual("refs/heads/develop", body["targetRefName"]!.GetValue<string>());
        Assert.AreEqual("1234", body["workItemRefs"]![0]!["id"]!.GetValue<string>());
        Assert.AreEqual(4000, body["description"]!.GetValue<string>().Length);
        Assert.IsTrue(body["isDraft"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task The_review_status_goes_on_the_reviewed_pushs_iteration_or_the_pr_when_that_push_is_gone()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Get, $"{PrPath}/3944/iterations", HttpStatusCode.OK, """{"value":[{"id":1,"sourceRefCommit":{"commitId":"h1"}},{"id":2,"sourceRefCommit":{"commitId":"h2"}}]}""")
            .On(HttpMethod.Post, $"{PrPath}/3944/statuses", HttpStatusCode.OK, "{}");
        var prs = new AzureDevOpsPullRequests(ado.Client());

        await prs.SetReviewStatusAsync(s_repo, 3944, "H1", PullRequestReviewState.Failed, "2 open finding(s)", default);
        await prs.SetReviewStatusAsync(s_repo, 3944, "gone", PullRequestReviewState.Succeeded, "No open findings", default);

        var posts = ado.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!).ToList();
        Assert.AreEqual(("failed", "2 open finding(s)", "agentd", "review", 1),
            (posts[0]["state"]!.GetValue<string>(), posts[0]["description"]!.GetValue<string>(), posts[0]["context"]!["genre"]!.GetValue<string>(), posts[0]["context"]!["name"]!.GetValue<string>(), posts[0]["iterationId"]!.GetValue<int>()));
        Assert.AreEqual("succeeded", posts[1]["state"]!.GetValue<string>());
        Assert.IsNull(posts[1]["iterationId"], "the PR's status when the reviewed push isn't an iteration");
    }

    [TestMethod]
    public async Task The_prs_a_reviewer_is_on_are_listed_across_the_organization_and_its_vote_is_set()
    {
        var reviewer = Guid.Parse("99999999-8888-7777-6666-555555555555");
        var ado = new FakeAdo()
            .On(HttpMethod.Get, "/ermsystem/_apis/git/pullrequests", HttpStatusCode.OK, """
                {"value":[{"pullRequestId":3944,"title":"Sync","isDraft":false,"lastMergeSourceCommit":{"commitId":"h1"},"repository":{"name":"sysmin","project":{"name":"Portal"}}},
                          {"pullRequestId":50,"title":"WIP","isDraft":true,"repository":{"name":"web","project":{"name":"Shop"}}}]}
                """)
            .On(HttpMethod.Put, $"{PrPath}/3944/reviewers/{reviewer}", HttpStatusCode.OK, "{}");
        var prs = new AzureDevOpsPullRequests(ado.Client());

        var requests = await prs.ListReviewRequestsAsync("ermsystem", reviewer, default);
        await prs.SetVoteAsync(s_repo, 3944, reviewer, PullRequestVote.WaitingForAuthor, default);

        Assert.AreEqual(new ReviewRequest("ermsystem", "Portal", "sysmin", 3944, "Sync", "h1", false), requests[0]);
        Assert.IsTrue(requests[1].IsDraft);
        StringAssert.Contains(ado.Requests[0].Url, $"searchCriteria.reviewerId={reviewer}&searchCriteria.status=active");
        Assert.AreEqual(-5, JsonNode.Parse(ado.Requests[1].Body!)!["vote"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task Publishing_a_draft_marks_it_ready_for_review()
    {
        var ado = new FakeAdo().On(HttpMethod.Patch, PrPath + "/77", HttpStatusCode.OK, """{ "pullRequestId": 77 }""");

        await new AzureDevOpsPullRequests(ado.Client()).PublishDraftAsync(s_repo, 77, default);

        StringAssert.Contains(ado.Requests.Single().Url, PrPath + "/77?api-version=");
        Assert.IsFalse(JsonNode.Parse(ado.Requests.Single().Body!)!["isDraft"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task Find_returns_the_active_pr_for_the_branch_or_null()
    {
        var found = new FakeAdo().On(HttpMethod.Get, PrPath, HttpStatusCode.OK, """{ "value": [ { "pullRequestId": 5 } ] }""");
        var none = new FakeAdo().On(HttpMethod.Get, PrPath, HttpStatusCode.OK, """{ "value": [] }""");

        Assert.AreEqual(5, (await new AzureDevOpsPullRequests(found.Client()).FindOpenAsync(s_repo, BranchName.From("ai/1-x"), default))!.Id);
        Assert.IsNull(await new AzureDevOpsPullRequests(none.Client()).FindOpenAsync(s_repo, BranchName.From("ai/1-x"), default));
        StringAssert.Contains(found.Requests.Single().Url, "searchCriteria.sourceRefName=refs%2Fheads%2Fai%2F1-x");
    }

    [TestMethod]
    public async Task Pat_is_sent_as_basic_auth_with_an_empty_user()
    {
        var auth = new PatAuthProvider(Options.Create(new AzureDevOpsOptions { Pat = "secret-pat" }));

        var header = await auth.GetAsync(false, default);

        Assert.AreEqual("Basic", header.Scheme);
        Assert.AreEqual(":secret-pat", System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(header.Parameter!)));
    }

    [TestMethod]
    public async Task Git_gets_agentds_own_sign_in_for_azure_devops_only()
    {
        using var provider = new AzCliAuthProvider(new CountingCredential());
        var pat = new PatAuthProvider(Options.Create(new AzureDevOpsOptions { Pat = "secret-pat" }));

        var bearer = (await new AdoGitCredentials(provider).GetAsync(s_remote, default)).Single();
        var basic = (await new AdoGitCredentials(pat).GetAsync(s_remote, default)).Single();
        var again = (await new AdoGitCredentials(provider).GetAsync(s_remote, default)).Single();

        Assert.AreEqual(("https://dev.azure.com/", "Authorization: Bearer token-1"), (bearer.UrlPrefix, bearer.Header));
        Assert.AreEqual("Authorization: Basic " + Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes(":secret-pat")), basic.Header);
        Assert.AreEqual(bearer.Header, again.Header, "the cached token, not a new sign-in per git command");
        Assert.DoesNotContain("token-1", bearer.ToString(), "never printed");
    }

    [TestMethod]
    public async Task A_401_refreshes_the_az_cli_token_once_and_retries()
    {
        var credential = new CountingCredential();
        using var provider = new AzCliAuthProvider(credential);
        var calls = 0;
        using var handler = new AdoAuthHandler(provider) { InnerHandler = new Responder(req => ++calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/") };

        using var response = await http.GetAsync(new Uri("ermsystem/_apis/projects", UriKind.Relative));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(2, credential.Calls, "initial token + forced refresh");
    }

    [TestMethod]
    public async Task Requests_carry_the_msa_passthrough_and_no_redirect_headers()
    {
        HttpRequestMessage? seen = null;
        using var provider = new AzCliAuthProvider(new CountingCredential());
        using var handler = new AdoAuthHandler(provider) { InnerHandler = new Responder(req => { seen = req; return HttpStatusCode.OK; }) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/") };

        using var _ = await http.GetAsync(new Uri("ermsystem/_apis/projects", UriKind.Relative));

        Assert.AreEqual("true", seen!.Headers.GetValues("X-VSS-ForceMsaPassThrough").Single());
        Assert.AreEqual("Suppress", seen.Headers.GetValues("X-TFS-FedAuthRedirect").Single());
        Assert.AreEqual("Bearer", seen.Headers.Authorization!.Scheme);
    }

    [TestMethod]
    public async Task An_entra_backed_organization_that_refuses_the_msa_header_is_retried_without_it_and_remembered()
    {
        var sent = new List<bool>();
        using var provider = new AzCliAuthProvider(new CountingCredential());
        using var handler = new AdoAuthHandler(provider)
        {
            InnerHandler = new Responder(req =>
            {
                var msa = req.Headers.Contains("X-VSS-ForceMsaPassThrough");
                sent.Add(msa);
                return msa ? HttpStatusCode.Unauthorized : HttpStatusCode.OK;
            }),
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/") };

        using var first = await http.GetAsync(new Uri("entra-org/_apis/projects", UriKind.Relative));
        using var second = await http.GetAsync(new Uri("entra-org/_apis/projects", UriKind.Relative));
        using var other = await http.GetAsync(new Uri("msa-org/_apis/projects", UriKind.Relative));

        Assert.AreEqual((HttpStatusCode.OK, HttpStatusCode.OK), (first.StatusCode, second.StatusCode));
        CollectionAssert.AreEqual(new[] { true, true, false, false, true, true, false }, sent, "header, refreshed, without; then without; another org starts with it");
    }

    [TestMethod]
    public async Task A_credential_refused_both_ways_stays_401_and_keeps_the_header()
    {
        var sent = new List<bool>();
        using var provider = new AzCliAuthProvider(new CountingCredential());
        using var handler = new AdoAuthHandler(provider) { InnerHandler = new Responder(req => { sent.Add(req.Headers.Contains("X-VSS-ForceMsaPassThrough")); return HttpStatusCode.Unauthorized; }) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://dev.azure.com/") };

        using var first = await http.GetAsync(new Uri("no-access-org/_apis/projects", UriKind.Relative));
        using var second = await http.GetAsync(new Uri("no-access-org/_apis/projects", UriKind.Relative));

        Assert.AreEqual(HttpStatusCode.Unauthorized, second.StatusCode);
        CollectionAssert.AreEqual(new[] { true, true, false, true, true, false }, sent);
    }

    [TestMethod]
    [DataRow("https://dev.azure.com/ermsystem/Portal/_apis/wit/wiql", "dev.azure.com/ermsystem")]
    [DataRow("https://ermsystem.visualstudio.com/_apis/projects", "ermsystem.visualstudio.com")]
    [DataRow("https://vssps.dev.azure.com/ermsystem/_apis/identities", "vssps.dev.azure.com/ermsystem")]
    public void The_organization_comes_from_the_url(string url, string organization) =>
        Assert.AreEqual(organization, AdoAuthHandler.Organization(new Uri(url)));

    private sealed class CountingCredential : TokenCredential
    {
        public int Calls { get; private set; }

        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new($"token-{++Calls}", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    private sealed class Responder(Func<HttpRequestMessage, HttpStatusCode> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status(request)));
    }
}
