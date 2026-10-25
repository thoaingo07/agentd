using Agentd.Application.Reviews;
using TestContext = Agentd.Application.Tests.Fakes.TestContext;

namespace Agentd.Application.Tests.Reviews;

[TestClass]
public sealed class ReviewRubricTests
{
    private readonly TestContext _t = new();

    [TestMethod]
    public async Task A_repositorys_review_rules_are_read_at_the_target_general_first_and_none_add_nothing()
    {
        var repo = _t.Registry.Repositories[0];
        var none = await ReviewRubric.ForReviewAsync(_t.Worktrees, repo, "develop", default);
        _t.Worktrees.FileTexts[".agentd/reviewers/performance.md"] = "Lists over 1000 rows must page.\n";
        _t.Worktrees.FileTexts[".agentd/reviewers/general.md"] = "  Public endpoints are versioned.  ";
        _t.Worktrees.FileTexts[".agentd/reviewers/style.md"] = "not an area";

        var text = await ReviewRubric.ForReviewAsync(_t.Worktrees, repo, "d9", default);

        Assert.AreEqual(string.Empty, none);
        StringAssert.Contains(text, "## The repository's review rules (`.agentd/reviewers/` on the target branch)");
        var general = text.IndexOf("<reviewer-rules file=\".agentd/reviewers/general.md\">\nPublic endpoints are versioned.\n</reviewer-rules>", StringComparison.Ordinal);
        var performance = text.IndexOf("<reviewer-rules file=\".agentd/reviewers/performance.md\">\nLists over 1000 rows must page.\n</reviewer-rules>", StringComparison.Ordinal);
        Assert.IsTrue(general >= 0 && performance > general, "general.md first, then the areas in the rubric's order");
        Assert.DoesNotContain("not an area", text, "only general.md and the six areas");
        Assert.IsTrue(_t.Worktrees.Reads.Skip(ReviewRubric.Files.Count).All(r => r.Reference == "d9"));
    }

    [TestMethod]
    public async Task The_review_rules_share_one_budget_and_a_cut_file_says_to_read_the_rest()
    {
        var repo = _t.Registry.Repositories[0];
        _t.Worktrees.FileTexts[".agentd/reviewers/general.md"] = new string('g', ReviewRubric.MaxBytes - 10);
        _t.Worktrees.FileTexts[".agentd/reviewers/correctness.md"] = new string('c', 100);
        _t.Worktrees.FileTexts[".agentd/reviewers/security.md"] = "never read: the budget is spent";

        var text = await ReviewRubric.ForReviewAsync(_t.Worktrees, repo, "develop", default);

        StringAssert.Contains(text, "<reviewer-rules file=\".agentd/reviewers/correctness.md\">\ncccccccccc\n</reviewer-rules>", "only what's left of the budget");
        StringAssert.Contains(text, "(`.agentd/reviewers/correctness.md` is longer than this: read the rest yourself.)");
        Assert.DoesNotContain("security.md", text);
    }

    [TestMethod]
    public void The_rubric_names_every_area_severity_and_confidence_it_accepts()
    {
        foreach (var value in ReviewRubric.Areas.Concat(ReviewFindings.Severities).Concat(ReviewRubric.Confidences))
        {
            StringAssert.Contains(ReviewRubric.Format, value);
        }

        StringAssert.Contains(ReviewRubric.Text, "introduced by this change");
        StringAssert.Contains(ReviewRubric.Text, "Leave out style");
    }
}
