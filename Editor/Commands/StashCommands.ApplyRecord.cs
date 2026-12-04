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
    public sealed partial class StashCommands
    {
        /// <summary>Shared ref namespace (visible to gc from every worktree) that keeps each worktree's undo data reachable.</summary>
        internal const string BackupRefPrefix = "refs/flexgit/stash-apply-backup/";

        /// <summary>
        /// Returns the stash apply or pop that stopped on conflicts and can still be finished or undone, or null. The
        /// record survives restarts (it is stored in the git directory). It is dropped, and null returned, when it no
        /// longer applies: HEAD has moved since (for example the resolution was committed), or nothing of the apply is
        /// left (no unmerged files, and every touched path matches HEAD, for example after discarding everything).
        /// </summary>
        public async Task<StashApplyInProgress?> GetApplyInProgressAsync(CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = await ReadLiveRecordAsync(null, cancellationToken).ConfigureAwait(false);
                if (record == null)
                    return null;
                var stash = (await ReadListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(e => e.Sha == record.StashSha);
                return new StashApplyInProgress(record.StashSha, stash, record.WasPop, record.MergedWithLocalChanges, record.Paths);
            }
        }

        /// <summary>
        /// Undoes the stash apply in progress: restores the index and the working tree of every path the stash touches to
        /// what they were before the apply (files that were untracked become untracked again, files the stash created are
        /// deleted). Every other path is left alone, so edits made since the apply survive. The stash stays in the list.
        /// </summary>
        /// <returns><see cref="StashStatus.Succeeded"/>, or <see cref="StashStatus.NotFound"/> when there's no apply in progress.</returns>
        public async Task<StashResult> UndoApplyAsync(CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var record = await ReadLiveRecordAsync(null, cancellationToken).ConfigureAwait(false);
                if (record == null)
                    return new StashResult(StashStatus.NotFound, "There is no stash apply to undo.", null);
                var stash = (await ReadListAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(e => e.Sha == record.StashSha);

                if (!await _undo.ObjectsExistAsync(new[] { record.IndexTree, record.WorktreeTree }, cancellationToken).ConfigureAwait(false))
                    return new StashResult(StashStatus.Failed, "The undo data of the stash apply is missing.", null, stash);
                var inSnapshot = await _undo.ReadTreePathsAsync(record.WorktreeTree, record.Paths, cancellationToken).ConfigureAwait(false);
                var restore = record.Paths.Where(inSnapshot.Contains).ToList();

                var blocking = _undo.FindUndoBlockers(restore, record.Paths);
                if (blocking.Count > 0)
                    return new StashResult(StashStatus.Failed,
                        "Undoing the stash apply would delete these files, which the stash doesn't touch. Move them first.", null, stash, blocking);

                var none = CancellationToken.None;
                await _undo.RestoreIndexEntriesAsync(record.IndexTree, record.Paths, none).ConfigureAwait(false);
                await _undo.RestoreWorktreeAsync(record.WorktreeTree, record.Paths, inSnapshot, "a stash apply", none).ConfigureAwait(false);

                await ClearRecordAsync(none).ConfigureAwait(false);
                return new StashResult(StashStatus.Succeeded, "The stash apply was undone.", null, stash);
            }
        }

        /// <summary>
        /// Finishes the stash apply in progress once its conflicts are resolved: drops the stash when
        /// <paramref name="dropStash"/> is true (nothing happens if it's already gone) and forgets the apply. The index isn't
        /// touched, so resolved files stay staged, as plain git leaves them.
        /// </summary>
        /// <returns>
        /// <see cref="StashStatus.Succeeded"/>; <see cref="StashStatus.Conflicts"/> with <see cref="StashResult.Paths"/> while
        /// unmerged files remain; or <see cref="StashStatus.NotFound"/> when there's no apply in progress.
        /// </returns>
        public async Task<StashResult> FinishApplyAsync(bool dropStash, CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var status = await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
                var record = await ReadLiveRecordAsync(status, cancellationToken).ConfigureAwait(false);
                if (record == null)
                    return new StashResult(StashStatus.NotFound, "There is no stash apply to finish.", null);
                var list = await ReadListAsync(cancellationToken).ConfigureAwait(false);
                var position = list.FindIndex(e => e.Sha == record.StashSha);
                var stash = position >= 0 ? list[position] : null;
                if (status.HasConflicts)
                    return new StashResult(StashStatus.Conflicts, "Resolve the conflicts first.", null, stash, status.Conflicted.Select(e => e.Path).ToList());

                if (dropStash && position >= 0)
                    await Context.RunCheckedAsync(Context.Request("stash", "drop", "--quiet", StashRef(position)), cancellationToken).ConfigureAwait(false);
                await ClearRecordAsync(CancellationToken.None).ConfigureAwait(false);
                return new StashResult(StashStatus.Succeeded, dropStash && stash != null ? "Finished; the stash was dropped." : "Finished.", null, stash);
            }
        }

        private string RecordPath => Path.Combine(Context.GitDirectory, "flexgit", "stash-apply");

        /// <summary>
        /// Saves the record of a conflicted apply: a backup commit (tree with index/ and worktree/) kept by this worktree's
        /// ref, and the record file. Returns false (and logs) when that fails. Caller holds the lock.
        /// </summary>
        private async Task<bool> TryWriteRecordAsync(string stashSha, bool pop, bool merge, string? headSha, string indexTree, string worktreeTree,
            IReadOnlyList<string> touched)
        {
            var none = CancellationToken.None;
            try
            {
                var commit = await _undo.WriteBackupCommitAsync(new[] { ("index", indexTree), ("worktree", worktreeTree) }, "FlexGit stash apply backup (undo data)", none)
                    .ConfigureAwait(false);

                var record = new StashApplyRecord(stashSha, pop, merge, headSha, commit, indexTree, worktreeTree, touched);
                var path = RecordPath;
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
                Context.Options.Log(GitLogLevel.Warning, "Could not save the stash apply record: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Reads the record and returns it while it still applies; a stale or unreadable record is deleted and null returned.
        /// <paramref name="status"/> must list untracked files one by one (read here when null). Caller holds the lock.
        /// </summary>
        private async Task<StashApplyRecord?> ReadLiveRecordAsync(RepositoryStatus? status, CancellationToken cancellationToken)
        {
            var path = RecordPath;
            if (!File.Exists(path))
                return null;
            StashApplyRecord? record;
            try
            {
                record = StashApplyRecord.Parse(File.ReadAllBytes(path));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                record = null;
            }

            if (record != null)
            {
                status ??= await Context.ReadStatusAsync(new StatusOptions { UntrackedFiles = UntrackedFilesMode.All }, cancellationToken).ConfigureAwait(false);
                if (string.Equals(status.HeadSha, record.HeadSha, StringComparison.Ordinal))
                {
                    if (status.HasConflicts)
                        return record;
                    var touched = new HashSet<string>(record.Paths, StringComparer.Ordinal);
                    if (status.Entries.Any(e => !e.IsIgnored && (touched.Contains(e.Path) || (e.OriginalPath != null && touched.Contains(e.OriginalPath)))))
                        return record;
                }
            }

            await ClearRecordAsync(CancellationToken.None).ConfigureAwait(false);
            return null;
        }

        /// <summary>
        /// Deletes the record file and this worktree's backup ref, plus refs left by linked worktrees that no longer exist.
        /// Caller holds the lock.
        /// </summary>
        private async Task ClearRecordAsync(CancellationToken cancellationToken)
        {
            UndoSupport.TryDeleteFile(RecordPath);
            await _undo.ClearBackupRefsAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
