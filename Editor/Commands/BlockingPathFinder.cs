#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    /// <summary>
    /// Works out which local files block a merge or rebase that git refused with "would be overwritten" (git lists them
    /// only as text). Runs after the refusal, so it never decides whether the operation may run. Caller holds the lock.
    /// </summary>
    internal static class BlockingPathFinder
    {
        /// <param name="head">HEAD before the merge (null on a branch without commits).</param>
        /// <param name="revision">The commit being merged.</param>
        /// <param name="fastForward">The merge is a checkout of <paramref name="revision"/> (fast-forward, also with --squash).</param>
        /// <param name="includeIgnored">
        /// Also list ignored files at paths the merge writes: git said untracked files are in the way, and git's older merge
        /// strategy ("recursive", the default before 2.34) refuses to overwrite ignored files too.
        /// </param>
        public static async Task<(List<string> Untracked, List<string> LocalChanges)> ForMergeAsync(GitContext context, string? head,
            string revision, bool fastForward, bool includeIgnored, CancellationToken cancellationToken)
        {
            var status = await context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
            var from = head ?? await context.ReadEmptyTreeAsync(cancellationToken).ConfigureAwait(false);

            var changed = new HashSet<string>(StringComparer.Ordinal);
            var bases = fastForward ? new List<string>() : await ReadMergeBasesAsync(context, from, revision, cancellationToken).ConfigureAwait(false);
            if (bases.Count == 0)
                bases.Add(from);
            foreach (var mergeBase in bases)
                changed.UnionWith(await ReadChangedPathsAsync(context, mergeBase, revision, cancellationToken).ConfigureAwait(false));

            var tracked = status.Entries.Where(e => !e.IsUntracked && !e.IsIgnored && !e.IsConflicted).ToList();
            // A merge that isn't a fast-forward needs an index without staged changes, wherever they are.
            var blockingLocal = fastForward ? new List<string>() : tracked.Where(e => e.IsStaged).SelectMany(PathsOf).ToList();
            blockingLocal.AddRange(PathSets.Overlapping(tracked.SelectMany(PathsOf), changed));
            var untracked = UntrackedOverlapping(status, changed);
            if (includeIgnored)
                untracked = Sorted(untracked.Concat(await IgnoredInTheWayAsync(context, status, changed, cancellationToken).ConfigureAwait(false)));
            return (untracked, Sorted(blockingLocal));
        }

        /// <summary>
        /// Ignored files at the given paths (<c>check-ignore</c> skips tracked files, so paths without a status entry that are on
        /// disk are either clean tracked files or ignored ones).
        /// </summary>
        private static async Task<List<string>> IgnoredInTheWayAsync(GitContext context, RepositoryStatus status, IEnumerable<string> changed,
            CancellationToken cancellationToken)
        {
            var listed = new HashSet<string>(status.Entries.Select(e => e.Path), StringComparer.Ordinal);
            var candidates = changed
                .Where(p => !listed.Contains(p) && File.Exists(Path.Combine(context.WorkingDirectory, p.Replace('/', Path.DirectorySeparatorChar))))
                .ToList();
            if (candidates.Count == 0)
                return new List<string>();
            var request = context.Request("check-ignore", "-z", "--stdin");
            request.ReadOnly = true;
            request.StandardInput = UndoSupport.NulTerminated(candidates);
            var result = await context.RunAsync(request, cancellationToken).ConfigureAwait(false);
            return result.ExitCode == 0 ? StashParser.SplitNul(result.StandardOutput) : new List<string>(); // exit code 1: none is ignored
        }

        /// <param name="head">HEAD before the rebase.</param>
        /// <param name="target">The commit the rebase checks out first (its --onto, else the upstream).</param>
        /// <param name="autoStash">Tracked changes are stashed, so they don't block.</param>
        public static async Task<(List<string> Untracked, List<string> LocalChanges)> ForRebaseAsync(GitContext context, string head,
            string target, bool autoStash, CancellationToken cancellationToken)
        {
            var status = await context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
            var changed = new HashSet<string>(await ReadChangedPathsAsync(context, head, target, cancellationToken).ConfigureAwait(false), StringComparer.Ordinal);
            // A rebase refuses any uncommitted change to tracked files.
            var local = autoStash
                ? new List<string>()
                : status.Entries.Where(e => !e.IsUntracked && !e.IsIgnored).SelectMany(PathsOf).ToList();
            return (UntrackedOverlapping(status, changed), Sorted(local));
        }

        private static List<string> UntrackedOverlapping(RepositoryStatus status, IEnumerable<string> changed) =>
            PathSets.Overlapping(status.Untracked.Select(e => e.Path), changed);

        private static IEnumerable<string> PathsOf(StatusEntry entry) =>
            entry.OriginalPath != null ? new[] { entry.Path, entry.OriginalPath } : new[] { entry.Path };

        private static List<string> Sorted(IEnumerable<string> paths) =>
            paths.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();

        private static async Task<List<string>> ReadMergeBasesAsync(GitContext context, string head, string revision, CancellationToken cancellationToken)
        {
            var request = context.Request("merge-base", "--all", head, revision);
            request.ReadOnly = true;
            var result = await context.RunAsync(request, cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? RefParser.SplitLines(result.StandardOutput).Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : new List<string>();
        }

        /// <summary>Every path that differs between two trees (no rename detection).</summary>
        internal static async Task<List<string>> ReadChangedPathsAsync(GitContext context, string from, string to, CancellationToken cancellationToken)
        {
            var request = context.Request("diff-tree", "-r", "-z", "--name-only", "--no-renames", "--no-commit-id", from, to);
            request.ReadOnly = true;
            var result = await context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return StashParser.SplitNul(result.StandardOutput).ToList();
        }
    }
}
