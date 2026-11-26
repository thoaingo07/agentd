using Agentd.Application.Reviews;

namespace Agentd.Application.Tests.Reviews;

[TestClass]
public sealed class ReviewFindingsTests
{
    private const string Valid = """
        Two problems, one of them serious.

        ```review-findings
        {"summary":"Adds a health endpoint. Mostly fine, one real bug.","findings":[
          {"area":"Reliability","severity":"Blocker","confidence":"high","file":"/src/Api/Health.cs","line":42,"title":"Readiness never fails","detail":"The DB check swallows exceptions.","suggestion":"Return Unhealthy on failure.","rule":" AGENTS.md: health checks must report failures "},
          {"area":"performance","severity":"major","title":"Health checks run on every request"}]}
        ```
        """;

    [TestMethod]
    public void A_valid_block_is_parsed_normalized_and_removed_from_the_text()
    {
        var (text, result, problem) = ReviewFindings.Extract(Valid);

        Assert.IsNull(problem);
        Assert.AreEqual("Two problems, one of them serious.", text);
        Assert.HasCount(2, result!.Findings);
        Assert.AreEqual(("blocker", "reliability", "high", "src/Api/Health.cs", (int?)42), (result.Findings[0].Severity, result.Findings[0].Area, result.Findings[0].Confidence, result.Findings[0].File, result.Findings[0].Line), "lower-cased, repo-relative path");
        Assert.AreEqual("AGENTS.md: health checks must report failures", result.Findings[0].Rule);
        Assert.AreEqual(("medium", (string?)null), (result.Findings[1].Confidence, result.Findings[1].Rule), "medium unless the reviewer says it confirmed it");
        Assert.IsNull(result.Findings[1].File, "a PR-wide finding");
    }

    [TestMethod]
    [DataRow("""{"summary":"","findings":[]}""", "summary")]
    [DataRow("""{"summary":"s","findings":[{"severity":"critical","title":"t"}]}""", "use blocker, major, minor")]
    [DataRow("""{"summary":"s","findings":[{"severity":"major","area":"style","title":"t"}]}""", "use correctness, security, performance, reliability, tests, conventions")]
    [DataRow("""{"summary":"s","findings":[{"severity":"major","confidence":"certain","title":"t"}]}""", "use high, medium, low")]
    [DataRow("""{"summary":"s","findings":[{"severity":"breaks","title":""}]}""", "title")]
    [DataRow("""{"summary":"s","findings":[{"severity":"breaks","title":"t","file":"../etc/passwd"}]}""", "inside the repository")]
    [DataRow("""{"summary":"s","findings":[{"severity":"breaks","title":"t","file":"C:/x.cs"}]}""", "inside the repository")]
    [DataRow("""{"summary":"s","findings":[{"severity":"breaks","title":"t","file":"a.cs","line":0}]}""", "line")]
    [DataRow("""{"summary":"s","findings":[""", "valid JSON")]
    public void A_broken_block_is_reported_back(string json, string expected)
    {
        var (_, result, problem) = ReviewFindings.Extract($"x\n```review-findings\n{json}\n```");

        Assert.IsNull(result);
        StringAssert.Contains(problem, expected);
    }

    [TestMethod]
    public void No_block_is_just_conversation()
    {
        Assert.AreEqual(("Why is #2 a problem?", (ReviewResult?)null, (string?)null), ReviewFindings.Extract(" Why is #2 a problem? "));
    }

    [TestMethod]
    public void Findings_render_short_with_where_why_and_the_fix()
    {
        var text = ReviewFindings.Render(ReviewFindings.Extract(Valid).Result!);

        StringAssert.StartsWith(text, "🔍 **Review:** Adds a health endpoint.");
        StringAssert.Contains(text, "**1.** 🔴 Blocker · **Readiness never fails** · reliability · `src/Api/Health.cs:42`");
        StringAssert.Contains(text, "   The DB check swallows exceptions.");
        StringAssert.Contains(text, "   **Fix:** Return Unhealthy on failure.");
        StringAssert.Contains(text, "   **Rule:** AGENTS.md: health checks must report failures");
        StringAssert.Contains(text, "**2.** Major · **Health checks run on every request** · performance · medium confidence");
        Assert.DoesNotContain("🟠", text, "only a blocker has an icon");
        StringAssert.Contains(ReviewFindings.Render(new ReviewResult("Looks good.", [])), "Nothing to report.");
    }

    [TestMethod]
    public void A_line_thread_is_the_severity_in_words_title_why_and_fix_a_blank_line_apart()
    {
        var finding = ReviewFindings.Extract(Valid).Result!.Findings[0];

        Assert.AreEqual("🔴 Blocker · **Readiness never fails** · reliability\n\nThe DB check swallows exceptions.\n\n**Fix:** Return Unhealthy on failure.\n\n**Rule:** AGENTS.md: health checks must report failures",
            ReviewFindings.ThreadText(finding));
        StringAssert.StartsWith(ReviewFindings.ThreadText(finding with { Severity = ReviewFindings.Minor }), "Minor · **Readiness never fails**");
    }

    [TestMethod]
    public void The_main_message_lists_every_finding_with_its_status()
    {
        var findings = ReviewFindings.Extract(Valid).Result!.Findings;
        var result = new ReviewResult("Adds a health endpoint.", [findings[0] with { Status = ReviewFindings.Fixed }, findings[1] with { Status = ReviewFindings.Open }, findings[1] with { Title = "Old | idea", Status = ReviewFindings.Closed }]);

        var text = ReviewFindings.MainMessage(result, "b7e9f01c2d");

        StringAssert.StartsWith(text, "**Review** · 3 finding(s): 1 open, 1 fixed · checked at b7e9f01");
        StringAssert.Contains(text, "| Severity | Status | Finding | Where / What to do |");
        StringAssert.Contains(text, "| 🔴 Blocker | Fixed | Readiness never fails | `src/Api/Health.cs:42`<br>Return Unhealthy on failure. |", "the fix below where");
        StringAssert.Contains(text, "| Major | Open | Health checks run on every request |  |");
        StringAssert.Contains(text, "| Major | Closed | Old \\| idea |  |", "a pipe can't break the table");
        Assert.DoesNotContain("✅ fixed", text, "no legend: the words say it");
        StringAssert.Contains(text, "agentd checks again after every push");
    }

    [TestMethod]
    public void On_the_pr_where_is_plain_text_and_a_long_fix_is_cut_for_the_table()
    {
        var finding = ReviewFindings.Extract(Valid).Result!.Findings[0] with { Thread = 20642, Suggestion = string.Join(' ', Enumerable.Repeat("Quote the table name.", 12)) };

        var text = ReviewFindings.MainMessage(new ReviewResult("s", [finding with { Status = ReviewFindings.Open }]), "b7e9f01");

        Assert.DoesNotContain("](", text, "no link: Azure DevOps would open it in a new tab");
        var cell = text.Split('\n').Single(l => l.StartsWith("| 🔴", StringComparison.Ordinal)).Split(" | ")[3];
        StringAssert.StartsWith(cell, "`src/Api/Health.cs:42`<br>");
        StringAssert.EndsWith(cell, "… |");
        Assert.IsLessThanOrEqualTo(165, cell.Length - "`src/Api/Health.cs:42`<br>".Length, "the thread has the whole fix");
    }

    [TestMethod]
    public void A_fix_with_a_code_block_keeps_its_lines_on_the_thread_and_goes_inline_in_the_table()
    {
        var finding = ReviewFindings.Extract(Valid).Result!.Findings[0] with { Suggestion = "Dispose it:\n```csharp\nawait using var conn = new NpgsqlConnection(cs);\n```", Status = ReviewFindings.Open };

        StringAssert.Contains(ReviewFindings.ThreadText(finding), "**Fix:** Dispose it:\n```csharp\nawait using var conn = new NpgsqlConnection(cs);\n```");
        StringAssert.Contains(ReviewFindings.MainMessage(new ReviewResult("s", [finding]), "b7e9f01"), "<br>Dispose it: `await using var conn = new NpgsqlConnection(cs);` |");
    }

    [TestMethod]
    public void A_recheck_asks_to_validate_a_push_back_encourage_and_write_markdown()
    {
        var posted = new ReviewResult("s", [ReviewFindings.Extract(Valid).Result!.Findings[0] with { Thread = 7, Status = ReviewFindings.Open }]);
        var reply = new Agentd.Application.Ports.PullRequestComment(7, 2, "Dev", "It can't fail: the probe has its own timeout.", null, null, "active", DateTimeOffset.UnixEpoch);

        var prompt = PostedRechecks.Prompt("abc1234", posted, [reply], withDetail: true);

        StringAssert.Contains(prompt, "reply from Dev: It can't fail: the probe has its own timeout.");
        StringAssert.Contains(prompt, "Validate it first");
        StringAssert.Contains(prompt, "a reason you can't confirm doesn't hold");
        StringAssert.Contains(prompt, "encouraging sentence that thanks the author");
        StringAssert.Contains(prompt, "in `backticks`");
    }

    [TestMethod]
    public void Each_severity_reads_as_a_word_only_a_blocker_is_red_and_older_reviews_still_read()
    {
        Assert.AreEqual(("🔴 Blocker", "Major", "Minor", "🔴 Blocker", "Major", "Minor"),
            (ReviewFindings.Label("blocker"), ReviewFindings.Label("major"), ReviewFindings.Label("minor"), ReviewFindings.Label("breaks"), ReviewFindings.Label("performance"), ReviewFindings.Label("nit")));
        Assert.IsTrue(ReviewFindings.IsBlocker("breaks") && ReviewFindings.IsBlocker("blocker") && !ReviewFindings.IsBlocker("major"));
    }

    [TestMethod]
    public void An_older_severity_is_read_as_the_rubric_s()
    {
        var (_, result, problem) = ReviewFindings.Extract("x\n```review-findings\n{\"summary\":\"s\",\"findings\":[{\"severity\":\"breaks\",\"title\":\"a\"},{\"severity\":\"performance\",\"title\":\"b\"}]}\n```");

        Assert.IsNull(problem);
        Assert.AreEqual(("blocker", "correctness"), (result!.Findings[0].Severity, result.Findings[0].Area));
        Assert.AreEqual(("major", "performance"), (result.Findings[1].Severity, result.Findings[1].Area));
    }

    [TestMethod]
    [DataRow("""{"findings":[{"n":3,"status":"fixed"}]}""", "isn't one of the 2 posted")]
    [DataRow("""{"findings":[{"n":1,"status":"done"}]}""", "open, fixed or closed")]
    [DataRow("""{"findings":[],"new":[{"severity":"style","title":"t"}]}""", "severity")]
    public void A_broken_recheck_is_reported_back(string json, string expected)
    {
        var (_, recheck, problem) = ReviewFindings.ExtractRecheck($"x\n```review-recheck\n{json}\n```", posted: 2);

        Assert.IsNull(recheck);
        StringAssert.Contains(problem, expected);
    }

    [TestMethod]
    public void A_recheck_is_parsed_and_normalized()
    {
        var (text, recheck, problem) = ReviewFindings.ExtractRecheck("Done.\n```review-recheck\n{\"findings\":[{\"n\":2,\"status\":\"Fixed\"}]}\n```", posted: 2);

        Assert.IsNull(problem);
        Assert.AreEqual(("Done.", ReviewFindings.Fixed), (text, recheck!.Findings.Single().Status));
        Assert.IsEmpty(recheck.New!);
    }
}
