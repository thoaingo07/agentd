using Agentd.Application.Abstractions;
using Agentd.Application.Repositories;
using Agentd.Domain.Common;
using Agentd.Host.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Agentd.Host.Tests.Workers;

[TestClass]
public sealed class RepositoryConfigWatcherTests
{
    private string _home = null!;

    [TestInitialize]
    public void Init() => _home = Directory.CreateTempSubdirectory("agentd-repo-watch-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_home, recursive: true);

    [TestMethod]
    public async Task A_repository_added_to_agentd_json_is_seeded_without_a_restart()
    {
        Write("""{ "Repositories": { "Items": [ { "Url": "https://dev.azure.com/o/p/_git/a" } ] } }""", 0);
        var (watcher, seeds) = Watcher();
        watcher.Prime();

        Assert.IsFalse(await watcher.CheckAsync(default), "start-up already seeded this version");
        Write("""{ "Repositories": { "Items": [ { "Url": "https://dev.azure.com/o/p/_git/a" }, { "Url": "https://dev.azure.com/o/p/_git/b", "BaseBranch": "develop", "MatchTag": "repo:b" } ] } }""", 1);

        Assert.IsTrue(await watcher.CheckAsync(default));
        var seeded = seeds.Calls.Single();
        CollectionAssert.AreEqual(new[] { "https://dev.azure.com/o/p/_git/a", "https://dev.azure.com/o/p/_git/b" }, seeded.Select(s => s.Url).ToArray());
        Assert.AreEqual("develop", seeded[1].BaseBranch);
        Assert.IsFalse(await watcher.CheckAsync(default), "nothing changed since");
    }

    [TestMethod]
    public async Task An_unreadable_agentd_json_is_skipped_until_its_next_write()
    {
        Write("{}", 0);
        var (watcher, seeds) = Watcher();
        watcher.Prime();

        Write("""{ "Repositories": { "Items": [ """, 1);

        Assert.IsFalse(await watcher.CheckAsync(default));
        Assert.IsEmpty(seeds.Calls);
    }

    private void Write(string json, int minutes)
    {
        var file = new ConfigHome(_home).ConfigFile;
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, json);
        File.SetLastWriteTimeUtc(file, new DateTime(2026, 12, 5, 10, minutes, 0, DateTimeKind.Utc));
    }

    private (RepositoryConfigWatcher Watcher, RecordingSeed Seeds) Watcher()
    {
        var seeds = new RecordingSeed();
        var services = new ServiceCollection().AddSingleton<ICommandHandler<SeedRepositories, SeedResult>>(seeds).BuildServiceProvider();
        return (new RepositoryConfigWatcher(new ConfigHome(_home), services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RepositoryConfigWatcher>.Instance), seeds);
    }

    private sealed class RecordingSeed : ICommandHandler<SeedRepositories, SeedResult>
    {
        public List<IReadOnlyList<RepositorySeed>> Calls { get; } = [];

        public Task<Result<SeedResult>> Handle(SeedRepositories command, CancellationToken cancellationToken)
        {
            Calls.Add(command.Items!);
            return Task.FromResult(Result.Success(new SeedResult([], [])));
        }
    }
}
