using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Application.Setup;
using Agentd.Application.Tests.Fakes;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Tests.Setup;

[TestClass]
public sealed class ServiceHookSettingsTests
{
    private readonly Config _config = new();
    private readonly Secrets _secrets = new();
    private readonly Audit _audit = new();
    private readonly Hooks _hooks = new();
    private readonly FakeWorkItems _workItems = new();
    private readonly FakeRegistry _registry = new();
    private readonly PollWake _wake = new(TimeSpan.Zero);

    [TestMethod]
    public async Task Connect_saves_the_url_makes_a_secret_once_and_subscribes_each_project_to_its_events()
    {
        _registry.Repositories.Add(new Repository(RepositoryName.From("api"), "git@erm-azdo:v3/contoso/Shop/api", new AzureDevOpsRepo("contoso", "Shop", "api"), "main", null, []));

        var connected = await Settings().ConnectAsync(" https://agentd.example.com/ignored/path ", "tngo", default);

        Assert.AreEqual("https://agentd.example.com/hooks/azure-devops", _config.Values[ServiceHookSettings.UrlKey]);
        var secret = _secrets.Values[ServiceHookEvents.SecretKey];
        Assert.IsGreaterThanOrEqualTo(40, secret.Length);
        CollectionAssert.AreEqual(new[] { "AzureDevOps:WebhookUrl set", "AzureDevOps:WebhookSecret set" }, _audit.Changes.Select(c => $"{c.Key} {c.Action}").ToArray());
        CollectionAssert.AreEqual(
            new[] { "contoso/Shop 5", "ermsystem/Portal 8" },
            connected.Value!.Select(p => $"{p.Organization}/{p.Project} {p.Subscriptions}").ToArray(),
            "Shop has only a repository (PR events); Portal has sysmin and its work items (both)");
        Assert.IsTrue(_hooks.Calls.All(c => c.Url == "https://agentd.example.com/hooks/azure-devops" && c.Secret == secret));

        await Settings().ConnectAsync("https://agentd.example.com", "tngo", default);
        Assert.AreEqual(secret, _secrets.Values[ServiceHookEvents.SecretKey], "pressing Connect again keeps the secret");
        Assert.HasCount(2, _audit.Changes, "and records nothing new");
    }

    [TestMethod]
    public async Task A_project_that_fails_is_reported_and_the_others_still_connect()
    {
        _registry.Repositories.Add(new Repository(RepositoryName.From("api"), "git@erm-azdo:v3/contoso/Shop/api", new AzureDevOpsRepo("contoso", "Shop", "api"), "main", null, []));
        _hooks.Refuse = "contoso";

        var connected = await Settings().ConnectAsync("https://agentd.example.com", "tngo", default);

        Assert.AreEqual("Edit subscriptions is missing", connected.Value!.Single(p => p.Organization == "contoso").Error);
        Assert.AreEqual(8, connected.Value!.Single(p => p.Organization == "ermsystem").Subscriptions);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("http://agentd.example.com")]
    [DataRow("agentd.example.com")]
    [DataRow("https://user:pw@agentd.example.com")]
    [DataRow("https://agentd.example.com/?x=1")]
    public async Task Only_a_public_https_address_is_taken(string url)
    {
        var connected = await Settings().ConnectAsync(url, "tngo", default);

        StringAssert.Contains(connected.Error!.Message, "https");
        Assert.IsEmpty(_config.Values);
        Assert.IsEmpty(_secrets.Values);
        Assert.IsEmpty(_hooks.Calls);
    }

    [TestMethod]
    public void The_step_suggests_the_public_origin_behind_cloudflare_access_and_shows_the_last_hook()
    {
        _config.Values[ServiceHookSettings.AuthModeKey] = "CloudflareAccess";
        _config.Values[ServiceHookSettings.PublicOriginKey] = "https://agentd.example.com/";
        Assert.AreEqual("https://agentd.example.com/hooks/azure-devops", Settings().Get().SuggestedUrl);
        Assert.IsNull(Settings().Get().LastHookAt);

        _wake.Signal(PollTarget.WorkItems);
        Assert.IsNotNull(Settings().Get().LastHookAt);

        _config.Values[ServiceHookSettings.PublicOriginKey] = "http://127.0.0.1:7780";
        Assert.IsNull(Settings().Get().SuggestedUrl, "Azure DevOps can't reach a local address");
    }

    [TestMethod]
    [DataRow("Tailscale")]
    [DataRow("None")]
    public void A_tailnet_or_local_web_address_isnt_suggested(string mode)
    {
        _config.Values[ServiceHookSettings.AuthModeKey] = mode;
        _config.Values[ServiceHookSettings.PublicOriginKey] = "https://host.tail20ff.ts.net:18008";

        Assert.IsNull(Settings().Get().SuggestedUrl, "only the tailnet reaches it");
    }

    private ServiceHookSettings Settings() => new(_config, _secrets, _audit, _hooks, _workItems, _registry, _wake, TimeProvider.System);

    private sealed class Hooks : IServiceHookSubscriptions
    {
        public List<(WorkItemScope Project, string Url, string Secret, IReadOnlyList<string> Events)> Calls { get; } = [];

        public string? Refuse { get; set; }

        public Task<int> ReplaceAsync(WorkItemScope project, Uri url, string secret, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken)
        {
            if (project.Organization == Refuse)
            {
                throw new InvalidOperationException("Edit subscriptions is missing");
            }

            Calls.Add((project, url.AbsoluteUri, secret, eventTypes));
            return Task.FromResult(eventTypes.Count);
        }
    }

    private sealed class Config : IConfigWriter
    {
        public Dictionary<string, string?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Read(string key) => Values.GetValueOrDefault(key);

        public IReadOnlyList<string> Children(string section) => [];

        public Task SetAsync(IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken)
        {
            foreach (var (k, v) in values)
            {
                Values[k] = v;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class Secrets : ISecrets
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public SecretStatus Status(string key) => Values.ContainsKey(key) ? new SecretStatus(true) : SecretStatus.Missing;

        public string? TryGet(string key) => Values.GetValueOrDefault(key);

        public void Store(string key, string value, string by) => Values[key] = value;

        public bool Remove(string key) => Values.Remove(key);
    }

    private sealed class Audit : ISettingsAudit
    {
        public List<SettingsChange> Changes { get; } = [];

        public Task RecordAsync(IReadOnlyList<SettingsChange> changes, CancellationToken cancellationToken)
        {
            Changes.AddRange(changes);
            return Task.CompletedTask;
        }
    }
}
