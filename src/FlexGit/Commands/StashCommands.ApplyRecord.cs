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

        private const string LinkedWorktreesPrefix = BackupRefPrefix + "worktrees/";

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

                foreach (var tree in new[] { record.IndexTree, record.WorktreeTree })
                {
                    var exists = Context.Request("cat-file", "-e", tree);
                    exists.ReadOnly = true;
                    if (!(await Context.RunAsync(exists, cancellationToken).ConfigureAwait(false)).Succeeded)
                        return new StashResult(StashStatus.Failed, "The undo data of the stash apply is missing.", null, stash);
                }
                var inSnapshot = await ReadTreePathsAsync(record.WorktreeTree, record.Paths, cancellationToken).ConfigureAwait(false);
                var restore = record.Paths.Where(inSnapshot.Contains).ToList();

                var blocking = FindUndoBlockers(restore, record.Paths);
                if (blocking.Count > 0)
                    return new StashResult(StashStatus.Failed,
                        "Undoing the stash apply would delete these files, which the stash doesn't touch. Move them first.", null, stash, blocking);

                var none = CancellationToken.None;
                await RestoreIndexEntriesAsync(record.IndexTree, record.Paths, none).ConfigureAwait(false);

                // Delete first, so a folder that the stash replaced with a file (or the other way round) is out of the way.
                foreach (var path in record.Paths.Where(p => !inSnapshot.Contains(p)))
                    DeleteFileAndEmptyParents(path);
                if (restore.Count > 0)
                {
                    await WithTemporaryIndexAsync(async environment =>
                    {
                        await RunWithIndexAsync(environment, none, null, "read-tree", record.WorktreeTree).ConfigureAwait(false);
                        await RunWithIndexAsync(environment, none, NulTerminated(restore), "checkout-index", "--force", "-z", "--stdin").ConfigureAwait(false);
                    }).ConfigureAwait(false);
                }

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

        /// <summary>This worktree's backup ref: <c>…/main-worktree</c>, or <c>…/worktrees/&lt;id&gt;</c> in a linked worktree.</summary>
        private string BackupRef => LinkedWorktreeId(Context.GitDirectory) is string id
            ? LinkedWorktreesPrefix + SanitizeRefComponent(id)
            : BackupRefPrefix + "main-worktree";

        /// <summary>
        /// Snapshots the index (<c>write-tree</c>) and the touched paths' working-tree contents, untracked files included:
        /// the index tree with those paths replaced, built in a temporary index. Only writes objects. Caller holds the lock.
        /// </summary>
        private async Task<(string IndexTree, string WorktreeTree)> CreateBackupTreesAsync(IReadOnlyList<string> touched, CancellationToken cancellationToken)
        {
            var indexTree = (await Context.RunCheckedAsync(Context.Request("write-tree"), cancellationToken).ConfigureAwait(false)).StandardOutput.Trim();
            string worktreeTree = indexTree;
            if (touched.Count > 0)
            {
                await WithTemporaryIndexAsync(async environment =>
                {
                    await RunWithIndexAsync(environment, cancellationToken, null, "read-tree", indexTree).ConfigureAwait(false);
                    // update-index takes literal paths (no pathspec magic), runs clean filters and ignores .gitignore;
                    // --remove drops paths that don't exist on disk.
                    await RunWithIndexAsync(environment, cancellationToken, NulTerminated(touched), "update-index", "--add", "--remove", "-z", "--stdin")
                        .ConfigureAwait(false);
                    worktreeTree = (await RunWithIndexAsync(environment, cancellationToken, null, "write-tree").ConfigureAwait(false)).StandardOutput.Trim();
                }).ConfigureAwait(false);
            }
            return (indexTree, worktreeTree);
        }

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
                var mktree = Context.Request("mktree", "-z");
                mktree.StandardInput = GitArguments.Utf8($"040000 tree {indexTree}\tindex\0040000 tree {worktreeTree}\tworktree\0");
                var tree = (await Context.RunCheckedAsync(mktree, none).ConfigureAwait(false)).StandardOutput.Trim();

                // A fixed identity: works without user.name/user.email and never signs.
                var commitTree = Context.Request("commit-tree", "--no-gpg-sign", "-m", "FlexGit stash apply backup (undo data)", tree);
                commitTree.Environment = new Dictionary<string, string?>
                {
                    ["GIT_AUTHOR_NAME"] = "FlexGit",
                    ["GIT_AUTHOR_EMAIL"] = "flexgit@localhost",
                    ["GIT_COMMITTER_NAME"] = "FlexGit",
                    ["GIT_COMMITTER_EMAIL"] = "flexgit@localhost"
                };
                var commit = (await Context.RunCheckedAsync(commitTree, none).ConfigureAwait(false)).StandardOutput.Trim();
                await Context.RunCheckedAsync(Context.Request("update-ref", BackupRef, commit), none).ConfigureAwait(false);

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
            TryDeleteFile(RecordPath);
            var refs = Context.Request("for-each-ref", "--format=%(refname)", BackupRefPrefix);
            refs.ReadOnly = true;
            var existing = RefParser.SplitLines((await Context.RunCheckedAsync(refs, cancellationToken).ConfigureAwait(false)).StandardOutput).ToList();

            var own = BackupRef;
            var liveWorktrees = LinkedWorktreeKeys();
            foreach (var name in existing)
            {
                var orphan = liveWorktrees != null && name.StartsWith(LinkedWorktreesPrefix, StringComparison.Ordinal) &&
                             !liveWorktrees.Contains(name.Substring(LinkedWorktreesPrefix.Length));
                if (name == own || orphan)
                    await Context.RunAsync(Context.Request("update-ref", "-d", name), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>The sanitized ids of the existing linked worktrees, or null if they can't be read.</summary>
        private HashSet<string>? LinkedWorktreeKeys()
        {
            try
            {
                var common = CommonDirectory(Context.GitDirectory);
                var folder = Path.Combine(common, "worktrees");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                if (Directory.Exists(folder))
                {
                    foreach (var directory in Directory.GetDirectories(folder))
                        keys.Add(SanitizeRefComponent(Path.GetFileName(directory)));
                }
                return keys;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                return null;
            }
        }

        /// <summary>The id of a linked worktree (its git directory has a <c>commondir</c> file), or null for the main worktree.</summary>
        private static string? LinkedWorktreeId(string gitDirectory) =>
            File.Exists(Path.Combine(gitDirectory, "commondir"))
                ? Path.GetFileName(gitDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : null;

        private static string CommonDirectory(string gitDirectory)
        {
            var commondir = Path.Combine(gitDirectory, "commondir");
            if (!File.Exists(commondir))
                return gitDirectory;
            var relative = File.ReadAllText(commondir).Trim();
            return Path.GetFullPath(Path.IsPathRooted(relative) ? relative : Path.Combine(gitDirectory, relative));
        }

        /// <summary>Makes a worktree id usable as one ref name component.</summary>
        private static string SanitizeRefComponent(string id)
        {
            var builder = new StringBuilder(id.Length);
            foreach (var c in id)
                builder.Append((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_' || c == '.' ? c : '-');
            var name = builder.ToString().Replace("..", "-.");
            if (name.Length == 0 || name[0] == '.')
                name = "-" + name;
            if (name.EndsWith(".lock", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal))
                name += "-";
            return name;
        }

        /// <summary>The given paths that are files in a tree (in chunks, so command lines stay short). Caller holds the lock.</summary>
        private async Task<HashSet<string>> ReadTreePathsAsync(string tree, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < paths.Count; i += 100)
            {
                var request = Context.Request("ls-tree", "-r", "-z", "--name-only", "--full-tree", tree, "--");
                request.ReadOnly = true;
                request.Arguments.AddRange(paths.Skip(i).Take(100).Select(GitArguments.LiteralPathspec));
                var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
                foreach (var path in StashParser.SplitNul(result.StandardOutput))
                    found.Add(path);
            }
            return found;
        }

        /// <summary>Runs <paramref name="action"/> with GIT_INDEX_FILE pointing to a new temporary index, deleted afterwards.</summary>
        private async Task WithTemporaryIndexAsync(Func<IDictionary<string, string?>, Task> action)
        {
            var folder = Path.Combine(Context.GitDirectory, "flexgit");
            Directory.CreateDirectory(folder);
            var indexFile = Path.Combine(folder, "index-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await action(new Dictionary<string, string?> { ["GIT_INDEX_FILE"] = indexFile }).ConfigureAwait(false);
            }
            finally
            {
                TryDeleteFile(indexFile);
                TryDeleteFile(indexFile + ".lock");
            }
        }

        private Task<GitResult> RunWithIndexAsync(IDictionary<string, string?> environment, CancellationToken cancellationToken, byte[]? standardInput,
            params string[] arguments)
        {
            var request = Context.Request(arguments);
            request.Environment = environment;
            request.StandardInput = standardInput;
            return Context.RunCheckedAsync(request, cancellationToken);
        }

        /// <summary>
        /// Files outside <paramref name="touched"/> that restoring <paramref name="restore"/> would delete: <c>checkout-index
        /// --force</c> removes a folder in a restored file's place, and a file in place of one of its folders.
        /// </summary>
        private List<string> FindUndoBlockers(IReadOnlyList<string> restore, IReadOnlyList<string> touched)
        {
            var touchedSet = new HashSet<string>(touched, StringComparer.Ordinal);
            var blocking = new SortedSet<string>(StringComparer.Ordinal);
            var root = Path.GetFullPath(Context.WorkingDirectory);
            foreach (var path in restore)
            {
                try
                {
                    var fullPath = _repository.GetFullPath(path);
                    if (Directory.Exists(fullPath))
                    {
                        foreach (var file in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
                        {
                            var repositoryPath = Path.GetRelativePath(root, file).Replace('\\', '/');
                            if (!touchedSet.Contains(repositoryPath))
                                blocking.Add(repositoryPath);
                        }
                    }
                    foreach (var folder in PathSets.ParentFolders(path))
                    {
                        if (File.Exists(_repository.GetFullPath(folder)) && !touchedSet.Contains(folder))
                            blocking.Add(folder);
                    }
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    blocking.Add(path);
                }
            }
            return blocking.ToList();
        }

        /// <summary>Deletes a file (or link) the undo removes, then the folders it leaves empty, up to the repository root.</summary>
        private void DeleteFileAndEmptyParents(string repositoryPath)
        {
            var fullPath = _repository.GetFullPath(repositoryPath);
            try
            {
                if (!File.Exists(fullPath))
                    return;
                File.SetAttributes(fullPath, FileAttributes.Normal);
                File.Delete(fullPath);
                var root = Path.GetFullPath(Context.WorkingDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                for (var folder = Path.GetDirectoryName(fullPath); folder != null && folder.Length > root.Length; folder = Path.GetDirectoryName(folder))
                {
                    if (!Directory.Exists(folder) || Directory.EnumerateFileSystemEntries(folder).Any())
                        break;
                    Directory.Delete(folder);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Context.Options.Log(GitLogLevel.Warning, $"Could not delete '{repositoryPath}' while undoing a stash apply: {e.Message}");
            }
        }

        private static byte[] NulTerminated(IEnumerable<string> paths)
        {
            var builder = new StringBuilder();
            foreach (var path in paths)
                builder.Append(path).Append('\0');
            return GitArguments.Utf8(builder.ToString());
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
            }
        }
    }
}
