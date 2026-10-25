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
