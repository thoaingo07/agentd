using System.Net;
using System.Text;
using Agentd.Application.Events;
using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Setup;
using Agentd.Bff.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Bff.Tests;

[TestClass]
public sealed class AzureDevOpsHookTests
{
    private const string Secret = "s3cret-for-hooks";

    [TestMethod]
    public async Task A_pull_request_hook_with_the_secret_wakes_the_review_monitor()
    {
        var wake = new PollWake(TimeSpan.Zero);
        await using var app = await StartAsync(wake, Secret);
        using var client = app.GetTestClient();

        using var response = await PostAsync(client, """{"eventType":"git.pullrequest.updated","resource":{"pullRequestId":4032}}""", Basic("agentd", Secret));

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.IsTrue(await Woken(wake, PollTarget.PullRequests), "the review monitor is woken");
        Assert.IsFalse(await Woken(wake, PollTarget.WorkItems), "the work item poll isn't");
    }

    [TestMethod]
    public async Task A_wrong_or_missing_secret_is_refused_and_wakes_nothing()
    {
        var wake = new PollWake(TimeSpan.Zero);
        await using var app = await StartAsync(wake, Secret);
        using var client = app.GetTestClient();

        using var wrong = await PostAsync(client, """{"eventType":"workitem.updated"}""", Basic("agentd", "guess"));
        using var none = await PostAsync(client, """{"eventType":"workitem.updated"}""", null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.IsFalse(await Woken(wake, PollTarget.WorkItems));
    }

    [TestMethod]
    public async Task Without_a_secret_there_are_no_hooks()
    {
        await using var app = await StartAsync(new PollWake(TimeSpan.Zero), secret: null);
        using var client = app.GetTestClient();

        using var response = await PostAsync(client, """{"eventType":"workitem.updated"}""", Basic("agentd", ""));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task A_secret_Settings_stored_works_without_a_restart()
    {
        var wake = new PollWake(TimeSpan.Zero);
        await using var app = await StartAsync(wake, secret: null, stored: Secret);
        using var client = app.GetTestClient();

        using var response = await PostAsync(client, """{"eventType":"workitem.updated"}""", Basic("agentd", Secret));

        Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        Assert.IsTrue(await Woken(wake, PollTarget.WorkItems));
    }

    [TestMethod]
    public async Task Big_bodies_are_refused()
    {
        await using var app = await StartAsync(new PollWake(TimeSpan.Zero), Secret);
        using var client = app.GetTestClient();

        using var response = await PostAsync(client, "{\"eventType\":\"" + new string('x', AzureDevOpsHookEndpoint.MaxBodyBytes) + "\"}", Basic("agentd", Secret));

        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [TestMethod]
    [DataRow("git.pullrequest.created", PollTarget.PullRequests)]
    [DataRow("ms.vss-code.git-pullrequest-comment-event", PollTarget.PullRequests)]
    [DataRow("build.complete", PollTarget.PullRequests)]
    [DataRow("workitem.commented", PollTarget.WorkItems)]
    public void Event_types_wake_their_poll(string eventType, PollTarget target) =>
        Assert.AreEqual(target, AzureDevOpsHookEndpoint.Target(eventType));

    [TestMethod]
    public void Other_events_and_garbage_wake_nothing()
    {
        Assert.IsNull(AzureDevOpsHookEndpoint.Target("git.push"));
        Assert.AreEqual(string.Empty, AzureDevOpsHookEndpoint.EventType("not json"u8));
        Assert.AreEqual(string.Empty, AzureDevOpsHookEndpoint.EventType("""{"eventType":1}"""u8));
    }

    [TestMethod]
    public void Only_the_password_counts()
    {
        Assert.IsTrue(AzureDevOpsHookEndpoint.Authorized(Basic("anyone", Secret), Secret));
        Assert.IsFalse(AzureDevOpsHookEndpoint.Authorized(Basic(Secret, "x"), Secret), "the user name isn't the secret");
        Assert.IsFalse(AzureDevOpsHookEndpoint.Authorized("Basic not-base64!", Secret));
        Assert.IsFalse(AzureDevOpsHookEndpoint.Authorized("Bearer " + Secret, Secret));
    }

    private sealed class StoredSecret(string value) : ISecrets
    {
        public SecretStatus Status(string key) => new(key == ServiceHookEvents.SecretKey);

        public string? TryGet(string key) => key == ServiceHookEvents.SecretKey ? value : null;

        public void Store(string key, string value, string by) => throw new NotSupportedException();

        public bool Remove(string key) => throw new NotSupportedException();
    }

    private static string Basic(string user, string password) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}"));

    private static async Task<bool> Woken(PollWake wake, PollTarget target)
    {
        var started = DateTime.UtcNow;
        await wake.WaitAsync(target, TimeSpan.FromMilliseconds(500), CancellationToken.None);
        return DateTime.UtcNow - started < TimeSpan.FromMilliseconds(400);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string json, string? authorization)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AzureDevOpsHookEndpoint.Path, UriKind.Relative))
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return await client.SendAsync(request);
    }

    private static async Task<WebApplication> StartAsync(PollWake wake, string? secret, string? stored = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { [AzureDevOpsHookEndpoint.SecretKey] = secret });
        builder.Services.AddBff();
        builder.Services.AddSingleton(wake);
        if (stored is not null)
        {
            builder.Services.AddSingleton<ISecrets>(new StoredSecret(stored));
        }

        builder.Services.AddSingleton<ILiveEvents>(new EventHub(NullLogger<EventHub>.Instance));
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapBff();
        await app.StartAsync();
        return app;
    }
}
