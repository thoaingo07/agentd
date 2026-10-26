using System.Globalization;
using System.Text;
using Agentd.Application.Ports;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Conventions;

/// <summary>
/// A repository's own rules for agents (docs/architect/ai-sdlc-kit.md §5): its root <c>AGENTS.md</c> (or <c>CLAUDE.md</c> when
/// it has none) and the <c>AGENTS.md</c> files in its folders (or a folder's <c>CLAUDE.md</c> when it has none), read from the target branch, never from the change, so a change
/// can't rewrite the rules it's held to.
/// </summary>
/// <param name="Source">The root file the text came from; null when only folders have rules.</param>
/// <param name="Text">The root rules, at most <see cref="RepositoryConventions.MaxBytes"/>.</param>
/// <param name="Truncated">The root file was longer: the agent reads the rest itself.</param>
/// <param name="Areas">The folders' rule files (the closest one applies, adding to those above it).</param>
/// <param name="Folders">The folder files whose text is in the prompt: for a review, those above the changed files, closest first.</param>
public sealed record RepositoryRules(string? Source, string Text, bool Truncated, IReadOnlyList<string> Areas, IReadOnlyList<FolderRules>? Folders = null);

/// <summary>A folder's <c>AGENTS.md</c> (or <c>CLAUDE.md</c>) at the target branch.</summary>
public sealed record FolderRules(string File, string Text, bool Truncated);

/// <summary>
/// Reads a repository's rules and puts them in an agent's prompt, the same way for every runner and model: agentd doesn't count
/// on a CLI finding the file itself, and the prompt log shows exactly what the agent was told.
/// </summary>
public sealed class RepositoryConventions(IWorktreeManager git)
{
    public const int MaxBytes = 24 * 1024;

    /// <summary>The folder files' text in a review's prompt, all of them together.</summary>
    public const int MaxFolderBytes = 16 * 1024;

    public const int MaxAreas = 30;

    /// <summary>Where the rules are looked for, in order: the cross-tool <c>AGENTS.md</c> first.</summary>
    public static readonly IReadOnlyList<string> Files = ["AGENTS.md", "CLAUDE.md"];

    /// <summary>
    /// The rules at <paramref name="reference"/> (the target branch or its commit); null when the repository has none. With
    /// <paramref name="changed"/> (a review's files), the text of the folder files above them is read too.
    /// </summary>
    public async Task<RepositoryRules?> ReadAsync(Repository repository, string reference, CancellationToken cancellationToken, IReadOnlyCollection<string>? changed = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        (string File, FileText Text)? root = null;
        foreach (var file in Files)
        {
            if (await git.ReadFileAsync(repository, reference, file, MaxBytes, cancellationToken).ConfigureAwait(false) is { Text.Length: > 0 } found
                && !OnlyImports(found.Text))
            {
                root = (file, found);
                break;
            }
        }

        var nested = Nested(await git.ListFilesAsync(repository, reference, cancellationToken).ConfigureAwait(false));
        if (root is null && nested.Count == 0)
        {
            return null;
        }

        var folders = changed is null ? null : await FoldersAsync(repository, reference, nested, changed, cancellationToken).ConfigureAwait(false);
        return new RepositoryRules(root?.File, root?.Text.Text.Trim() ?? string.Empty, root?.Text.Truncated ?? false, [.. nested.Take(MaxAreas)], folders);
    }

    /// <summary>The folder files above the changed files, closest (deepest) first, while they fit in <see cref="MaxFolderBytes"/>.</summary>
    private async Task<IReadOnlyList<FolderRules>> FoldersAsync(Repository repository, string reference, List<string> nested, IReadOnlyCollection<string> changed, CancellationToken cancellationToken)
    {
        var budget = MaxFolderBytes;
        var found = new List<FolderRules>();
        foreach (var file in nested.Where(f => Covers(f, changed)).OrderByDescending(f => f.Count(c => c == '/')).ThenBy(f => f, StringComparer.Ordinal))
        {
            if (budget <= 0)
            {
                break;
            }

            if (await git.ReadFileAsync(repository, reference, file, budget, cancellationToken).ConfigureAwait(false) is { } text && text.Text.Trim() is { Length: > 0 } trimmed
                && !OnlyImports(trimmed))
            {
                found.Add(new FolderRules(file, trimmed, text.Truncated));
                budget -= Encoding.UTF8.GetByteCount(trimmed);
            }
        }

        return found;
    }

    /// <summary>
    /// The folders' rule files: each folder's <c>AGENTS.md</c>, or its <c>CLAUDE.md</c> when it has none (like the root,
    /// <see cref="Files"/>), in path order.
    /// </summary>
    internal static List<string> Nested(IEnumerable<string> files)
    {
        var inFolders = files.Where(f => f.Contains('/', StringComparison.Ordinal) && Files.Contains(f[(f.LastIndexOf('/') + 1)..])).ToList();
        return inFolders
            .GroupBy(f => f[..(f.LastIndexOf('/') + 1)], StringComparer.Ordinal)
            .Select(g => Files.Select(name => g.Key + name).First(g.Contains))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>A folder's file applies to the changed files under that folder.</summary>
    private static bool Covers(string file, IReadOnlyCollection<string> changed)
    {
        var folder = file[..(file.LastIndexOf('/') + 1)];
        return changed.Any(c => c.StartsWith(folder, StringComparison.Ordinal));
    }

    /// <summary>For a coding turn: follow the rules; agentd's workflow comes first where they disagree.</summary>
    public static string ForWork(RepositoryRules? rules) => Section(rules,
        "Follow them in everything you change: code, tests, commits and docs. Where they disagree with agentd's instructions in this prompt (how to work with agentd), agentd's instructions win.");

    /// <summary>For a review: the rules the change is checked against.</summary>
    public static string ForReview(RepositoryRules? rules) => Section(rules,
        "Check the change against them too. Breaking a rule they state as a requirement (must, never, always, only) counts as a finding " +
        "(area conventions, severity blocker, the rule quoted in rule); preferences and style advice don't.");

    private static string Section(RepositoryRules? rules, string how)
    {
        if (rules is null)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"## The repository's rules ({(rules.Source is null ? "its folders' rule files" : $"`{rules.Source}`")} on the target branch)");
        sb.AppendLine(how);
        if (rules.Truncated)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"The file is longer than this: read the rest of `{rules.Source}` yourself.");
        }

        var shown = rules.Folders ?? [];
        if (rules.Areas.Except(shown.Select(f => f.File)).ToList() is { Count: > 0 } others)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"{(shown.Count > 0 ? "Other folders" : "Folders")} with their own rules (read the closest one to each file you touch; it adds to these): {string.Join(", ", others.Select(a => $"`{a}`"))}.");
        }

        if (rules.Source is not null)
        {
            sb.AppendLine();
            sb.AppendLine("<repository-rules>");
            sb.AppendLine(rules.Text);
            sb.AppendLine("</repository-rules>");
        }

        if (shown.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("The rules of the folders this change touches, closest first (each applies to the files under its folder and adds to the ones above it):");
            foreach (var folder in shown)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"<folder-rules file=\"{folder.File}\">");
                sb.AppendLine(folder.Text);
                sb.AppendLine("</folder-rules>");
                if (folder.Truncated)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"(`{folder.File}` is longer than this: read the rest yourself.)");
                }
            }
        }

        return sb.ToString();
    }

    /// <summary>A <c>CLAUDE.md</c> that only imports other files (<c>@AGENTS.md</c>) has no rules of its own.</summary>
    private static bool OnlyImports(string text) =>
        text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).All(l => l.StartsWith('@'));
}
