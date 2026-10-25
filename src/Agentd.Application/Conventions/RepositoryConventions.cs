using System.Globalization;
using System.Text;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Conventions;

/// <summary>
/// A repository's own rules for agents (docs/architect/ai-sdlc-kit.md §5): its root <c>AGENTS.md</c> (or <c>CLAUDE.md</c> when
/// it has none), read from the target branch, never from the change, so a change can't rewrite the rules it's held to.
/// </summary>
/// <param name="Source">The file the text came from.</param>
/// <param name="Text">The rules, at most <see cref="RepositoryConventions.MaxBytes"/>.</param>
/// <param name="Truncated">The file was longer: the agent reads the rest itself.</param>
/// <param name="Areas">The other <c>AGENTS.md</c> files, for the folders they sit in (the closest one applies).</param>
public sealed record RepositoryRules(string Source, string Text, bool Truncated, IReadOnlyList<string> Areas);

/// <summary>
/// Reads a repository's rules and puts them in an agent's prompt, the same way for every runner and model: agentd doesn't count
/// on a CLI finding the file itself, and the prompt log shows exactly what the agent was told.
/// </summary>
public sealed class RepositoryConventions(IWorktreeManager git)
{
    public const int MaxBytes = 24 * 1024;

    public const int MaxAreas = 30;

    /// <summary>Where the rules are looked for, in order: the cross-tool <c>AGENTS.md</c> first.</summary>
    public static readonly IReadOnlyList<string> Files = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>The rules at <paramref name="reference"/> (the target branch or its commit); null when the repository has none.</summary>
    public async Task<RepositoryRules?> ReadAsync(Repository repository, string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        foreach (var file in Files)
        {
            if (await git.ReadFileAsync(repository, reference, file, MaxBytes, cancellationToken).ConfigureAwait(false) is { Text.Length: > 0 } found
                && !OnlyImports(found.Text))
            {
                var areas = (await git.ListFilesAsync(repository, cancellationToken).ConfigureAwait(false))
                    .Where(f => f.Contains('/', StringComparison.Ordinal) && f.EndsWith("/AGENTS.md", StringComparison.Ordinal))
                    .Order(StringComparer.Ordinal).Take(MaxAreas).ToList();
                return new RepositoryRules(file, found.Text.Trim(), found.Truncated, areas);
            }
        }

        return null;
    }

    /// <summary>For a coding turn: follow the rules; agentd's workflow comes first where they disagree.</summary>
    public static string ForWork(RepositoryRules? rules) => Section(rules,
        "Follow them in everything you change: code, tests, commits and docs. Where they disagree with agentd's instructions in this prompt (how to work with agentd), agentd's instructions win.");

    /// <summary>For a review: the rules the change is checked against.</summary>
    public static string ForReview(RepositoryRules? rules) => Section(rules,
        "Check the change against them too. Breaking a rule they state as a requirement (must, never, always, only) counts as a finding " +
        "(breaks), even where the list of what to report would leave it out; preferences and style advice don't.");

    private static string Section(RepositoryRules? rules, string how)
    {
        if (rules is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## The repository's rules (`{rules.Source}` on the target branch)");
        sb.AppendLine(how);
        if (rules.Truncated)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"The file is longer than this: read the rest of `{rules.Source}` yourself.");
        }

        if (rules.Areas.Count > 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"Folders with their own rules (read the closest one to each file you touch; it adds to these): {string.Join(", ", rules.Areas.Select(a => $"`{a}`"))}.");
        }

        sb.AppendLine();
        sb.AppendLine("<repository-rules>");
        sb.AppendLine(rules.Text);
        sb.AppendLine("</repository-rules>");
        return sb.ToString();
    }

    /// <summary>A <c>CLAUDE.md</c> that only imports other files (<c>@AGENTS.md</c>) has no rules of its own.</summary>
    private static bool OnlyImports(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).All(l => l.StartsWith('@'));
}
