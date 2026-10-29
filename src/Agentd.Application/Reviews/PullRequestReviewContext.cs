using Agentd.Application.Ports;
using Agentd.Domain.Repositories;

namespace Agentd.Application.Reviews;

/// <summary>
/// What a pull request review's first prompt says about the PR, the same for a chat <c>!review</c> and a review session (the
/// review page, or the reviewer account on the PR): its description, what reviewers already raised, and the repository's
/// rules for the changed folders.
/// </summary>
internal static class PullRequestReviewContext
{
    /// <summary>How many open threads go into the first prompt (the agent reads the rest itself).</summary>
    public const int MaxOpenThreads = 20;

    /// <summary>The PR description, clipped; nothing when it has none.</summary>
    public static string Description(string? description) =>
        string.IsNullOrWhiteSpace(description) ? string.Empty : $"\n\nPR description:\n{Clip(description, 3000)}";

    /// <summary>What reviewers already said (open human threads), so the agent doesn't repeat it.</summary>
    public static async Task<string> OpenThreadsAsync(IPullRequestService pullRequests, Repository repo, int id, CancellationToken ct)
    {
        try
        {
            var open = (await pullRequests.ListCommentsAsync(repo, id, ct).ConfigureAwait(false)).Where(c => c.IsOpen).ToList();
            if (open.Count == 0)
            {
                return "\n\nOpen PR comment threads: none.";
            }

            var lines = open.Take(MaxOpenThreads).Select(c =>
                $"- {c.Author}{(c.FilePath is null ? string.Empty : $" on {c.FilePath.TrimStart('/')}{(c.Line is { } l ? $":{l}" : string.Empty)}")}: {Clip(c.Content, 300).ReplaceLineEndings(" ")}");
            return "\n\nOpen PR comment threads (already raised, don't repeat them):\n" + string.Join('\n', lines)
                + (open.Count > MaxOpenThreads ? $"\n- … and {open.Count - MaxOpenThreads} more" : string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"\n\nOpen PR comment threads: couldn't be read ({ex.Message}).";
        }
    }

    /// <summary>The files <paramref name="head"/> changes against its merge base with <paramref name="target"/> (names only); null when git can't tell.</summary>
    public static async Task<IReadOnlyCollection<string>?> ChangedFilesAsync(IWorktreeManager worktrees, Repository repo, string target, string head, CancellationToken ct)
    {
        try
        {
            return await worktrees.MergeBaseAsync(repo, target, head, ct).ConfigureAwait(false) is { } mergeBase
                ? (await worktrees.DiffCommitsAsync(repo, mergeBase, head, 0, ct).ConfigureAwait(false)).Files
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;   // the root rules still go in; only the folder files above the change are missed
        }
    }

    public static string Clip(string text, int max)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..(max - 1)] + "…";
    }
}
