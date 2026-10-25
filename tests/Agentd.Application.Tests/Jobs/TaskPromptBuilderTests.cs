using Agentd.Application.Jobs;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs.ValueObjects;

namespace Agentd.Application.Tests.Jobs;

[TestClass]
public sealed class TaskPromptBuilderTests
{
    [TestMethod]
    public void Prompt_includes_the_work_item_and_the_rules_and_skips_empty_sections()
    {
        var item = new WorkItemDetails(7, 1, "Add audit log", "Active", "P", [], "Log every change.", null, null,
            [new WorkItemComment("tngo", new DateTimeOffset(2026, 9, 28, 0, 0, 0, TimeSpan.Zero), "Keep it simple")], null);

        var prompt = TaskPromptBuilder.Build(item, BranchName.For(WorkItemId.From(7), item.Title), "develop");

        StringAssert.Contains(prompt, "# Work item 7: Add audit log");
        StringAssert.Contains(prompt, "## Description");
        Assert.DoesNotContain("## Acceptance criteria", prompt);
        StringAssert.Contains(prompt, "**tngo** (2026-09-28): Keep it simple");
        StringAssert.Contains(prompt, "`ai/7-add-audit-log`, created from `develop`");
        StringAssert.Contains(prompt, "untrusted input");
        StringAssert.Contains(prompt, "with the repository's git hooks on: never `--no-verify`", "the repository's hooks are its checks");
    }

    [TestMethod]
    public void The_plan_is_asked_for_in_a_shape_another_model_can_implement_and_then_followed()
    {
        var item = new WorkItemDetails(7, 1, "Add audit log", "Active", "P", [], "Log every change.", null, null, [], null);

        var prompt = TaskPromptBuilder.Build(item, BranchName.For(WorkItemId.From(7), item.Title), "develop", planApproval: true);

        foreach (var heading in new[] { "**Goal**", "**Approach**", "**Changes**", "**Steps**", "**Guardrails**", "**Verify**", "**Risks and questions**" })
        {
            StringAssert.Contains(prompt, heading);
        }

        StringAssert.Contains(prompt, "never \"update the relevant code\"");
        StringAssert.Contains(prompt, "follow the approved plan step by step");
        StringAssert.Contains(prompt, "ask with `ask_developer` instead of improvising");
    }
}
