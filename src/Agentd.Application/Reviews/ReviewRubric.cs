using System.Globalization;
using System.Text;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Reviews;

/// <summary>
/// What a reviewer reports and how (docs/architect/review-sessions.md §3, "The rubric"): six areas, three severities and a confidence, the
/// same for every runner and model. A repository adds its own review rules in <c>.agentd/reviewers/&lt;area&gt;.md</c> (and
/// <c>general.md</c> for all areas), read from the target branch like its <c>AGENTS.md</c>.
/// </summary>
public static class ReviewRubric
{
    public const string Correctness = "correctness";
    public const string Security = "security";
    public const string Performance = "performance";
    public const string Reliability = "reliability";
    public const string Tests = "tests";
    public const string Conventions = "conventions";

    public static readonly IReadOnlyList<string> Areas = [Correctness, Security, Performance, Reliability, Tests, Conventions];

    public const string High = "high";
    public const string Medium = "medium";
    public const string Low = "low";

    public static readonly IReadOnlyList<string> Confidences = [High, Medium, Low];

    /// <summary>The most of a repository's review rules put in the prompt, all files together.</summary>
    public const int MaxBytes = 16 * 1024;

    /// <summary>Where a repository's review rules are looked for: <c>general.md</c>, then one file per area.</summary>
    public static IReadOnlyList<string> Files { get; } = [".agentd/reviewers/general.md", .. Areas.Select(a => $".agentd/reviewers/{a}.md")];

    /// <summary>What to report: the areas, the severities, the confidence, and what isn't a finding.</summary>
    public const string Text =
        "Report problems in these areas:\n" +
        "- correctness: a bug or wrong result, a crash or unhandled error, data loss or corruption, silent failure (a new or changed " +
        "catch, fallback or default that hides an error where that layer can't recover; errors told apart by their message text), a " +
        "breaking change (public API, contract, configuration key), or an acceptance criterion of the linked work item that isn't met.\n" +
        "- security: untrusted input reaching SQL built from strings, a shell command, a file path or HTML; missing authentication " +
        "or authorization; secrets or credentials in the diff; redirects to a URL from the request without checking its host; " +
        "server-side fetches of a user's URL that can reach local or internal addresses; unsafe deserialization; weak or home-made " +
        "crypto; a new dependency that's unmaintained or has known vulnerabilities.\n" +
        "- performance: N+1 queries, unbounded loops, memory or result sets, blocking calls on hot or async paths, missing " +
        "pagination or indexes for data that grows.\n" +
        "- reliability: calls to other services with no timeout, retries, queues, buffers or fan-out with no limit, races on shared " +
        "state, resources that are never released, a migration without a safe rollback.\n" +
        "- tests: new or changed behavior that no test would catch breaking, a fixed bug with no regression test, a test that can't fail.\n" +
        "- conventions: breaking a rule the repository states as a requirement (must, never, always, only) in its AGENTS.md or review " +
        "rules. Quote the rule, shortened, in rule.\n" +
        "Severity:\n" +
        "- blocker: it breaks the app in use, is a security hole, loses data, or breaks a stated rule. It must be fixed before merging.\n" +
        "- major: a real problem that doesn't break the app today: risky code with no test, a slow path for data that grows, a retry " +
        "with no limit.\n" +
        "- minor: a small fix the author would still want. At most 5, and never style.\n" +
        "Confidence: high when you confirmed it in the code (you read the callers, the query, the input), medium when it's likely but " +
        "depends on something you couldn't see, low when it's worth a person's look but you couldn't confirm it (blockers only; " +
        "otherwise leave it out).\n" +
        "Leave out style, naming, formatting, comments, wording of docs, and refactors that change nothing for users or maintainers.\n\n" +
        "A finding must also be:\n" +
        "- introduced by this change: not a problem the code already had;\n" +
        "- provable: name the code it affects (the caller, the query, the input); \"this might affect something\" isn't enough;\n" +
        "- unintended: not what the author clearly meant to do, and not resting on guesses about their intent;\n" +
        "- one problem the author would fix if they knew about it.\n" +
        "Writing a finding: say why it's a problem and when it happens (which input, environment or path); don't overstate it; be " +
        "brief and matter-of-fact, with no praise. Point line at the most relevant line (a block's first line, not a long range). " +
        "Make suggestion concrete: the replacement code when it's short, otherwise the fix in one or two sentences.";

    /// <summary>The <c>review-findings</c> block the reviewer ends with (<see cref="ReviewFindings.Extract"/> reads it).</summary>
    public const string Format =
        "```review-findings\n{\"summary\":\"what the change does and your verdict (ready or needs changes), one or two sentences\",\"findings\":[" +
        "{\"area\":\"security\",\"severity\":\"blocker\",\"confidence\":\"high\",\"file\":\"src/Foo/Bar.cs\",\"line\":42," +
        "\"title\":\"what's wrong, in at most 12 words\",\"detail\":\"why, in one or two short sentences\"," +
        "\"suggestion\":\"the concrete fix, in one or two sentences (a short code snippet is fine)\"," +
        "\"rule\":\"the repository rule it breaks, when it breaks one\"}]}\n```\n" +
        "area is correctness, security, performance, reliability, tests or conventions; severity is blocker, major or minor; " +
        "confidence is high, medium or low. file is relative to the repository root and line is on the change's side; omit both for " +
        "a finding about the whole change. Omit rule unless the finding breaks a stated rule. At most 15 findings, blockers first. " +
        "An empty list is right when there's nothing to report. Write detail and suggestion in Markdown: code identifiers, file paths, " +
        "commands and config keys in `backticks`, and code of more than one line in a fenced block with its language (\\n for line breaks).";

    /// <summary>
    /// The repository's review rules at <paramref name="reference"/> (the target branch or its commit), as a prompt section; empty
    /// when it has none.
    /// </summary>
    public static async Task<string> ForReviewAsync(IWorktreeManager git, Repository repository, string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(git);
        var budget = MaxBytes;
        var found = new List<(string File, FileText Text)>();
        foreach (var file in Files)
        {
            if (budget <= 0)
            {
                break;
            }

            if (await git.ReadFileAsync(repository, reference, file, budget, cancellationToken).ConfigureAwait(false) is { Text.Length: > 0 } text
                && text.Text.Trim() is { Length: > 0 } trimmed)
            {
                found.Add((file, text with { Text = trimmed }));
                budget -= Encoding.UTF8.GetByteCount(trimmed);
            }
        }

        if (found.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("## The repository's review rules (`.agentd/reviewers/` on the target branch)");
        sb.AppendLine("They add to the areas above (general.md to all of them). A requirement they state counts as a finding, with the file in rule.");
        foreach (var (file, text) in found)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"<reviewer-rules file=\"{file}\">");
            sb.AppendLine(text.Text);
            sb.AppendLine("</reviewer-rules>");
            if (text.Truncated)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"(`{file}` is longer than this: read the rest yourself.)");
            }
        }

        return sb.ToString();
    }
}
