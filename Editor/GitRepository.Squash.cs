#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    public sealed partial class GitRepository
    {
        /// <summary>Shared ref namespace (visible to gc from every worktree) that keeps each worktree's squash undo data reachable.</summary>
        internal const string SquashBackupRefPrefix = "refs/flexgit/squash-merge-backup/";

        private UndoSupport SquashUndo { get; }

        /// <summary>
        /// Commits git's prepared squash message without the comment lines git adds after conflicts ("# Conflicts:"). The
        /// squashed commits' messages are indented in it, so none of their lines is taken for a comment.
        /// </summary>
        private const string SquashMessageCleanup = "--cleanup=strip";

        /// <summary>
        /// Returns the squash merge whose result isn't committed yet (<see cref="RepositoryState.SquashMerging"/>), or null.
        /// A squash is pending while git's message file exists, no other operation is in progress and some of the result is in
        /// the index (a path the squash touched is staged or unmerged). When FlexGit didn't start the squash, or HEAD moved since,
        /// any staged or unmerged path counts, and <see cref="SquashMergeInfo.CanUndo"/> is false. Once FlexGit has seen nothing
        /// of the squash left (all of it discarded or unstaged), its message file is a leftover and stays ignored.
        /// </summary>
        public async Task<SquashMergeInfo?> GetSquashMergeAsync(CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var status = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
                var record = status.State == RepositoryState.SquashMerging ? SquashMergeDetector.CurrentRecord(GitDirectory, status) : null;
                if (record == null)
                    await ClearSquashRecordAsync(CancellationToken.None).ConfigureAwait(false);
                if (status.State != RepositoryState.SquashMerging)
                    return null;

                var conflicted = status.Conflicted.Select(e => e.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
                var paths = record != null
                    ? record.Paths
                    : status.Entries.Where(e => e.IsStaged || e.IsConflicted)
                        .SelectMany(e => e.OriginalPath != null ? new[] { e.Path, e.OriginalPath } : new[] { e.Path })
                        .Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
                return new SquashMergeInfo(record?.Revision, record?.RevisionSha, ReadSquashMessage(), conflicted, paths, record != null);
            }
        }

        /// <summary>
        /// Undoes the pending squash merge FlexGit started: puts the index entry and the working-tree file of every path the
        /// squash touched back as they were before it (files it added are deleted, conflicted files restored, overwritten ignored
        /// files come back) and removes git's squash and merge message files. Other paths are left alone, so changes made
        /// before the squash, or since on other files, survive.
        /// </summary>
        /// <returns>
        /// <see cref="MergeStatus.Aborted"/>, or, with nothing changed:
        /// <see cref="MergeStatus.LocalChangesWouldBeOverwritten"/> with <see cref="MergeResult.BlockingLocalChanges"/> when touched
        /// files were changed since the squash (they're neither the squash result nor what was there before);
        /// <see cref="MergeStatus.UntrackedFilesWouldBeOverwritten"/> with <see cref="MergeResult.BlockingUntrackedFiles"/> when
        /// restoring would delete files the squash doesn't touch; <see cref="MergeStatus.NoMergeInProgress"/> when no squash is
        /// pending; <see cref="MergeStatus.Failed"/> when FlexGit didn't start it or its undo data is gone.
        /// </returns>
        public async Task<MergeResult> UndoSquashMergeAsync(CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var status = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
                var head = status.HeadSha;
                if (status.State != RepositoryState.SquashMerging)
                {
                    await ClearSquashRecordAsync(CancellationToken.None).ConfigureAwait(false);
                    return new MergeResult(MergeStatus.NoMergeInProgress, "There is no squash merge to undo.", head, null);
                }
                var record = SquashMergeDetector.CurrentRecord(GitDirectory, status);
                if (record == null)
                    return new MergeResult(MergeStatus.Failed,
                        "This squash merge wasn't started by FlexGit, so it can't be undone safely. Discard its changes instead.", head, null);
                if (!await SquashUndo.ObjectsExistAsync(new[] { record.IndexTree, record.WorktreeTree, record.ResultTree }, cancellationToken).ConfigureAwait(false))
                    return new MergeResult(MergeStatus.Failed, "The undo data of the squash merge is missing.", head, null);

                var changed = await FindChangedSinceSquashAsync(record, status, cancellationToken).ConfigureAwait(false);
                if (changed.Count > 0)
                    return new MergeResult(MergeStatus.LocalChangesWouldBeOverwritten,
                        "These files were changed after the squash merge, and undoing it would discard that. Commit, stash or discard those changes first.",
                        head, null, null, changed);

                var touched = record.Paths;
                var inSnapshot = await SquashUndo.ReadTreePathsAsync(record.WorktreeTree, touched, cancellationToken).ConfigureAwait(false);
                var blocking = SquashUndo.FindUndoBlockers(touched.Where(inSnapshot.Contains).ToList(), touched);
                if (blocking.Count > 0)
                    return new MergeResult(MergeStatus.UntrackedFilesWouldBeOverwritten,
                        "Undoing the squash merge would delete these files, which the squash merge doesn't touch. Move them first.", head, null, blocking);

                var none = CancellationToken.None;
                await SquashUndo.RestoreIndexEntriesAsync(record.IndexTree, touched, none).ConfigureAwait(false);
                await SquashUndo.RestoreWorktreeAsync(record.WorktreeTree, touched, inSnapshot, "a squash merge", none).ConfigureAwait(false);
                foreach (var name in new[] { "SQUASH_MSG", "MERGE_MSG", "MERGE_RR" })
                    UndoSupport.TryDeleteFile(Path.Combine(GitDirectory, name));
                await Context.RunAsync(Context.Request("update-ref", "-d", "AUTO_MERGE"), none).ConfigureAwait(false);
                await ClearSquashRecordAsync(none).ConfigureAwait(false);
                return new MergeResult(MergeStatus.Aborted, "The squash merge was undone.", head, null);
            }
        }

        /// <summary>
        /// The touched paths whose index entry or file is neither the squash result nor what was there before: undoing would
        /// lose those changes. Sorted. Reads from disk only the files <paramref name="status"/> (whole repository, untracked
        /// files listed one by one) shows as changed, unmerged ones, and files the index doesn't have. Caller holds the lock.
        /// </summary>
        private async Task<List<string>> FindChangedSinceSquashAsync(SquashMergeRecord record, RepositoryStatus status, CancellationToken cancellationToken)
        {
            var changed = new SortedSet<string>(StringComparer.Ordinal);

            // Index: paths missing from the diff are as before the squash.
            var index = await ReadIndexStatesAsync(record.IndexTree, cancellationToken).ConfigureAwait(false);
            foreach (var path in record.Paths)
            {
                if (index.TryGetValue(path, out var state) && state != record.ResultIndex[path])
                    changed.Add(path);
            }

            // A folder where the squash left a file was made since (one the squash made, replacing a file, is its result).
            var folders = new HashSet<string>(record.Paths.Where(SquashUndo.IsFolder), StringComparer.Ordinal);
            var resultFiles = await SquashUndo.ReadTreePathsAsync(record.ResultTree, folders.ToList(), cancellationToken).ConfigureAwait(false);
            var foldersMadeSince = folders.Where(resultFiles.Contains).ToList();
            changed.UnionWith(foldersMadeSince);

            // The others are compared as trees: the current index entries, with the files that may differ from them read from disk.
            var compared = record.Paths.Except(foldersMadeSince, StringComparer.Ordinal).ToList();
            var inIndexBefore = await SquashUndo.ReadTreePathsAsync(record.IndexTree, compared.Where(p => !index.ContainsKey(p)).ToList(), cancellationToken)
                .ConfigureAwait(false);
            var changedOnDisk = new HashSet<string>(
                status.Entries.Where(e => e.IsConflicted || e.WorkTreeStatus != FileStatus.Unmodified).Select(e => e.Path), StringComparer.Ordinal);

            bool MayDifferFromIndex(string path)
            {
                if (folders.Contains(path))
                    return false; // not a file; its files are paths of their own
                if (changedOnDisk.Contains(path))
                    return true;
                if (index.TryGetValue(path, out var state))
                {
                    if (SquashMergeRecord.IsUnmerged(state))
                        return true; // no single entry stands for the file
                    if (state != SquashMergeRecord.Absent)
                        return false; // status shows no change, so the file is its index entry
                }
                else if (inIndexBefore.Contains(path))
                {
                    return false;
                }
                return SquashUndo.IsFileOrLink(path); // not in the index: a file there is ignored, which status doesn't list
            }

            var read = compared.Where(MayDifferFromIndex).ToList();
            var current = await SquashUndo.BuildTreeAsync(record.IndexTree,
                compared.Where(p => index.TryGetValue(p, out var state) && !SquashMergeRecord.IsUnmerged(state))
                    .Select(p => new KeyValuePair<string, string>(p, index[p])),
                read, cancellationToken).ConfigureAwait(false);

            var notResult = await BlockingPathFinder.ReadChangedPathsAsync(Context, record.ResultTree, current, cancellationToken).ConfigureAwait(false);
            var notBefore = new HashSet<string>(
                await BlockingPathFinder.ReadChangedPathsAsync(Context, record.WorktreeTree, current, cancellationToken).ConfigureAwait(false), StringComparer.Ordinal);
            changed.UnionWith(compared.Intersect(notResult, StringComparer.Ordinal).Where(notBefore.Contains));
            return changed.ToList();
        }

        /// <summary>
        /// Index states (<see cref="SquashMergeRecord.IndexStates"/>) of the paths whose index entries differ from
        /// <paramref name="tree"/>, unmerged ones with their stages. Intent-to-add entries (<c>git add -N</c>) aren't listed:
        /// <c>write-tree</c> leaves them out of the tree, but they aren't changes the squash made. Caller holds the lock.
        /// </summary>
        private async Task<Dictionary<string, string>> ReadIndexStatesAsync(string tree, CancellationToken cancellationToken)
        {
            var diff = Context.Request("diff-index", "--cached", "--raw", "-z", "--no-renames", "--ita-invisible-in-index", tree, "--");
            diff.ReadOnly = true;
            var diffOutput = (await Context.RunCheckedAsync(diff, cancellationToken).ConfigureAwait(false)).StandardOutput;
            var unmergedOutput = string.Empty;
            if (diffOutput.IndexOf(" U\0", StringComparison.Ordinal) >= 0)
            {
                var unmerged = Context.Request("ls-files", "-u", "-z");
                unmerged.ReadOnly = true;
                unmergedOutput = (await Context.RunCheckedAsync(unmerged, cancellationToken).ConfigureAwait(false)).StandardOutput;
            }
            return SquashMergeRecord.IndexStates(diffOutput, unmergedOutput);
        }

        /// <summary>
        /// The whole repository's status with untracked files listed one by one, or null (logged) when git can't read it; the
        /// squash merge then runs without undo data. Caller holds the lock.
        /// </summary>
        private async Task<RepositoryStatus?> TryReadStatusAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
            }
            catch (GitCommandException e)
            {
                Context.Options.Log(GitLogLevel.Warning, "Could not read the status before the squash merge; it can't be undone: " + e.Message);
                return null;
            }
        }

        /// <summary>The state before a squash merge: what its undo needs to restore.</summary>
        private sealed class SquashSnapshot
        {
            public SquashSnapshot(string head, string revisionSha, string indexTree, string worktreeTree)
            {
                Head = head;
                RevisionSha = revisionSha;
                IndexTree = indexTree;
                WorktreeTree = worktreeTree;
            }

            public string Head { get; }
            public string RevisionSha { get; }
            public string IndexTree { get; }
            public string WorktreeTree { get; }
        }

        /// <summary>
        /// Snapshots the index and the files a squash of <paramref name="revision"/> could overwrite without git refusing:
        /// files the revision adds that are on disk (ignored files, which git overwrites) and files with local changes. Null
        /// (logged) when there's nothing to undo against or the snapshot fails; the merge then runs without undo data. Only
        /// writes objects. Caller holds the lock.
        /// </summary>
        /// <param name="status">The whole repository's status, untracked files listed one by one.</param>
        private async Task<SquashSnapshot?> TrySnapshotForSquashAsync(string? head, string revision, RepositoryStatus status, CancellationToken cancellationToken)
        {
            if (head == null)
                return null;
            try
            {
                var revisionSha = await Context.TryRevParseAsync(revision, cancellationToken).ConfigureAwait(false);
                if (revisionSha == null)
                    return null;
                if (status.HasConflicts)
                    return null;

                var diff = Context.Request("diff-tree", "-r", "-z", "--name-status", "--no-renames", "--no-commit-id", head, revisionSha);
                diff.ReadOnly = true;
                var changes = StashParser.ParseNameStatus((await Context.RunCheckedAsync(diff, cancellationToken).ConfigureAwait(false)).StandardOutput);
                var withChanges = new HashSet<string>(status.Entries.Select(e => e.Path), StringComparer.Ordinal);
                var snapshot = changes
                    .Where(c => withChanges.Contains(c.Path) || (c.Change == DiffChangeKind.Added && SquashUndo.IsFileOrLink(c.Path)))
                    .Select(c => c.Path)
                    .ToList();
                var (indexTree, worktreeTree) = await SquashUndo.CreateBackupTreesAsync(snapshot, cancellationToken).ConfigureAwait(false);
                return new SquashSnapshot(head, revisionSha, indexTree, worktreeTree);
            }
            catch (Exception e) when (e is GitCommandException || e is IOException || e is UnauthorizedAccessException)
            {
                Context.Options.Log(GitLogLevel.Warning, "Could not snapshot before the squash merge; it can't be undone: " + e.Message);
                return null;
            }
        }

        /// <summary>
        /// After a squash merge that changed the index (staged or stopped on conflicts): saves the record that makes it
        /// detectable and undoable, or drops an older record when that fails. Caller holds the lock.
        /// </summary>
        private async Task RecordSquashAsync(SquashSnapshot? snapshot, string revision)
        {
            var none = CancellationToken.None;
            SquashMergeDetector.ForgetStale(GitDirectory);
            if (snapshot == null || !await TryWriteSquashRecordAsync(snapshot, revision, none).ConfigureAwait(false))
                await ClearSquashRecordAsync(none).ConfigureAwait(false);
        }

        private async Task<bool> TryWriteSquashRecordAsync(SquashSnapshot snapshot, string revision, CancellationToken cancellationToken)
        {
            try
            {
                var resultIndex = await ReadIndexStatesAsync(snapshot.IndexTree, cancellationToken).ConfigureAwait(false);
                if (resultIndex.Count == 0)
                    return false;
                // git just wrote the files of the merged paths from their index entries; only conflicted files are read.
                var conflicted = resultIndex.Where(p => SquashMergeRecord.IsUnmerged(p.Value) && !SquashUndo.IsFolder(p.Key))
                    .Select(p => p.Key).OrderBy(p => p, StringComparer.Ordinal).ToList();
                var resultTree = await SquashUndo.BuildTreeAsync(snapshot.IndexTree, resultIndex.Where(p => !SquashMergeRecord.IsUnmerged(p.Value)),
                    conflicted, cancellationToken).ConfigureAwait(false);
                var backup = await SquashUndo.WriteBackupCommitAsync(
                    new[] { ("index", snapshot.IndexTree), ("worktree", snapshot.WorktreeTree), ("result", resultTree) },
                    "FlexGit squash merge backup (undo data)", cancellationToken).ConfigureAwait(false);

                var record = new SquashMergeRecord(snapshot.Head, revision, snapshot.RevisionSha, backup, snapshot.IndexTree, snapshot.WorktreeTree,
                    resultTree, resultIndex);
                var path = SquashMergeDetector.RecordPath(GitDirectory);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllBytes(temporary, record.Serialize());
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temporary, path);
                return true;
            }
            catch (Exception e) when (e is GitCommandException || e is IOException || e is UnauthorizedAccessException)
            {
                Context.Options.Log(GitLogLevel.Warning, "Could not save the squash merge record; it can't be undone: " + e.Message);
                return false;
            }
        }

        /// <summary>Deletes the squash record and this worktree's backup ref (and orphaned ones), if there is a record. Caller holds the lock.</summary>
        internal async Task ClearSquashRecordAsync(CancellationToken cancellationToken)
        {
            var path = SquashMergeDetector.RecordPath(GitDirectory);
            if (!File.Exists(path))
                return;
            UndoSupport.TryDeleteFile(path);
            await SquashUndo.ClearBackupRefsAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Commits a pending squash merge with git's prepared message. Caller holds the lock.</summary>
        private async Task<MergeResult> CommitSquashAsync(RepositoryStatus status, CancellationToken cancellationToken)
        {
            if (status.HasConflicts)
                return new MergeResult(MergeStatus.Conflicts, "Resolve all conflicts before continuing.", status.HeadSha, null);
            var result = await Context.RunAsync(Context.Request("commit", "--no-edit", SquashMessageCleanup), cancellationToken).ConfigureAwait(false);
            var head = await Context.TryRevParseAsync("HEAD", cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                var error = result.ToError();
                return new MergeResult(MergeStatus.Failed, error.Message, head, error);
            }
            await ClearSquashRecordAsync(CancellationToken.None).ConfigureAwait(false);
            return new MergeResult(MergeStatus.Merged, $"Squash merge committed ({Short(head)}).", head, null);
        }

        private string ReadSquashMessage()
        {
            try
            {
                return File.ReadAllText(SquashMergeDetector.MessagePath(GitDirectory), new UTF8Encoding(false));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }
    }
}
