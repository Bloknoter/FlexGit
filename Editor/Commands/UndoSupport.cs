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
    /// <summary>
    /// Undo data for operations FlexGit can take back (a conflicted stash apply, a squash merge): snapshot trees of the
    /// index and of working-tree files, kept reachable by a backup commit under a per-worktree ref, and restoring paths from
    /// them. Every method expects the caller to hold the repository lock.
    /// </summary>
    internal sealed class UndoSupport
    {
        private readonly GitRepository _repository;
        private readonly string _refPrefix;

        /// <param name="refPrefix">Shared ref namespace (visible to gc from every worktree), e.g. "refs/flexgit/stash-apply-backup/".</param>
        public UndoSupport(GitRepository repository, string refPrefix)
        {
            _repository = repository;
            _refPrefix = refPrefix;
        }

        private GitContext Context => _repository.Context;

        private string LinkedWorktreesPrefix => _refPrefix + "worktrees/";

        /// <summary>This worktree's backup ref: <c>…/main-worktree</c>, or <c>…/worktrees/&lt;id&gt;</c> in a linked worktree.</summary>
        public string BackupRef => LinkedWorktreeId(Context.GitDirectory) is string id
            ? LinkedWorktreesPrefix + SanitizeRefComponent(id)
            : _refPrefix + "main-worktree";

        /// <summary>FlexGit's folder in this worktree's git directory (record files, temporary indexes).</summary>
        public string StateFolder => Path.Combine(Context.GitDirectory, "flexgit");

        /// <summary>
        /// Snapshots the index (<c>write-tree</c>) and the touched paths' working-tree contents, untracked files included:
        /// the index tree with those paths replaced. Only writes objects.
        /// </summary>
        public async Task<(string IndexTree, string WorktreeTree)> CreateBackupTreesAsync(IReadOnlyList<string> touched, CancellationToken cancellationToken)
        {
            var indexTree = (await Context.RunCheckedAsync(Context.Request("write-tree"), cancellationToken).ConfigureAwait(false)).StandardOutput.Trim();
            return (indexTree, await OverlayWorktreeAsync(indexTree, touched, cancellationToken).ConfigureAwait(false));
        }

        /// <summary>
        /// <paramref name="tree"/> with <paramref name="paths"/> replaced by their working-tree contents (paths missing on disk
        /// are dropped), built in a temporary index. Only writes objects.
        /// </summary>
        public Task<string> OverlayWorktreeAsync(string tree, IReadOnlyList<string> paths, CancellationToken cancellationToken) =>
            BuildTreeAsync(tree, new KeyValuePair<string, string>[0], paths, cancellationToken);

        /// <summary>
        /// <paramref name="tree"/> with <paramref name="indexStates"/> applied (path to "mode sha 0", or
        /// <see cref="SquashMergeRecord.Absent"/> to drop it), then <paramref name="worktreePaths"/> replaced by their
        /// working-tree contents (dropped when missing on disk; never pass a folder), built in a temporary index. Only the
        /// working-tree paths are read from disk, through clean filters (git-lfs). Only writes objects.
        /// </summary>
        public async Task<string> BuildTreeAsync(string tree, IEnumerable<KeyValuePair<string, string>> indexStates, IReadOnlyList<string> worktreePaths,
            CancellationToken cancellationToken)
        {
            // Removals first, so an entry never meets a file or folder of the same name.
            var indexInfo = new StringBuilder();
            var noObject = new string('0', tree.Length);
            foreach (var pair in indexStates.OrderBy(p => p.Value == SquashMergeRecord.Absent ? 0 : 1).ThenBy(p => p.Key, StringComparer.Ordinal))
                indexInfo.Append(pair.Value == SquashMergeRecord.Absent ? "0 " + noObject : pair.Value).Append('\t').Append(pair.Key).Append('\0');
            if (indexInfo.Length == 0 && worktreePaths.Count == 0)
                return tree;

            var result = tree;
            await WithTemporaryIndexAsync(async environment =>
            {
                await RunWithIndexAsync(environment, cancellationToken, null, "read-tree", tree).ConfigureAwait(false);
                if (indexInfo.Length > 0)
                    await RunWithIndexAsync(environment, cancellationToken, GitArguments.Utf8(indexInfo.ToString()), "update-index", "-z", "--index-info")
                        .ConfigureAwait(false);
                // update-index takes literal paths (no pathspec magic), runs clean filters and ignores .gitignore; --remove drops
                // paths that don't exist on disk, --replace lets a file take the place of a folder and the other way round.
                if (worktreePaths.Count > 0)
                    await RunWithIndexAsync(environment, cancellationToken, NulTerminated(worktreePaths), "update-index", "--add", "--remove", "--replace", "-z",
                        "--stdin").ConfigureAwait(false);
                result = (await RunWithIndexAsync(environment, cancellationToken, null, "write-tree").ConfigureAwait(false)).StandardOutput.Trim();
            }).ConfigureAwait(false);
            return result;
        }

        /// <summary>A folder (not a link to one) is at this repository path.</summary>
        public bool IsFolder(string repositoryPath) => Directory.Exists(_repository.GetFullPath(repositoryPath)) && !IsFileOrLink(repositoryPath);

        /// <summary>
        /// Writes a commit whose tree holds the given trees as folders (e.g. <c>index/</c> and <c>worktree/</c>) and points this
        /// worktree's backup ref at it, so gc keeps the snapshots. Uses a fixed identity: works without user.name/user.email
        /// and never signs.
        /// </summary>
        /// <exception cref="GitCommandException">git failed.</exception>
        public async Task<string> WriteBackupCommitAsync(IEnumerable<(string Name, string Tree)> trees, string message, CancellationToken cancellationToken)
        {
            var mktree = Context.Request("mktree", "-z");
            mktree.StandardInput = GitArguments.Utf8(string.Concat(trees.Select(t => $"040000 tree {t.Tree}\t{t.Name}\0")));
            var tree = (await Context.RunCheckedAsync(mktree, cancellationToken).ConfigureAwait(false)).StandardOutput.Trim();

            var commitTree = Context.Request("commit-tree", "--no-gpg-sign", "-m", message, tree);
            commitTree.Environment = new Dictionary<string, string?>
            {
                ["GIT_AUTHOR_NAME"] = "FlexGit",
                ["GIT_AUTHOR_EMAIL"] = "flexgit@localhost",
                ["GIT_COMMITTER_NAME"] = "FlexGit",
                ["GIT_COMMITTER_EMAIL"] = "flexgit@localhost"
            };
            var commit = (await Context.RunCheckedAsync(commitTree, cancellationToken).ConfigureAwait(false)).StandardOutput.Trim();
            await Context.RunCheckedAsync(Context.Request("update-ref", BackupRef, commit), cancellationToken).ConfigureAwait(false);
            return commit;
        }

        /// <summary>Deletes this worktree's backup ref, plus refs left by linked worktrees that no longer exist.</summary>
        public async Task ClearBackupRefsAsync(CancellationToken cancellationToken)
        {
            var refs = Context.Request("for-each-ref", "--format=%(refname)", _refPrefix);
            refs.ReadOnly = true;
            var existing = RefParser.SplitLines((await Context.RunCheckedAsync(refs, cancellationToken).ConfigureAwait(false)).StandardOutput).ToList();

            var own = BackupRef;
            var linkedPrefix = LinkedWorktreesPrefix;
            var liveWorktrees = LinkedWorktreeKeys();
            foreach (var name in existing)
            {
                var orphan = liveWorktrees != null && name.StartsWith(linkedPrefix, StringComparison.Ordinal) &&
                             !liveWorktrees.Contains(name.Substring(linkedPrefix.Length));
                if (name == own || orphan)
                    await Context.RunAsync(Context.Request("update-ref", "-d", name), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>True when every object exists in the repository.</summary>
        public async Task<bool> ObjectsExistAsync(IEnumerable<string> objects, CancellationToken cancellationToken)
        {
            foreach (var name in objects)
            {
                var exists = Context.Request("cat-file", "-e", name);
                exists.ReadOnly = true;
                if (!(await Context.RunAsync(exists, cancellationToken).ConfigureAwait(false)).Succeeded)
                    return false;
            }
            return true;
        }

        /// <summary>The given paths that are files in a tree (in chunks, so command lines stay short).</summary>
        public async Task<HashSet<string>> ReadTreePathsAsync(string tree, IReadOnlyList<string> paths, CancellationToken cancellationToken)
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

        /// <summary>Restores these index entries from a tree; paths missing from it leave the index.</summary>
        public async Task RestoreIndexEntriesAsync(string tree, IReadOnlyCollection<string> repositoryPaths, CancellationToken cancellationToken)
        {
            if (repositoryPaths.Count == 0)
                return;
            var reset = Context.Request("reset", "--quiet", tree);
            GitContext.AddPathspecsViaStdin(reset, repositoryPaths);
            await Context.RunCheckedAsync(reset, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Puts the working-tree files of <paramref name="paths"/> back as <paramref name="worktreeTree"/> has them: files the
        /// tree doesn't have (<paramref name="inSnapshot"/> lists those it has) are deleted first, so a folder replaced by a file
        /// (or the other way round) is out of the way, then the others are checked out (<c>checkout-index --force</c>).
        /// </summary>
        public async Task RestoreWorktreeAsync(string worktreeTree, IReadOnlyList<string> paths, HashSet<string> inSnapshot, string operation,
            CancellationToken cancellationToken)
        {
            foreach (var path in paths.Where(p => !inSnapshot.Contains(p)))
                DeleteFileAndEmptyParents(path, operation);
            var restore = paths.Where(inSnapshot.Contains).ToList();
            if (restore.Count == 0)
                return;
            await WithTemporaryIndexAsync(async environment =>
            {
                await RunWithIndexAsync(environment, cancellationToken, null, "read-tree", worktreeTree).ConfigureAwait(false);
                await RunWithIndexAsync(environment, cancellationToken, NulTerminated(restore), "checkout-index", "--force", "-z", "--stdin")
                    .ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        /// <summary>Runs <paramref name="action"/> with GIT_INDEX_FILE pointing to a new temporary index, deleted afterwards.</summary>
        public async Task WithTemporaryIndexAsync(Func<IDictionary<string, string?>, Task> action)
        {
            var folder = StateFolder;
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

        public Task<GitResult> RunWithIndexAsync(IDictionary<string, string?> environment, CancellationToken cancellationToken, byte[]? standardInput,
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
        public List<string> FindUndoBlockers(IReadOnlyList<string> restore, IReadOnlyList<string> touched)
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

        /// <summary>A file, folder or link exists at this repository path (also a broken link).</summary>
        public bool PathExists(string repositoryPath)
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

        /// <summary>A file or a link (also one to a folder) is at this repository path; false for a folder or nothing.</summary>
        public bool IsFileOrLink(string repositoryPath)
        {
            try
            {
                var attributes = File.GetAttributes(_repository.GetFullPath(repositoryPath));
                return (attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException)
            {
                return false;
            }
        }

        /// <summary>Deletes a file (or link) the undo removes, then the folders it leaves empty, up to the repository root.</summary>
        public void DeleteFileAndEmptyParents(string repositoryPath, string operation)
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
                Context.Options.Log(GitLogLevel.Warning, $"Could not delete '{repositoryPath}' while undoing {operation}: {e.Message}");
            }
        }

        public static byte[] NulTerminated(IEnumerable<string> paths)
        {
            var builder = new StringBuilder();
            foreach (var path in paths)
                builder.Append(path).Append('\0');
            return GitArguments.Utf8(builder.ToString());
        }

        public static void TryDeleteFile(string path)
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
    }
}
