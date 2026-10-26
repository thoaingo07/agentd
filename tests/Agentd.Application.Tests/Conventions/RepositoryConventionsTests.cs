using Agentd.Application.Conventions;
using Agentd.Application.Jobs;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Conventions;

[TestClass]
public sealed class RepositoryConventionsTests
{
    private readonly TestContext _t = new();

    [TestMethod]
    public async Task A_job_is_told_the_rules_from_the_base_branch_with_the_folders_that_have_their_own()
    {
        _t.Worktrees.FileTexts["AGENTS.md"] = "# Rules\n- Use MSTest, never xUnit.\n";
        _t.Worktrees.Files.AddRange(["AGENTS.md", "src/Web/AGENTS.md", "src/Web/App.vue", "docs/agents.md"]);

        var request = await _t.RunningJobAsync();

        Assert.AreEqual(("develop", "AGENTS.md"), _t.Worktrees.Reads.Single(), "the target branch, not the job's branch");
        StringAssert.Contains(request.Prompt, "## The repository's rules (`AGENTS.md` on the target branch)");
        StringAssert.Contains(request.Prompt, "<repository-rules>\n# Rules\n- Use MSTest, never xUnit.\n</repository-rules>");
        StringAssert.Contains(request.Prompt, "agentd's instructions win");
        Assert.IsLessThan(request.Prompt.IndexOf("## How to work", StringComparison.Ordinal), request.Prompt.IndexOf("<repository-rules>", StringComparison.Ordinal), "the rules come before agentd's workflow");
        StringAssert.Contains(request.Prompt, "Folders with their own rules (read the closest one to each file you touch; it adds to these): `src/Web/AGENTS.md`.");
        CollectionAssert.AreEqual(new[] { "develop" }, _t.Worktrees.ListedAt, "the folders on the target branch too");
        Assert.DoesNotContain("<folder-rules", request.Prompt, "a job doesn't know yet which files it will touch");
    }

    [TestMethod]
    public async Task Without_a_root_file_the_folders_rules_are_still_pointed_to()
    {
        _t.Worktrees.Files.AddRange(["src/Web/AGENTS.md", "src/Web/App.vue"]);

        var request = await _t.RunningJobAsync();

        StringAssert.Contains(request.Prompt, "## The repository's rules (its folders' rule files on the target branch)");
        StringAssert.Contains(request.Prompt, "Folders with their own rules (read the closest one to each file you touch; it adds to these): `src/Web/AGENTS.md`.");
        Assert.DoesNotContain("<repository-rules>", request.Prompt);
    }

    [TestMethod]
    public async Task A_review_gets_the_rules_of_the_folders_above_the_changed_files_closest_first()
    {
        _t.Worktrees.FileTexts["AGENTS.md"] = "Root rules.";
        _t.Worktrees.FileTexts["src/AGENTS.md"] = "Source rules.";
        _t.Worktrees.FileTexts["src/Web/AGENTS.md"] = "Web rules.";
        _t.Worktrees.FileTexts["docs/AGENTS.md"] = "Docs rules.";
        _t.Worktrees.Files.AddRange(["AGENTS.md", "src/AGENTS.md", "src/Web/AGENTS.md", "docs/AGENTS.md", "src/Webhooks/AGENTS.md"]);

        var rules = await new RepositoryConventions(_t.Worktrees).ReadAsync(_t.Registry.Repositories[0], "b1", default, ["src/Web/App.vue", "src/Webhooks.cs"]);
        var prompt = RepositoryConventions.ForReview(rules);

        CollectionAssert.AreEqual(new[] { "src/Web/AGENTS.md", "src/AGENTS.md" }, rules!.Folders!.Select(f => f.File).ToList(), "closest first; not docs/, not src/Webhooks/");
        Assert.IsTrue(_t.Worktrees.Reads.All(r => r.Reference == "b1"), "the target's rules, never the change's");
        StringAssert.Contains(prompt, "<repository-rules>\nRoot rules.\n</repository-rules>");
        StringAssert.Contains(prompt, "<folder-rules file=\"src/Web/AGENTS.md\">\nWeb rules.\n</folder-rules>\n<folder-rules file=\"src/AGENTS.md\">");
        StringAssert.Contains(prompt, "Other folders with their own rules (read the closest one to each file you touch; it adds to these): `docs/AGENTS.md`, `src/Webhooks/AGENTS.md`.");
    }

    [TestMethod]
    public async Task A_folders_claude_md_counts_when_it_has_no_agents_md()
    {
        _t.Worktrees.FileTexts["src/AGENTS.md"] = "Source rules.";
        _t.Worktrees.FileTexts["src/CLAUDE.md"] = "@AGENTS.md";
        _t.Worktrees.FileTexts["src/Web/CLAUDE.md"] = "Web rules, for Claude.";
        _t.Worktrees.FileTexts["src/Api/CLAUDE.md"] = "@../../docs/api.md";
        _t.Worktrees.Files.AddRange(["src/AGENTS.md", "src/CLAUDE.md", "src/Web/CLAUDE.md", "src/Api/CLAUDE.md", "src/Web/claude.md.bak"]);

        var rules = await new RepositoryConventions(_t.Worktrees).ReadAsync(_t.Registry.Repositories[0], "b1", default, ["src/Web/App.vue", "src/Api/Program.cs"]);

        CollectionAssert.AreEqual(new[] { "src/AGENTS.md", "src/Api/CLAUDE.md", "src/Web/CLAUDE.md" }, rules!.Areas.ToList(), "AGENTS.md wins where a folder has both");
        CollectionAssert.AreEqual(new[] { "src/Web/CLAUDE.md", "src/AGENTS.md" }, rules.Folders!.Select(f => f.File).ToList(), "a CLAUDE.md that only imports has no text of its own");
        StringAssert.Contains(RepositoryConventions.ForReview(rules), "<folder-rules file=\"src/Web/CLAUDE.md\">\nWeb rules, for Claude.\n</folder-rules>");
    }

    [TestMethod]
    public async Task Folder_rules_stop_at_the_budget_and_the_rest_stay_pointers()
    {
        _t.Worktrees.FileTexts["a/b/AGENTS.md"] = new string('x', RepositoryConventions.MaxFolderBytes + 10);
        _t.Worktrees.FileTexts["a/AGENTS.md"] = "A rules.";
        _t.Worktrees.Files.AddRange(["a/AGENTS.md", "a/b/AGENTS.md"]);

        var rules = await new RepositoryConventions(_t.Worktrees).ReadAsync(_t.Registry.Repositories[0], "b1", default, ["a/b/c.cs"]);
        var prompt = RepositoryConventions.ForReview(rules);

        Assert.AreEqual(("a/b/AGENTS.md", true), (rules!.Folders!.Single().File, rules.Folders![0].Truncated));
        StringAssert.Contains(prompt, "(`a/b/AGENTS.md` is longer than this: read the rest yourself.)");
        StringAssert.Contains(prompt, "Other folders with their own rules (read the closest one to each file you touch; it adds to these): `a/AGENTS.md`.");
        Assert.DoesNotContain("<repository-rules>", prompt, "no root file");
    }

    [TestMethod]
    public async Task Without_AGENTS_md_the_CLAUDE_md_rules_are_used_and_with_neither_nothing_is_added()
    {
        _t.Worktrees.FileTexts["CLAUDE.md"] = "Run `npm test` before you finish.";
        var claude = await _t.RunningJobAsync(1);
        _t.Worktrees.FileTexts.Clear();
        var none = await _t.RunningJobAsync(2);

        StringAssert.Contains(claude.Prompt, "(`CLAUDE.md` on the target branch)");
        Assert.IsFalse(none.Prompt.Contains("repository-rules", StringComparison.Ordinal));
        Assert.AreEqual(TaskPromptBuilder.PlanFormat.Trim(), none.Prompt[none.Prompt.IndexOf("## The plan", StringComparison.Ordinal)..].Trim(), "the plan format still ends the prompt");
    }

    [TestMethod]
    public async Task A_CLAUDE_md_that_only_imports_has_no_rules_of_its_own_and_a_long_file_says_to_read_the_rest()
    {
        _t.Worktrees.FileTexts["CLAUDE.md"] = "@AGENTS.md\n";
        var imports = await new RepositoryConventions(_t.Worktrees).ReadAsync(_t.Registry.Repositories[0], "develop", default);
        _t.Worktrees.FileTexts["AGENTS.md"] = new string('x', RepositoryConventions.MaxBytes + 10);
        var full = await new RepositoryConventions(_t.Worktrees).ReadAsync(_t.Registry.Repositories[0], "develop", default);

        Assert.IsNull(imports);
        Assert.AreEqual((RepositoryConventions.MaxBytes, true), (full!.Text.Length, full.Truncated));
        StringAssert.Contains(RepositoryConventions.ForReview(full), "read the rest of `AGENTS.md` yourself");
        StringAssert.Contains(RepositoryConventions.ForReview(full), "counts as a finding (area conventions, severity blocker");
        Assert.AreEqual(string.Empty, RepositoryConventions.ForWork(null));
    }
}
