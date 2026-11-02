using System.Net;
using System.Text.Json.Nodes;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;
using Agentd.Infrastructure.AzureDevOps;

namespace Agentd.Infrastructure.Tests.AzureDevOps;

[TestClass]
public sealed class PullRequestReviewTests
{
    private static readonly Repository s_repo = Repository.From(RemoteUrl.Parse("git@erm-azdo:v3/ermsystem/Portal/sysmin").Value!, null, "develop", "repo:sysmin", []);
    private const string PrPath = "/ermsystem/Portal/_apis/git/repositories/sysmin/pullrequests/3935";

    [TestMethod]
    [DataRow("active", PullRequestStatus.Active)]
    [DataRow("completed", PullRequestStatus.Completed)]
    [DataRow("abandoned", PullRequestStatus.Abandoned)]
    public async Task Status_maps_the_pr_state(string status, PullRequestStatus expected)
    {
        var ado = new FakeAdo().On(HttpMethod.Get, PrPath, HttpStatusCode.OK, $$"""{ "pullRequestId": 3935, "status": "{{status}}" }""");

        Assert.AreEqual(expected, await new AzureDevOpsPullRequests(ado.Client()).GetStatusAsync(s_repo, 3935, default));
    }

    [TestMethod]
    public async Task Active_prs_are_listed_newest_first_with_their_branches()
    {
        var ado = new FakeAdo().On(HttpMethod.Get, "/ermsystem/Portal/_apis/git/repositories/sysmin/pullrequests", HttpStatusCode.OK, """
            { "value": [
              { "pullRequestId": 3901, "title": "Older", "createdBy": { "displayName": "Ann" }, "sourceRefName": "refs/heads/feature/a",
                "targetRefName": "refs/heads/develop", "creationDate": "2026-10-01T10:00:00Z" },
              { "pullRequestId": 3944, "title": "Keyset chunks", "createdBy": { "displayName": "Bob" }, "sourceRefName": "refs/heads/feature/keyset",
                "targetRefName": "refs/heads/develop", "isDraft": true, "creationDate": "2026-10-09T10:00:00Z" }
            ] }
            """);

        var list = await new AzureDevOpsPullRequests(ado.Client()).ListActiveAsync(s_repo, 50, default);

        StringAssert.Contains(ado.Requests.Single().Url, "searchCriteria.status=active");
        StringAssert.Contains(ado.Requests.Single().Url, "$top=50");
        Assert.AreEqual((3944, "Keyset chunks", "Bob", "feature/keyset", "develop", true), (list[0].Id, list[0].Title, list[0].Author, list[0].SourceBranch, list[0].TargetBranch, list[0].IsDraft));
        Assert.AreEqual(3901, list[1].Id);
        StringAssert.EndsWith(list[0].Url.ToString(), "/_git/sysmin/pullrequest/3944");
    }

    [TestMethod]
    public async Task Comments_keep_human_text_and_skip_system_deleted_and_agentds_own()
    {
        var ado = new FakeAdo().On(HttpMethod.Get, PrPath + "/threads", HttpStatusCode.OK, """
            { "value": [
              { "id": 10, "status": "active", "threadContext": { "filePath": "/AGENTS.md", "rightFileStart": { "line": 42 } },
                "comments": [
                  { "id": 1, "commentType": "text", "content": "Please mention the 02:00 CronJob.", "author": { "displayName": "Reviewer", "uniqueName": "reviewer@example.com" }, "publishedDate": "2026-10-03T18:00:00Z" },
                  { "id": 2, "commentType": "text", "content": "🤖 agentd: Addressed in 7294aa4.", "author": { "displayName": "Thoai Ngo" }, "publishedDate": "2026-10-03T18:05:00Z" } ] },
              { "id": 11, "status": "fixed",
                "comments": [ { "id": 3, "commentType": "text", "content": "Typo in the title", "author": { "displayName": "Reviewer" }, "publishedDate": "2026-10-03T17:00:00Z" } ] },
              { "id": 12, "status": "active",
                "comments": [ { "id": 4, "commentType": "system", "content": "Policy status updated", "author": { "displayName": "System" } } ] },
              { "id": 13, "status": "active", "isDeleted": true,
                "comments": [ { "id": 5, "commentType": "text", "content": "gone", "author": { "displayName": "Reviewer" } } ] }
            ] }
            """);

        var comments = await new AzureDevOpsPullRequests(ado.Client()).ListCommentsAsync(s_repo, 3935, default);

        Assert.HasCount(2, comments);
        Assert.AreEqual((11, "Typo in the title", false), (comments[0].ThreadId, comments[0].Content, comments[0].IsOpen), "oldest first; a fixed thread is closed");
        var open = comments[1];
        Assert.AreEqual((10, 1, "Reviewer", "/AGENTS.md", (int?)42, true), (open.ThreadId, open.CommentId, open.Author, open.FilePath, open.Line, open.IsOpen));
        Assert.AreEqual("reviewer@example.com", open.AuthorUniqueName, "to tell people agentd knows");
    }

    [TestMethod]
    public async Task Replies_go_to_the_thread_with_the_agentd_marker()
    {
        var ado = new FakeAdo().On(HttpMethod.Post, PrPath + "/threads/10/comments", HttpStatusCode.OK, """{ "id": 3 }""");

        await new AzureDevOpsPullRequests(ado.Client()).ReplyAsync(s_repo, 3935, 10, "Addressed in 1a2b3c4.", default);

        var body = JsonNode.Parse(ado.Requests.Single().Body!)!;
        Assert.AreEqual("🤖 agentd: Addressed in 1a2b3c4.", body["content"]!.GetValue<string>());
        Assert.AreEqual(1, body["parentCommentId"]!.GetValue<int>());
    }

    [TestMethod]
    public async Task A_pr_is_read_with_its_branches_head_and_author_or_null_when_missing()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Get, PrPath, HttpStatusCode.OK, """
                { "pullRequestId": 3935, "title": "Health checks", "description": "Adds /health", "status": "active", "isDraft": true,
                  "createdBy": { "displayName": "Dev One" }, "sourceRefName": "refs/heads/feature/health", "targetRefName": "refs/heads/develop",
                  "lastMergeSourceCommit": { "commitId": "4c1e1a7b2d" }, "mergeStatus": "conflicts" }
                """)
            .On(HttpMethod.Get, "/ermsystem/Portal/_apis/git/repositories/sysmin/pullrequests/9", HttpStatusCode.NotFound, "{}")
            .On(HttpMethod.Get, PrPath + "/workitems", HttpStatusCode.OK, """{ "value": [ { "id": "5617" }, { "id": "5618" } ] }""");
        var prs = new AzureDevOpsPullRequests(ado.Client());

        var pr = (await prs.GetAsync(s_repo, 3935, default))!;

        Assert.AreEqual(("Health checks", "Dev One", "feature/health", "develop", "4c1e1a7b2d", true), (pr.Title, pr.Author, pr.SourceBranch, pr.TargetBranch, pr.SourceCommit, pr.IsDraft));
        StringAssert.EndsWith(pr.Url.ToString(), "/ermsystem/Portal/_git/sysmin/pullrequest/3935");
        CollectionAssert.AreEqual(new[] { 5617, 5618 }, pr.WorkItems!.ToArray(), "the linked work items");
        Assert.AreEqual("conflicts", pr.MergeStatus);
        Assert.IsNull(await prs.GetAsync(s_repo, 9, default));
    }

    [TestMethod]
    public async Task The_head_is_the_latest_push_even_when_conflicts_keep_the_merge_commit_behind()
    {
        // Azure DevOps stops recomputing the merge while a PR has conflicts: lastMergeSourceCommit stays at the old push.
        var ado = new FakeAdo()
            .On(HttpMethod.Get, PrPath, HttpStatusCode.OK, """
                { "pullRequestId": 3935, "title": "Release", "status": "active", "sourceRefName": "refs/heads/develop", "targetRefName": "refs/heads/master",
                  "lastMergeSourceCommit": { "commitId": "5909425b8" }, "mergeStatus": "conflicts" }
                """)
            .On(HttpMethod.Get, PrPath + "/iterations", HttpStatusCode.OK, """
                { "value": [ { "id": 14, "sourceRefCommit": { "commitId": "5909425b8" } }, { "id": 16, "sourceRefCommit": { "commitId": "2180b992" } },
                             { "id": 15, "sourceRefCommit": { "commitId": "205d1d76" } } ] }
                """)
            .On(HttpMethod.Get, PrPath + "/workitems", HttpStatusCode.OK, """{ "value": [] }""");

        Assert.AreEqual("2180b992", (await new AzureDevOpsPullRequests(ado.Client()).GetAsync(s_repo, 3935, default))!.SourceCommit);
    }

    [TestMethod]
    public async Task The_merge_source_commit_is_the_head_when_the_iterations_cant_be_read()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Get, PrPath, HttpStatusCode.OK, """
                { "pullRequestId": 3935, "title": "Health", "status": "active", "lastMergeSourceCommit": { "commitId": "4c1e1a7b2d" } }
                """)
            .On(HttpMethod.Get, PrPath + "/iterations", HttpStatusCode.Forbidden, "{}")
            .On(HttpMethod.Get, PrPath + "/workitems", HttpStatusCode.OK, """{ "value": [] }""");

        Assert.AreEqual("4c1e1a7b2d", (await new AzureDevOpsPullRequests(ado.Client()).GetAsync(s_repo, 3935, default))!.SourceCommit);
    }

    [TestMethod]
    public async Task A_new_thread_is_anchored_to_the_file_and_line_and_marked_as_agentds()
    {
        var ado = new FakeAdo().On(HttpMethod.Post, PrPath + "/threads", HttpStatusCode.OK, """{ "id": 77 }""");
        var prs = new AzureDevOpsPullRequests(ado.Client());

        Assert.AreEqual(77, await prs.CreateThreadAsync(s_repo, 3935, "Readiness never fails", "src/Api/Health.cs", 42, default));
        await prs.CreateThreadAsync(s_repo, 3935, "Summary", null, null, default);

        var anchored = JsonNode.Parse(ado.Requests[0].Body!)!;
        Assert.AreEqual("🤖 agentd: Readiness never fails", anchored["comments"]![0]!["content"]!.GetValue<string>());
        Assert.AreEqual("/src/Api/Health.cs", anchored["threadContext"]!["filePath"]!.GetValue<string>());
        Assert.AreEqual(42, anchored["threadContext"]!["rightFileStart"]!["line"]!.GetValue<int>());
        Assert.IsNull(JsonNode.Parse(ado.Requests[1].Body!)!["threadContext"], "a PR-wide comment");
    }

    [TestMethod]
    public async Task The_main_message_is_edited_in_place_and_a_thread_is_resolved()
    {
        var ado = new FakeAdo()
            .On(HttpMethod.Patch, PrPath + "/threads/103/comments/1", HttpStatusCode.OK, "{}")
            .On(HttpMethod.Patch, PrPath + "/threads/101", HttpStatusCode.OK, "{}");
        var prs = new AzureDevOpsPullRequests(ado.Client());

        await prs.UpdateThreadTextAsync(s_repo, 3935, 103, "**Review** · 1 finding(s): 0 open, 1 fixed", default);
        await prs.SetThreadStatusAsync(s_repo, 3935, 101, PullRequestThreadStatus.Fixed, default);

        Assert.AreEqual("🤖 agentd: **Review** · 1 finding(s): 0 open, 1 fixed", JsonNode.Parse(ado.Requests[0].Body!)!["content"]!.GetValue<string>(), "still marked as agentd's");
        Assert.AreEqual(2, JsonNode.Parse(ado.Requests[1].Body!)!["status"]!.GetValue<int>(), "fixed");
        StringAssert.Contains(ado.Requests[1].Url, "/threads/101?");
    }
}
