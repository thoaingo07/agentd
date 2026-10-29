using System.Net;
using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using Agentd.Infrastructure.AzureDevOps;

namespace Agentd.Infrastructure.Tests.AzureDevOps;

[TestClass]
public sealed class ServiceHooksTests
{
    private const string ProjectId = "11111111-2222-3333-4444-555555555555";
    private static readonly Uri s_url = new("https://agentd.example.com/hooks/azure-devops");

    [TestMethod]
    public async Task Replace_removes_only_agentds_old_subscriptions_in_the_project_then_makes_one_per_event()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Get, "/ermsystem/_apis/projects/Portal", HttpStatusCode.OK, $$"""{"id":"{{ProjectId}}"}""")
            .On(HttpMethod.Get, "/ermsystem/_apis/hooks/subscriptions", HttpStatusCode.OK, $$$"""
                {"value":[
                  {"id":"mine","publisherInputs":{"projectId":"{{{ProjectId}}}"},"consumerInputs":{"url":"https://agentd.example.com/hooks/azure-devops","basicAuthUsername":"agentd"}},
                  {"id":"mine-old-address","publisherInputs":{"projectId":"{{{ProjectId}}}"},"consumerInputs":{"url":"https://host.tail20ff.ts.net:18008/hooks/azure-devops","basicAuthUsername":"agentd"}},
                  {"id":"same-path-not-agentd","publisherInputs":{"projectId":"{{{ProjectId}}}"},"consumerInputs":{"url":"https://api.example.com/hooks/azure-devops"}},
                  {"id":"other-url","publisherInputs":{"projectId":"{{{ProjectId}}}"},"consumerInputs":{"url":"https://teams.example.com/hook","basicAuthUsername":"agentd"}},
                  {"id":"other-project","publisherInputs":{"projectId":"99999999-0000-0000-0000-000000000000"},"consumerInputs":{"url":"https://agentd.example.com/hooks/azure-devops","basicAuthUsername":"agentd"}}
                ]}
                """)
            .On(HttpMethod.Delete, "/ermsystem/_apis/hooks/subscriptions/", HttpStatusCode.NoContent)
            .On(HttpMethod.Post, "/ermsystem/_apis/hooks/subscriptions", HttpStatusCode.OK, """{"id":"new"}""");

        var made = await new AzureDevOpsServiceHooks(ado.Client()).ReplaceAsync(new WorkItemScope("ermsystem", "Portal"), s_url, "the-secret", ServiceHookEvents.WorkItems, default);

        Assert.AreEqual(3, made);
        CollectionAssert.AreEqual(new[] { "/ermsystem/_apis/hooks/subscriptions/mine?api-version=7.1", "/ermsystem/_apis/hooks/subscriptions/mine-old-address?api-version=7.1" },
            ado.Requests.Where(r => r.Method == HttpMethod.Delete).Select(r => r.Url).ToArray());
        var created = ado.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => JsonNode.Parse(r.Body!)!).ToList();
        CollectionAssert.AreEqual(ServiceHookEvents.WorkItems.ToArray(), created.Select(c => c["eventType"]!.GetValue<string>()).ToArray());
        var first = created[0];
        Assert.AreEqual(("webHooks", "httpRequest", ProjectId), (first["consumerId"]!.GetValue<string>(), first["consumerActionId"]!.GetValue<string>(), first["publisherInputs"]!["projectId"]!.GetValue<string>()));
        Assert.AreEqual((s_url.AbsoluteUri, "the-secret"), (first["consumerInputs"]!["url"]!.GetValue<string>(), first["consumerInputs"]!["basicAuthPassword"]!.GetValue<string>()));
    }

    [TestMethod]
    public async Task A_missing_project_says_so_and_changes_nothing()
    {
        var ado = new FakeAdo();

        var ex = await Assert.ThrowsAsync<AdoException>(() => new AzureDevOpsServiceHooks(ado.Client()).ReplaceAsync(new WorkItemScope("ermsystem", "Nope"), s_url, "s", ServiceHookEvents.WorkItems, default));

        StringAssert.Contains(ex.Message, "no project Nope");
        Assert.IsFalse(ado.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task A_refused_subscription_fails_the_project()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Get, "/ermsystem/_apis/projects/Portal", HttpStatusCode.OK, $$"""{"id":"{{ProjectId}}"}""")
            .On(HttpMethod.Get, "/ermsystem/_apis/hooks/subscriptions", HttpStatusCode.OK, """{"value":[]}""")
            .On(HttpMethod.Post, "/ermsystem/_apis/hooks/subscriptions", HttpStatusCode.Forbidden, """{"message":"TF400813: no Edit subscriptions permission"}""");

        var ex = await Assert.ThrowsAsync<AdoException>(() => new AzureDevOpsServiceHooks(ado.Client()).ReplaceAsync(new WorkItemScope("ermsystem", "Portal"), s_url, "s", ServiceHookEvents.WorkItems, default));

        StringAssert.Contains(ex.Message, "Edit subscriptions");
    }
}
