#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    public sealed partial class StashCommands
    {
        /// <summary>Applies a stash and keeps it in the list. Runs the same checks as <see cref="ApplyAsync(StashEntry, StashApplyOptions, CancellationToken)"/>.</summary>
        /// <param name="index">Position in the list as it is now (0 = newest).</param>
        /// <param name="restoreIndex">Also restore which changes were staged.</param>
        public Task<StashResult> ApplyAsync(int index = 0, bool restoreIndex = false, CancellationToken cancellationToken = default)
            => ApplyOrPopAtAsync(index, false, restoreIndex, cancellationToken);

        /// <summary>Applies a stash and removes it from the list (it is kept when the apply produced conflicts).</summary>
        /// <inheritdoc cref="ApplyAsync(int, bool, CancellationToken)"/>
        public Task<StashResult> PopAsync(int index = 0, bool restoreIndex = false, CancellationToken cancellationToken = default)
            => ApplyOrPopAtAsync(index, true, restoreIndex, cancellationToken);

        /// <summary>Applies the given stash, wherever it is in the list now, and keeps it.</summary>
        /// <remarks>
        /// Before git changes anything, the apply is refused (and nothing on disk changes) when:
        /// <list type="bullet">
        /// <item>unmerged files exist, a merge, rebase, cherry-pick or revert is in progress, or an earlier stash apply that
        /// stopped on conflicts hasn't been finished or undone: <see cref="StashStatus.Failed"/>;</item>
        /// <item>an untracked file of the stash already exists: <see cref="StashStatus.UntrackedFilesWouldBeOverwritten"/>;</item>
        /// <item>files the stash changes have unstaged or untracked local changes (unless
        /// <see cref="StashApplyOptions.MergeWithLocalChanges"/>): <see cref="StashStatus.LocalChangesWouldBeOverwritten"/>.</item>
        /// </list>
        /// <see cref="StashResult.Paths"/> lists the blocking files. When the apply stops with
        /// <see cref="StashStatus.Conflicts"/>, FlexGit records it: see <see cref="GetApplyInProgressAsync"/>,
        /// <see cref="FinishApplyAsync"/> and <see cref="UndoApplyAsync"/>. Cancellation is honoured until git starts changing files.
        /// </remarks>
        /// <exception cref="ArgumentException">Both <see cref="StashApplyOptions.RestoreIndex"/> and <see cref="StashApplyOptions.MergeWithLocalChanges"/> are set.</exception>
        public Task<StashResult> ApplyAsync(StashEntry stash, StashApplyOptions? options = null, CancellationToken cancellationToken = default)
            => ApplyOrPopEntryAsync(stash, false, options, cancellationToken);

        /// <summary>
        /// Applies the given stash, wherever it is in the list now, and drops it unless the apply produced conflicts.
        /// Runs the same checks as <see cref="ApplyAsync(StashEntry, StashApplyOptions, CancellationToken)"/>.
        /// </summary>
        /// <exception cref="ArgumentException">Both <see cref="StashApplyOptions.RestoreIndex"/> and <see cref="StashApplyOptions.MergeWithLocalChanges"/> are set.</exception>
        public Task<StashResult> PopAsync(StashEntry stash, StashApplyOptions? options = null, CancellationToken cancellationToken = default)
            => ApplyOrPopEntryAsync(stash, true, options, cancellationToken);

        /// <summary>
        /// Creates a branch at the stash's base commit, switches to it, applies the stash there with its staged changes and
        /// drops it (<c>git stash branch</c>). Requires no tracked local changes, so it can't stop half-applied.
        /// </summary>
        /// <returns>
        /// <see cref="StashStatus.Succeeded"/>, <see cref="StashStatus.LocalChangesWouldBeOverwritten"/> (tracked local
        /// changes, or untracked files the checkout would overwrite), <see cref="StashStatus.UntrackedFilesWouldBeOverwritten"/>,
        /// <see cref="StashStatus.NotFound"/>, <see cref="StashStatus.AlreadyExists"/> or <see cref="StashStatus.Failed"/>.
        /// Nothing changes unless it succeeds.
        /// </returns>
        /// <exception cref="ArgumentException"><paramref name="branchName"/> is empty or starts with '-'.</exception>
        public async Task<StashResult> BranchAsync(string branchName, StashEntry stash, CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(branchName, nameof(branchName));
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var list = await ReadListAsync(cancellationToken).ConfigureAwait(false);
                var position = list.FindIndex(e => e.Sha == stash.Sha);
                if (position < 0)
                    return NotFound(stash.Sha);
                var entry = list[position];

                var (refusal, status) = await CheckStateAsync(entry, cancellationToken).ConfigureAwait(false);
                if (refusal != null)
                    return refusal;

                if (await Context.TryRevParseAsync("refs/heads/" + branchName, cancellationToken).ConfigureAwait(false) != null)
                    return new StashResult(StashStatus.AlreadyExists, $"A branch named '{branchName}' already exists.", null, entry);

                var tracked = status.Entries.Where(e => !e.IsUntracked && !e.IsIgnored).Select(e => e.Path).ToList();
                if (tracked.Count > 0)
                    return new StashResult(StashStatus.LocalChangesWouldBeOverwritten,
                        "Commit, stash or discard your local changes before creating a branch from a stash.", null, entry, tracked);

                // What the checkout of the base commit adds and removes.
                var head = status.HeadSha ?? await Context.ReadEmptyTreeAsync(cancellationToken).ConfigureAwait(false);
                var checkout = await ReadNameStatusAsync(head, BaseRevision(entry), cancellationToken).ConfigureAwait(false);
                var removedByCheckout = new HashSet<string>(checkout.Where(c => c.Change == DiffChangeKind.Deleted).Select(c => c.Path), StringComparer.Ordinal);
                var addedByCheckout = checkout.Where(c => c.Change == DiffChangeKind.Added).Select(c => c.Path).ToList();

                if (entry.HasUntrackedFiles)
                {
                    var untrackedFiles = await ReadTreePathsAsync(entry.Sha + "^3", cancellationToken).ConfigureAwait(false);
                    var clashes = untrackedFiles.Where(p => !removedByCheckout.Contains(p) && PathExists(p)).ToList();
                    if (clashes.Count > 0)
                        return UntrackedClash(entry, clashes);
                }

                var blocking = Overlapping(status.Untracked.Select(e => e.Path), addedByCheckout);
                if (blocking.Count > 0)
                    return new StashResult(StashStatus.LocalChangesWouldBeOverwritten,
                        "Untracked files would be overwritten by checking out the stash's base commit.", null, entry, blocking);

                var result = await Context.RunAsync(Context.Request("stash", "branch", branchName, StashRef(position)), cancellationToken)
                    .ConfigureAwait(false);
                if (result.Succeeded)
                    return new StashResult(StashStatus.Succeeded, $"Created branch '{branchName}' from the stash.", null, entry);

                var after = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.No }, CancellationToken.None).ConfigureAwait(false);
                if (after.HasConflicts)
                    return new StashResult(StashStatus.Conflicts, "Applying the stash produced conflicts.", result.ToError(), entry,
                        after.Conflicted.Select(e => e.Path).ToList());
                var error = result.ToError();
                var mapped = error.Kind switch
                {
                    GitErrorKind.AlreadyExists => StashStatus.AlreadyExists,
                    GitErrorKind.LocalChangesWouldBeOverwritten => StashStatus.LocalChangesWouldBeOverwritten,
                    GitErrorKind.NotFound => StashStatus.NotFound,
                    _ => StashStatus.Failed
                };
                return new StashResult(mapped, error.Message, error, entry);
            }
        }

        private Task<StashResult> ApplyOrPopAtAsync(int index, bool pop, bool restoreIndex, CancellationToken cancellationToken)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            return ApplyOrPopCoreAsync(null, index, pop, new StashApplyOptions { RestoreIndex = restoreIndex }, cancellationToken);
        }

        private Task<StashResult> ApplyOrPopEntryAsync(StashEntry stash, bool pop, StashApplyOptions? options, CancellationToken cancellationToken)
        {
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));
            return ApplyOrPopCoreAsync(stash.Sha, 0, pop, options ?? new StashApplyOptions(), cancellationToken);
        }

        private async Task<StashResult> ApplyOrPopCoreAsync(string? sha, int index, bool pop, StashApplyOptions options, CancellationToken cancellationToken)
        {
            if (options.RestoreIndex && options.MergeWithLocalChanges)
                throw new ArgumentException("RestoreIndex and MergeWithLocalChanges can't be combined.", nameof(options));
            var verb = pop ? "pop" : "apply";

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var list = await ReadListAsync(cancellationToken).ConfigureAwait(false);
                var position = sha != null ? list.FindIndex(e => e.Sha == sha) : index < list.Count ? index : -1;
                if (position < 0)
                    return NotFound(sha);
                var entry = list[position];

                var (refusal, status) = await CheckStateAsync(entry, cancellationToken).ConfigureAwait(false);
                if (refusal != null)
                    return refusal;

                var paths = await ReadStashPathsAsync(entry, options.RestoreIndex, cancellationToken).ConfigureAwait(false);
                var clashes = paths.Untracked.Where(PathExists).ToList();
                if (clashes.Count > 0)
                    return UntrackedClash(entry, clashes);

                // Paths whose working tree differs from the index, untracked files included.
                var localChanges = new HashSet<string>(status.Entries
                    .Where(e => e.IsUntracked || (!e.IsIgnored && !e.IsConflicted && e.WorkTreeStatus != FileStatus.Unmodified))
                    .Select(e => e.Path), StringComparer.Ordinal);
                var tracked = paths.Tracked.Select(e => e.Path).ToList();
                var overlap = Overlapping(localChanges, tracked);
                if (overlap.Count > 0 && !options.MergeWithLocalChanges)
                    return new StashResult(StashStatus.LocalChangesWouldBeOverwritten,
                        "Your local changes to these files would be overwritten. Commit, stash or discard them, or merge the stash into them.",
                        null, entry, overlap);

                var touched = tracked.Concat(paths.Untracked).Concat(overlap).Distinct(StringComparer.Ordinal)
                    .OrderBy(p => p, StringComparer.Ordinal).ToList();
                // Only paths whose working tree differs from the index need a snapshot of their own; the others are their
                // index entries. A file the stash adds can also exist on disk as an ignored file, which status doesn't list.
                var added = new HashSet<string>(paths.Tracked.Where(e => e.Change == DiffChangeKind.Added).Select(e => e.Path), StringComparer.Ordinal);
                var snapshot = touched.Where(p => localChanges.Contains(p) || (added.Contains(p) && PathExists(p))).ToList();
                var backup = await CreateBackupTreesAsync(snapshot, cancellationToken).ConfigureAwait(false);

                // From here on git changes files: finish consistently even if cancellation is requested.
                var none = CancellationToken.None;
                var staged = options.MergeWithLocalChanges && overlap.Count > 0;
                if (staged)
                {
                    // git merges stashes against the index and refuses files with unstaged changes: stage the overlap first,
                    // so the local version is "ours" (untracked files too, so add/add becomes a normal conflict).
                    var add = Context.Request("add", "--all");
                    GitContext.AddPathspecsViaStdin(add, overlap);
                    await Context.RunCheckedAsync(add, none).ConfigureAwait(false);
                }

                var request = Context.Request("stash", verb, "--quiet");
                request.AddIf(options.RestoreIndex, "--index");
                request.Add(StashRef(position));
                var result = await Context.RunAsync(request, none).ConfigureAwait(false);

                if (result.Succeeded)
                {
                    if (staged)
                        await RestoreIndexEntriesAsync(backup.IndexTree, overlap, none).ConfigureAwait(false);
                    return new StashResult(StashStatus.Succeeded, $"Stash {verb} succeeded.", null, entry);
                }

                // Conflicts are reported with exit code 1 and leave unmerged entries.
                var after = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.No }, none).ConfigureAwait(false);
                if (after.HasConflicts)
                {
                    var recorded = await TryWriteRecordAsync(entry.Sha, pop, options.MergeWithLocalChanges, status.HeadSha,
                        backup.IndexTree, backup.WorktreeTree, touched).ConfigureAwait(false);
                    var message = "Applying the stash produced conflicts. Resolve them, then finish or undo the apply.";
                    if (!recorded)
                        message = "Applying the stash produced conflicts. The undo data could not be saved.";
                    return new StashResult(StashStatus.Conflicts, message, result.ToError(), entry, after.Conflicted.Select(e => e.Path).ToList());
                }

                if (staged)
                    await RestoreIndexEntriesAsync(backup.IndexTree, overlap, none).ConfigureAwait(false);
                var failure = Failure(result, entry);
                return failure.Status == StashStatus.Conflicts ? new StashResult(StashStatus.Failed, failure.Message, failure.Error, entry) : failure;
            }
        }

        /// <summary>
        /// Refusals shared by apply, pop and branch: an operation in progress, unmerged files, or a live stash apply record.
        /// Returns the status (untracked files listed one by one) for the later checks. Caller holds the lock.
        /// </summary>
        private async Task<(StashResult? Refusal, RepositoryStatus Status)> CheckStateAsync(StashEntry entry, CancellationToken cancellationToken)
        {
            var state = RepositoryStateDetector.Detect(Context.GitDirectory);
            var operation = state switch
            {
                RepositoryState.Merging => "a merge",
                RepositoryState.Rebasing => "a rebase",
                RepositoryState.CherryPicking => "a cherry-pick",
                RepositoryState.Reverting => "a revert",
                _ => null
            };
            var status = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
            if (operation != null)
                return (new StashResult(StashStatus.Failed, $"Can't apply a stash while {operation} is in progress. Finish or abort it first.", null, entry), status);
            if (status.HasConflicts)
                return (new StashResult(StashStatus.Failed, "Can't apply a stash while there are unmerged files. Resolve them first.", null, entry), status);
            if (await ReadLiveRecordAsync(status, cancellationToken).ConfigureAwait(false) != null)
                return (new StashResult(StashStatus.Failed,
                    "An earlier stash apply that stopped on conflicts is still in progress. Finish or undo it first.", null, entry), status);
            return (null, status);
        }

        /// <summary>
        /// The tracked paths a stash changes (base to stash, plus base to its index with --index; renames as delete + add) and
        /// its untracked files. Caller holds the lock.
        /// </summary>
        private async Task<(List<NameStatusEntry> Tracked, List<string> Untracked)> ReadStashPathsAsync(StashEntry entry, bool includeIndex,
            CancellationToken cancellationToken)
        {
            var baseRevision = BaseRevision(entry);
            var tracked = await ReadNameStatusAsync(baseRevision, entry.Sha, cancellationToken).ConfigureAwait(false);
            if (includeIndex)
            {
                var known = new HashSet<string>(tracked.Select(e => e.Path), StringComparer.Ordinal);
                tracked.AddRange((await ReadNameStatusAsync(baseRevision, entry.Sha + "^2", cancellationToken).ConfigureAwait(false))
                    .Where(e => known.Add(e.Path)));
            }
            var untracked = entry.HasUntrackedFiles
                ? await ReadTreePathsAsync(entry.Sha + "^3", cancellationToken).ConfigureAwait(false)
                : new List<string>();
            return (tracked, untracked);
        }

        /// <summary>Name and status of the paths that differ between two trees, without rename detection. Caller holds the lock.</summary>
        private async Task<List<NameStatusEntry>> ReadNameStatusAsync(string from, string to, CancellationToken cancellationToken)
        {
            var request = Context.Request("diff-tree", "-r", "-z", "--name-status", "--no-renames", "--no-commit-id", from, to);
            request.ReadOnly = true;
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return StashParser.ParseNameStatus(result.StandardOutput);
        }

        /// <summary>Restores these index entries from a tree; paths missing from it leave the index. Caller holds the lock.</summary>
        private async Task RestoreIndexEntriesAsync(string tree, IReadOnlyCollection<string> repositoryPaths, CancellationToken cancellationToken)
        {
            if (repositoryPaths.Count == 0)
                return;
            var reset = Context.Request("reset", "--quiet", tree);
            GitContext.AddPathspecsViaStdin(reset, repositoryPaths);
            await Context.RunCheckedAsync(reset, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// The local paths that collide with <paramref name="others"/>: the same path, or one is a folder of the other
        /// (a local file "a" blocks "a/b" and the other way round).
        /// </summary>
        private static List<string> Overlapping(IEnumerable<string> localPaths, IEnumerable<string> others)
        {
            var otherPaths = new HashSet<string>(others, StringComparer.Ordinal);
            var otherFolders = new HashSet<string>(otherPaths.SelectMany(ParentFolders), StringComparer.Ordinal);
            return localPaths
                .Where(p => otherPaths.Contains(p) || otherFolders.Contains(p) || ParentFolders(p).Any(otherPaths.Contains))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }

        private static IEnumerable<string> ParentFolders(string path)
        {
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
                yield return path.Substring(0, slash);
        }

        private static StashResult UntrackedClash(StashEntry entry, List<string> clashes) =>
            new StashResult(StashStatus.UntrackedFilesWouldBeOverwritten,
                "Untracked files of the stash already exist. Move or delete them first.", null, entry,
                clashes.OrderBy(p => p, StringComparer.Ordinal).ToList());

        /// <summary>A file, folder or link exists at this repository path (also a broken link).</summary>
        private bool PathExists(string repositoryPath)
        {
            try
            {
                File.GetAttributes(_repository.GetFullPath(repositoryPath));
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return true; // something is there, it just can't be read
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is NotSupportedException)
            {
                return false; // FileNotFoundException, DirectoryNotFoundException (a parent is missing or is a file), invalid name
            }
        }
    }
}
