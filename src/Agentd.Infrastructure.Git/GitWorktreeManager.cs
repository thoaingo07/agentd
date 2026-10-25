using System.Collections.Concurrent;
using System.Globalization;
using Agentd.Application.Ports;
using Agentd.Domain.Jobs.ValueObjects;
using Agentd.Domain.Repositories;
using Microsoft.Extensions.Options;

namespace Agentd.Infrastructure.Git;

/// <summary>
/// One managed bare clone per repository and one worktree per job (branch <c>ai/&lt;id&gt;-&lt;slug&gt;</c> from
/// <c>origin/&lt;base&gt;</c>). Operations on the same repository are serialized; different repositories run in parallel.
/// </summary>
public sealed partial class GitWorktreeManager(GitCli git, IOptions<GitOptions> options) : IWorktreeManager
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public async Task EnsureCloneAsync(Repository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        await WithRepoLockAsync(repository, () => EnsureCloneCoreAsync(repository, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorktreePath> CreateAsync(Repository repository, WorkItemId workItem, BranchName branch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return await WithRepoLockAsync(repository, async () =>
        {
            var clone = await EnsureCloneCoreAsync(repository, cancellationToken).ConfigureAwait(false);
            var path = WorktreePathFor(repository, workItem);

            if (Directory.Exists(path))
            {
                var current = await git.RunAsync(path, ["rev-parse", "--abbrev-ref", "HEAD"], cancellationToken, throwOnError: false).ConfigureAwait(false);
                if (current.ExitCode == 0 && current.StandardOutput == branch.Value)
                {
                    return new WorktreePath(path);   // retry/resume: reuse the existing worktree
                }

                throw new GitException($"Worktree path {path} already exists for another branch ({current.StandardOutput}).");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var branchExists = (await git.RunAsync(clone, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch.Value], cancellationToken, throwOnError: false).ConfigureAwait(false)).ExitCode == 0;
            string[] add = branchExists
                ? ["worktree", "add", path, branch.Value]
                : ["worktree", "add", "-b", branch.Value, path, "origin/" + repository.BaseBranch];
            await git.RunAsync(clone, add, cancellationToken).ConfigureAwait(false);
            return new WorktreePath(path);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<WorktreePath> RecreateAsync(Repository repository, WorkItemId workItem, BranchName branch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return await WithRepoLockAsync(repository, async () =>
        {
            var clone = await EnsureCloneCoreAsync(repository, cancellationToken).ConfigureAwait(false);
            var path = WorktreePathFor(repository, workItem);
            if (Directory.Exists(path))
            {
                await git.RunAsync(clone, ["worktree", "remove", "--force", path], cancellationToken, throwOnError: false).ConfigureAwait(false);
            }

            await git.RunAsync(clone, ["worktree", "prune"], cancellationToken, throwOnError: false).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var branchExists = (await git.RunAsync(clone, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch.Value], cancellationToken, throwOnError: false).ConfigureAwait(false)).ExitCode == 0;
            string[] add = branchExists
                ? ["worktree", "add", path, branch.Value]
                : ["worktree", "add", "-b", branch.Value, path, "origin/" + repository.BaseBranch];
            await git.RunAsync(clone, add, cancellationToken).ConfigureAwait(false);
            return new WorktreePath(path);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetCommitAuthorAsync(WorktreePath worktree, CommitAuthor? author, CancellationToken cancellationToken)
    {
        var path = worktree.Value;
        if (author is null)
        {
            // Exit code 5 is "wasn't set": already agentd's.
            await git.RunAsync(path, ["config", "--worktree", "--unset", "user.name"], cancellationToken, throwOnError: false).ConfigureAwait(false);
            await git.RunAsync(path, ["config", "--worktree", "--unset", "user.email"], cancellationToken, throwOnError: false).ConfigureAwait(false);
            return;
        }

        await git.RunAsync(path, ["config", "--worktree", "user.name", author.Name], cancellationToken).ConfigureAwait(false);
        await git.RunAsync(path, ["config", "--worktree", "user.email", author.Email], cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> HasCommitsAheadAsync(Repository repository, WorktreePath worktree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        // Fresh base first: after a merge, the work is in origin/<base>, so a stale copy would make it look new.
        await git.RunAsync(worktree.Value, ["fetch", "origin", repository.BaseBranch], cancellationToken, throwOnError: false).ConfigureAwait(false);
        var count = await git.RunAsync(worktree.Value, ["rev-list", "--count", $"origin/{repository.BaseBranch}..HEAD"], cancellationToken).ConfigureAwait(false);
        return int.Parse(count.StandardOutput, CultureInfo.InvariantCulture) > 0;
    }

    public async Task PushAsync(WorktreePath worktree, BranchName branch, CancellationToken cancellationToken) =>
        await git.RunAsync(worktree.Value, BuildPushArgs(branch), cancellationToken).ConfigureAwait(false);

    public async Task RemoveAsync(Repository repository, WorktreePath worktree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (options.Value.KeepWorktrees)
        {
            return;
        }

        await WithRepoLockAsync(repository, async () =>
        {
            // --force: the worktree belongs to agentd; the branch (and its pushed commits) is kept.
            await git.RunAsync(ClonePathFor(repository), ["worktree", "remove", "--force", worktree.Value], cancellationToken, throwOnError: false).ConfigureAwait(false);
            return true;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(Repository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return await WithRepoLockAsync(repository, async () =>
        {
            var clone = await EnsureCloneCoreAsync(repository, cancellationToken).ConfigureAwait(false);
            var files = await git.RunAsync(clone, ["ls-tree", "-r", "--name-only", "origin/" + repository.BaseBranch], cancellationToken).ConfigureAwait(false);
            return (IReadOnlyList<string>)[.. files.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(Repository repository, string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        if (await ResolveCommitAsync(repository, reference, cancellationToken).ConfigureAwait(false) is not { } commit)
        {
            return [];
        }

        var files = await git.RunAsync(ClonePathFor(repository), ["ls-tree", "-r", "-z", "--name-only", "--full-tree", commit], cancellationToken).ConfigureAwait(false);
        return files.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    public Task<IReadOnlyList<WorktreeFolder>> ListFoldersAsync(Repository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var root = Path.Combine(GitOptions.Expand(options.Value.WorktreeRoot), Safe(repository.Name.Value));
        IReadOnlyList<WorktreeFolder> folders = Directory.Exists(root)
            ? [.. Directory.GetDirectories(root).Order(StringComparer.Ordinal).Select(d => new WorktreeFolder(Path.GetFileName(d), d))]
            : [];
        return Task.FromResult(folders);
    }

    public async Task PruneAsync(Repository repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var clone = ClonePathFor(repository);
        if (Directory.Exists(clone))
        {
            await git.RunAsync(clone, ["worktree", "prune"], cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<BranchDiff?> DiffAsync(Repository repository, BranchName branch, WorktreePath? worktree, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var baseRef = "origin/" + repository.BaseBranch;
        string cwd;
        string[] range;
        if (worktree is { } live && Directory.Exists(live.Value))
        {
            // Against the merge base, so uncommitted edits show and later base commits don't.
            cwd = live.Value;
            var mergeBase = await git.RunAsync(cwd, ["merge-base", baseRef, "HEAD"], cancellationToken, throwOnError: false).ConfigureAwait(false);
            if (mergeBase.ExitCode != 0)
            {
                return null;
            }

            range = [mergeBase.StandardOutput];
        }
        else
        {
            cwd = ClonePathFor(repository);
            var exists = Directory.Exists(cwd)
                && (await git.RunAsync(cwd, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch.Value], cancellationToken, throwOnError: false).ConfigureAwait(false)).ExitCode == 0;
            if (!exists)
            {
                return null;
            }

            range = [$"{baseRef}...{branch.Value}"];
        }

        return await DiffRangeAsync(cwd, range, baseRef, branch.Value, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string?> ResolveCommitAsync(Repository repository, string reference, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        var clone = ClonePathFor(repository);
        var name = reference.Trim();
        if (name.StartsWith('-') || name.Contains("..", StringComparison.Ordinal))
        {
            return null;   // never an option or a range, only a name
        }

        // A remote branch first (the clone mirrors the remote as origin/*), then a commit id.
        foreach (var candidate in new[] { "refs/remotes/origin/" + name.Replace("refs/heads/", string.Empty, StringComparison.Ordinal), name })
        {
            var result = await git.RunAsync(clone, ["rev-parse", "--verify", "--quiet", "--end-of-options", candidate + "^{commit}"], cancellationToken, throwOnError: false).ConfigureAwait(false);
            if (result.ExitCode == 0 && result.StandardOutput.Length > 0)
            {
                return result.StandardOutput;
            }
        }

        return null;
    }

    public async Task<string?> MergeBaseAsync(Repository repository, string first, string second, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        var result = await git.RunAsync(ClonePathFor(repository), ["merge-base", "--end-of-options", first, second], cancellationToken, throwOnError: false).ConfigureAwait(false);
        return result.ExitCode == 0 && result.StandardOutput.Length > 0 ? result.StandardOutput : null;
    }

    public Task<BranchDiff> DiffCommitsAsync(Repository repository, string baseCommit, string headCommit, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        return DiffRangeAsync(ClonePathFor(repository), [baseCommit, headCommit], baseCommit, headCommit, maxBytes, cancellationToken);
    }

    public async Task<FileText?> ReadFileAsync(Repository repository, string reference, string path, int maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var commit = await ResolveCommitAsync(repository, reference, cancellationToken).ConfigureAwait(false);
        if (commit is null || path.StartsWith('/') || path.Split('/').Contains(".."))
        {
            return null;
        }

        var clone = ClonePathFor(repository);
        var size = await git.RunAsync(clone, ["cat-file", "-s", $"{commit}:{path}"], cancellationToken, throwOnError: false).ConfigureAwait(false);
        if (size.ExitCode != 0 || !long.TryParse(size.StandardOutput, out var bytes))
        {
            return null;
        }

        var text = (await git.RunAsync(clone, ["cat-file", "blob", $"{commit}:{path}"], cancellationToken).ConfigureAwait(false)).StandardOutput;
        if (bytes <= maxBytes)
        {
            return new FileText(text, Truncated: false);
        }

        // Cut at a line break inside the limit, so the text ends on a whole line.
        var cut = Math.Min(text.Length, maxBytes);
        while (cut > 0 && System.Text.Encoding.UTF8.GetByteCount(text.AsSpan(0, cut)) > maxBytes)
        {
            cut -= 256;
        }

        var start = text[..Math.Max(cut, 0)];
        var line = start.LastIndexOf('\n');
        return new FileText(line > 0 ? start[..line] : start, Truncated: true);
    }

    /// <summary>The file list, then the diff text unless it's over <paramref name="maxBytes"/> (estimated first, then measured).</summary>
    private async Task<BranchDiff> DiffRangeAsync(string cwd, string[] range, string baseLabel, string headLabel, int maxBytes, CancellationToken cancellationToken)
    {
        var names = await git.RunAsync(cwd, ["diff", "--name-only", .. range], cancellationToken).ConfigureAwait(false);
        var files = names.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var stat = await git.RunAsync(cwd, ["diff", "--numstat", .. range], cancellationToken).ConfigureAwait(false);
        if (EstimateBytes(stat.StandardOutput) > maxBytes)
        {
            return new BranchDiff(baseLabel, headLabel, files, null, Truncated: true);
        }

        var diff = await git.RunAsync(cwd, ["diff", "--no-color", "--no-ext-diff", .. range], cancellationToken).ConfigureAwait(false);
        return System.Text.Encoding.UTF8.GetByteCount(diff.StandardOutput) > maxBytes
            ? new BranchDiff(baseLabel, headLabel, files, null, Truncated: true)
            : new BranchDiff(baseLabel, headLabel, files, diff.StandardOutput.Length == 0 ? string.Empty : diff.StandardOutput + "\n", Truncated: false);
    }

    /// <summary>A lower bound on the diff size from <c>--numstat</c> (assume 10 bytes a changed line), to skip huge diffs early.</summary>
    internal static long EstimateBytes(string numstat) =>
        numstat.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split('\t'))
            .Sum(parts => (long.TryParse(parts[0], CultureInfo.InvariantCulture, out var added) ? added : 0)
                + (parts.Length > 1 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var removed) ? removed : 0)) * 10;

    public async Task<string> CheckoutDetachedAsync(Repository repository, string name, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return await WithRepoLockAsync(repository, async () =>
        {
            var clone = await EnsureCloneCoreAsync(repository, cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(GitOptions.Expand(options.Value.WorktreeRoot), Safe(repository.Name.Value), Safe(name));
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await git.RunAsync(clone, ["worktree", "add", "--detach", path, "origin/" + repository.BaseBranch], cancellationToken).ConfigureAwait(false);
            }

            return path;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> CheckoutCommitAsync(Repository repository, string name, string commit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!CommitId().IsMatch(commit ?? string.Empty))
        {
            throw new ArgumentException($"'{commit}' isn't a commit id.", nameof(commit));
        }

        return await WithRepoLockAsync(repository, async () =>
        {
            var clone = await EnsureCloneCoreAsync(repository, cancellationToken).ConfigureAwait(false);
            await git.RunAsync(clone, ["fetch", "--prune", "origin"], cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(GitOptions.Expand(options.Value.WorktreeRoot), Safe(repository.Name.Value), Safe(name));
            if (Directory.Exists(path))
            {
                await git.RunAsync(path, ["checkout", "--detach", "--force", commit!], cancellationToken).ConfigureAwait(false);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await git.RunAsync(clone, ["worktree", "add", "--detach", path, commit!], cancellationToken).ConfigureAwait(false);
            }

            return path;
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> MergeAsync(string path, string reference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        if (reference.StartsWith('-'))
        {
            throw new GitException($"'{reference}' isn't a branch.");
        }

        // Exit code 1 is "conflicts"; the files are then listed as unmerged.
        await git.RunAsync(path, ["merge", "--no-ff", "--no-commit", "--no-edit", reference], cancellationToken, throwOnError: false).ConfigureAwait(false);
        var unmerged = await git.RunAsync(path, ["diff", "--name-only", "--diff-filter=U"], cancellationToken).ConfigureAwait(false);
        return unmerged.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<IReadOnlyList<string>> ConflictMarkersAsync(string path, IReadOnlyList<string> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            return [];
        }

        var found = await git.RunAsync(path, ["grep", "--untracked", "-l", "-e", "^<<<<<<< ", "--", .. files], cancellationToken, throwOnError: false).ConfigureAwait(false);
        return found.ExitCode == 0 ? found.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }

    /// <summary>The most of a refusing hook's output kept (its end, where the errors usually are).</summary>
    internal const int MaxHookOutput = 8 * 1024;

    public async Task<string?> CommitAllAsync(string path, string message, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await git.RunAsync(path, ["add", "--all"], cancellationToken).ConfigureAwait(false);
        var staged = await git.RunAsync(path, ["diff", "--cached", "--quiet"], cancellationToken, throwOnError: false).ConfigureAwait(false);
        if (staged.ExitCode == 0)
        {
            return null;   // nothing changed
        }

        // The repository's hooks run (in git's environment, without agentd's settings); what they print is the reason they refused.
        var commit = await git.RunAsync(path, ["commit", "-m", message], cancellationToken, throwOnError: false).ConfigureAwait(false);
        if (commit.ExitCode != 0)
        {
            var output = string.Join('\n', new[] { commit.StandardOutput, commit.StandardError }.Where(o => o.Length > 0));
            throw new CommitRefusedException($"The commit was refused ({commit.ExitCode}).", output.Length > MaxHookOutput ? output[^MaxHookOutput..] : output);
        }

        return (await git.RunAsync(path, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false)).StandardOutput;
    }

    public async Task<string> HeadCommitAsync(WorktreePath worktree, CancellationToken cancellationToken) =>
        (await git.RunAsync(worktree.Value, ["rev-parse", "HEAD"], cancellationToken).ConfigureAwait(false)).StandardOutput;

    public async Task PushHeadAsync(string path, string branch, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var name = (branch ?? string.Empty).Trim().Replace("refs/heads/", string.Empty, StringComparison.Ordinal);
        var valid = await git.RunAsync(path, ["check-ref-format", "--branch", name], cancellationToken, throwOnError: false).ConfigureAwait(false);
        if (name.Length == 0 || name.StartsWith('-') || valid.ExitCode != 0)
        {
            throw new GitException($"'{branch}' isn't a branch name.");
        }

        await git.RunAsync(path, BuildPushHeadArgs(name), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>HEAD onto an existing branch. Deliberately no force: a branch that moved on refuses it.</summary>
    internal static IReadOnlyList<string> BuildPushHeadArgs(string branch) => ["push", "origin", $"HEAD:refs/heads/{branch}"];

    /// <summary>Push arguments. There is deliberately no way to request a force push.</summary>
    internal static IReadOnlyList<string> BuildPushArgs(BranchName branch) => ["push", "--set-upstream", "origin", branch.Value];

    internal string ClonePathFor(Repository repository) =>
        Path.Combine(
            GitOptions.Expand(options.Value.RepositoriesRoot),
            Safe(repository.AzureDevOps.Organization),
            Safe(repository.AzureDevOps.Project),
            Safe(repository.AzureDevOps.Name) + ".git");

    internal string WorktreePathFor(Repository repository, WorkItemId workItem) =>
        Path.Combine(GitOptions.Expand(options.Value.WorktreeRoot), Safe(repository.Name.Value), $"wi-{workItem}");

    private async Task<string> EnsureCloneCoreAsync(Repository repository, CancellationToken ct)
    {
        var clone = ClonePathFor(repository);
        if (!Directory.Exists(Path.Combine(clone, "objects")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(clone)!);
            await git.RunAsync(null, ["clone", "--bare", "--", git.Remote(repository.RemoteUrl), clone], ct).ConfigureAwait(false);
            // Remote-tracking refs (origin/*) so worktrees can start from origin/<base>.
            await git.RunAsync(clone, ["config", "remote.origin.fetch", "+refs/heads/*:refs/remotes/origin/*"], ct).ConfigureAwait(false);
            await git.RunAsync(clone, ["config", "user.name", options.Value.CommitName], ct).ConfigureAwait(false);
            await git.RunAsync(clone, ["config", "user.email", options.Value.CommitEmail], ct).ConfigureAwait(false);
        }

        await EnableWorktreeConfigAsync(clone, ct).ConfigureAwait(false);
        await UseRemoteAsync(clone, git.Remote(repository.RemoteUrl), ct).ConfigureAwait(false);
        await git.RunAsync(clone, ["fetch", "--prune", "origin"], ct).ConfigureAwait(false);
        return clone;
    }

    /// <summary>A clone made over SSH moves to the address agentd uses now (Azure DevOps over HTTPS), and back if that's turned off.</summary>
    private async Task UseRemoteAsync(string clone, string url, CancellationToken ct)
    {
        var current = await git.RunAsync(clone, ["config", "--get", "remote.origin.url"], ct, throwOnError: false).ConfigureAwait(false);
        if (current.StandardOutput != url)
        {
            await git.RunAsync(clone, ["remote", "set-url", "origin", url], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lets each worktree have its own commit author (<see cref="SetCommitAuthorAsync"/>). With per-worktree config on,
    /// <c>core.bare</c> must move to the clone's own <c>config.worktree</c>, or every worktree would think it's bare. The
    /// order keeps running worktrees working at every step: bareness is detected anyway while it's unset.
    /// </summary>
    private async Task EnableWorktreeConfigAsync(string clone, CancellationToken ct)
    {
        var on = await git.RunAsync(clone, ["config", "--bool", "--get", "extensions.worktreeConfig"], ct, throwOnError: false).ConfigureAwait(false);
        if (on.StandardOutput == "true")
        {
            return;
        }

        await git.RunAsync(clone, ["config", "--file", Path.Combine(clone, "config.worktree"), "core.bare", "true"], ct).ConfigureAwait(false);
        await git.RunAsync(clone, ["config", "--unset", "core.bare"], ct, throwOnError: false).ConfigureAwait(false);
        await git.RunAsync(clone, ["config", "extensions.worktreeConfig", "true"], ct).ConfigureAwait(false);
    }

    private async Task<T> WithRepoLockAsync<T>(Repository repository, Func<Task<T>> action, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(ClonePathFor(repository), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Safe(string segment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(segment.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim('.', ' ');
        return cleaned.Length == 0 ? "_" : cleaned;
    }

    /// <summary>A full or abbreviated commit id: nothing else ever reaches git as a revision here.</summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[0-9a-f]{7,40}$")]
    private static partial System.Text.RegularExpressions.Regex CommitId();
}
