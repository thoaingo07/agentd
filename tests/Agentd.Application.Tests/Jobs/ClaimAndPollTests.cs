using Agentd.Application.Jobs;
using Agentd.Domain.Jobs;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Jobs;

[TestClass]
public sealed class ClaimAndPollTests
{
    [TestMethod]
    public async Task Claim_queues_a_job_tags_and_comments_the_work_item()
    {
        var t = new TestContext();
        t.WorkItems.Add(1234);

        var result = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234)), CancellationToken.None);

        Assert.IsTrue(result.IsSuccess, result.Error?.ToString());
        var job = t.Jobs.Single();
        Assert.AreEqual(JobState.Queued, job.State);
        Assert.AreEqual("sysmin", job.Repository.Value);
        Assert.Contains(1234, t.WorkItems.Claimed);
        StringAssert.Contains(t.WorkItems.Comments.Single().Text, "agentd picked this up");
    }

    [TestMethod]
    public async Task Claim_refuses_a_second_active_job_for_the_same_work_item()
    {
        var t = new TestContext();
        t.WorkItems.Add(1234);
        await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234)), CancellationToken.None);

        var second = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234), Force: true), CancellationToken.None);

        Assert.AreEqual("conflict", second.Error?.Code);
    }

    [TestMethod]
    public async Task A_job_records_its_repositorys_organization_and_the_same_number_in_another_organization_gets_its_own()
    {
        var t = new TestContext();
        t.Registry.Repositories.Add(new(RepositoryName.From("shop"), "https://dev.azure.com/Contoso/Shop/_git/web", new AzureDevOpsRepo("Contoso", "Shop", "web"), "main", "repo:shop", []));
        t.WorkItems.Add(1234);
        t.WorkItems.OrganizationsOf[1234] = ["ermsystem", "contoso"];
        await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234)), CancellationToken.None);

        var other = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234), Force: true, Repository: RepositoryName.From("shop")), CancellationToken.None);

        Assert.IsTrue(other.IsSuccess, other.Error?.ToString());
        CollectionAssert.AreEquivalent(new[] { "ermsystem", "contoso" }, (await t.Jobs.ListByStateAsync([JobState.Queued], CancellationToken.None)).Select(j => j.WorkItemOrganization).ToList(), "lowercase, from each repository");
        Assert.AreEqual("shop", (await t.Jobs.FindActiveByWorkItemAsync("CONTOSO", WorkItemId.From(1234), CancellationToken.None))!.Repository.Value);
    }

    [TestMethod]
    public async Task Polling_claims_each_organizations_work_items_for_its_own_repositories_and_talks_to_it_there()
    {
        var t = new TestContext();
        t.Registry.Repositories.Add(new(RepositoryName.From("shop"), "https://dev.azure.com/contoso/Shop/_git/web", new AzureDevOpsRepo("contoso", "Shop", "web"), "main", null, ["Portal\\Platform"]));
        t.WorkItems.ScopeList.Add(new("contoso", "Shop"));
        t.WorkItems.Add(7);
        t.WorkItems.OrganizationsOf[7] = ["contoso"];

        var claimed = await new PollWorkItemsHandler(t.WorkItems, t.Claim(), t.Options).Handle(new PollWorkItems(), CancellationToken.None);

        Assert.AreEqual(1, claimed.Value);
        var job = t.Jobs.Single();
        Assert.AreEqual(("shop", "contoso"), (job.Repository.Value, job.WorkItemOrganization), "the same area path, but only contoso's repository can take it");
        Assert.IsTrue(t.WorkItems.Organizations.All(o => o == "contoso"), "read, claimed and commented in contoso");
    }

    [TestMethod]
    public async Task A_chosen_repository_in_another_organization_is_refused()
    {
        var t = new TestContext();
        t.WorkItems.Add(1234);

        var result = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234), Repository: RepositoryName.From("sysmin"), Organization: "contoso"), CancellationToken.None);

        Assert.AreEqual("validation", result.Error?.Code);
        StringAssert.Contains(result.Error!.Message, "is in the organization ermsystem, not contoso");
    }

    [TestMethod]
    public async Task Losing_the_claim_race_creates_no_job()
    {
        var t = new TestContext();
        t.WorkItems.Add(1234);
        t.WorkItems.LoseClaimRace = true;

        var result = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(1234)), CancellationToken.None);

        Assert.AreEqual("conflict", result.Error?.Code);
        Assert.IsEmpty(await t.Jobs.ListByStateAsync([JobState.Queued], CancellationToken.None));
    }

    [TestMethod]
    public async Task No_repository_match_comments_once_and_creates_no_job()
    {
        var t = new TestContext();
        t.WorkItems.Add(99, areaPath: "Other\\Team");

        var first = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(99)), CancellationToken.None);
        await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(99)), CancellationToken.None);

        Assert.AreEqual("not_found", first.Error?.Code);
        Assert.HasCount(1, t.WorkItems.Comments);
        StringAssert.Contains(t.WorkItems.Comments[0].Text, "no registered repository");
        Assert.IsEmpty(t.WorkItems.Claimed);
    }

    [TestMethod]
    public async Task An_unknown_repo_tag_is_named_with_how_to_add_it()
    {
        var t = new TestContext();
        t.WorkItems.Add(98, areaPath: "Other\\Team", tags: ["ai-workflow", "repo:portal-mobile-app"]);

        var claimed = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(98)), CancellationToken.None);

        StringAssert.Contains(claimed.Error!.Message, "tagged `repo:portal-mobile-app`, but agentd doesn't know that repository (registered: `sysmin`)");
        StringAssert.Contains(t.WorkItems.Comments.Single().Text, "!repo add <clone url> --name portal-mobile-app");
    }

    [TestMethod]
    public async Task Ambiguous_match_is_refused_with_a_comment()
    {
        var t = new TestContext();
        t.Registry.Repositories.Add(new Repository(RepositoryName.From("other"), "git@x:v3/ermsystem/p/other", new AzureDevOpsRepo("ermsystem", "p", "other"), "main", null, ["Portal\\Platform"]));
        t.WorkItems.Add(5);

        var result = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(5)), CancellationToken.None);

        Assert.AreEqual("validation", result.Error?.Code);
        StringAssert.Contains(t.WorkItems.Comments.Single().Text, "several repositories");
    }

    [TestMethod]
    public async Task Unknown_work_item_is_not_found()
    {
        var t = new TestContext();

        var result = await t.Claim().Handle(new ClaimWorkItem(WorkItemId.From(404)), CancellationToken.None);

        Assert.AreEqual("not_found", result.Error?.Code);
    }

    [TestMethod]
    public async Task Poll_claims_every_tagged_unclaimed_item()
    {
        var t = new TestContext();
        t.WorkItems.Add(1);
        t.WorkItems.Add(2);
        t.WorkItems.Add(3, areaPath: "Nowhere");   // no repo match → not claimed

        var claimed = await new PollWorkItemsHandler(t.WorkItems, t.Claim(), t.Options).Handle(new PollWorkItems(), CancellationToken.None);

        Assert.AreEqual(2, claimed.Value);
    }
}
