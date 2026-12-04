#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    /// <summary>Stash operations. Access through <see cref="GitRepository.Stash"/>.</summary>
    /// <remarks>
    /// Methods that take a <see cref="StashEntry"/> find the stash by its <see cref="StashEntry.Sha"/>, so a click on an
    /// out-of-date list never hits the wrong stash. The overloads that take an index use the position in the list as it
    /// is when they run.
    /// </remarks>
    public sealed partial class StashCommands
    {
        private readonly GitRepository _repository;

        private readonly UndoSupport _undo;

        internal StashCommands(GitRepository repository)
        {
            _repository = repository;
            _undo = new UndoSupport(repository, BackupRefPrefix);
        }

        private GitContext Context => _repository.Context;

        /// <summary>
        /// Saves local changes to a new stash and reverts them. Untracked files are included by default (ignored files
        /// never are). With <paramref name="paths"/>, only those files are stashed (for example the ticked files of a list).
        /// </summary>
        /// <returns>
        /// <see cref="StashStatus.Succeeded"/> with <see cref="StashResult.Stash"/> set to the new stash, or
        /// <see cref="StashStatus.NothingToStash"/> when there was nothing to save.
        /// </returns>
        public async Task<StashResult> PushAsync(string? message = null, bool includeUntracked = true, IEnumerable<string>? paths = null,
            CancellationToken cancellationToken = default)
        {
            var request = Context.Request("stash", "push");
            request.AddIf(includeUntracked, "--include-untracked");
            if (!string.IsNullOrEmpty(message))
                request.Add("--message=" + message);
            if (paths != null)
            {
                var repositoryPaths = Context.ToRepositoryPaths(paths);
                if (repositoryPaths.Count > 0)
                    GitContext.AddPathspecsViaStdin(request, repositoryPaths);
            }

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var before = await ReadShasAsync(cancellationToken).ConfigureAwait(false);
                var result = await Context.RunAsync(request, cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                    return Failure(result);

                // A new reflog entry means a stash was created; git prints "No local changes to save" otherwise. (A stash
                // identical to the top one, same content within the same second, gets no entry either: its changes are in it.)
                var after = await ReadListAsync(CancellationToken.None).ConfigureAwait(false);
                if (after.Count == before.Count && (after.Count == 0 || after[0].Sha == before[0]))
                    return new StashResult(StashStatus.NothingToStash, "No local changes to save.", null);
                return new StashResult(StashStatus.Succeeded, "Changes stashed.", null, after[0]);
            }
        }

        /// <summary>Lists stashes, newest first.</summary>
        public async Task<IReadOnlyList<StashEntry>> ListAsync(CancellationToken cancellationToken = default)
        {
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
                return await ReadListAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Deletes a stash.</summary>
        public Task DropAsync(int index = 0, CancellationToken cancellationToken = default)
            => Context.RunLockedCheckedAsync(Context.Request("stash", "drop", "--quiet", StashRef(index)), cancellationToken);

        /// <summary>Deletes the given stash, wherever it is in the list now.</summary>
        /// <exception cref="GitCommandException">The stash no longer exists (<see cref="GitErrorKind.NotFound"/>), or git failed.</exception>
        public async Task DropAsync(StashEntry stash, CancellationToken cancellationToken = default)
        {
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));
            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var position = await FindPositionAsync(stash.Sha, cancellationToken).ConfigureAwait(false);
                if (position < 0)
                    throw NotFoundException(stash);
                await Context.RunCheckedAsync(Context.Request("stash", "drop", "--quiet", StashRef(position)), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>Deletes all stashes.</summary>
        public Task ClearAsync(CancellationToken cancellationToken = default)
            => Context.RunLockedCheckedAsync(Context.Request("stash", "clear"), cancellationToken);

        /// <summary>
        /// Changes a stash's message. The stash keeps its <see cref="StashEntry.Sha"/>, <see cref="StashEntry.Branch"/> and
        /// <see cref="StashEntry.Date"/>, and moves to the top of the list (index 0), because git can only add entries there.
        /// </summary>
        /// <returns>The renamed stash.</returns>
        /// <exception cref="ArgumentException"><paramref name="message"/> is empty or contains NUL.</exception>
        /// <exception cref="GitCommandException">The stash no longer exists (<see cref="GitErrorKind.NotFound"/>), or git failed.</exception>
        public async Task<StashEntry> RenameAsync(StashEntry stash, string message, CancellationToken cancellationToken = default)
        {
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));
            if (string.IsNullOrWhiteSpace(message))
                throw new ArgumentException("The message cannot be empty.", nameof(message));
            if (message.IndexOf('\0') >= 0)
                throw new ArgumentException("The message must not contain NUL.", nameof(message));

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var list = await ReadListAsync(cancellationToken).ConfigureAwait(false);
                var position = list.FindIndex(e => e.Sha == stash.Sha);
                if (position < 0)
                    throw NotFoundException(stash);
                var sha = GitArguments.EnsureSafeRef(stash.Sha, nameof(stash));
                var store = Context.Request("stash", "store", "--quiet", "--message=" + StashParser.FormatMessage(list[position].Branch, message), sha);

                if (position > 0)
                {
                    // Store first, then drop the old entry (now one further down), so the stash is never unreferenced.
                    await Context.RunCheckedAsync(store, cancellationToken).ConfigureAwait(false);
                    await Context.RunCheckedAsync(Context.Request("stash", "drop", "--quiet", StashRef(position + 1)), CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    // refs/stash already points to it, so storing it again would add no entry: drop it first, holding it
                    // in a temporary ref meanwhile.
                    var holdRef = "refs/flexgit/stash-rename";
                    var none = CancellationToken.None;
                    await Context.RunCheckedAsync(Context.Request("update-ref", holdRef, sha), cancellationToken).ConfigureAwait(false);
                    try
                    {
                        await Context.RunCheckedAsync(Context.Request("stash", "drop", "--quiet", StashRef(0)), none).ConfigureAwait(false);
                        await Context.RunCheckedAsync(store, none).ConfigureAwait(false);
                    }
                    finally
                    {
                        await Context.RunAsync(Context.Request("update-ref", "-d", holdRef), none).ConfigureAwait(false);
                    }
                }

                var renamed = (await ReadListAsync(CancellationToken.None).ConfigureAwait(false)).FirstOrDefault(e => e.Sha == stash.Sha);
                return renamed ?? throw NotFoundException(stash);
            }
        }

        /// <summary>
        /// Lists the files a stash changes compared with the commit it was based on, including the untracked files it holds
        /// (<see cref="StashFile.IsUntracked"/>). Read the stashed content with
        /// <c>History.ReadFileAsync(file.Revision, file.Path)</c>, or the diff with <see cref="DiffCommands.GetStashFileDiffAsync"/>.
        /// </summary>
        /// <exception cref="GitCommandException">git failed, for example because the stash commit no longer exists.</exception>
        public async Task<IReadOnlyList<StashFile>> GetFilesAsync(StashEntry stash, CancellationToken cancellationToken = default)
        {
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));
            var sha = GitArguments.EnsureSafeRef(stash.Sha, nameof(stash));

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var request = Context.Request("diff-tree", "-r", "-z", "--name-status", "--find-renames", "--no-commit-id", BaseRevision(stash), sha);
                request.ReadOnly = true;
                var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
                var files = StashParser.ParseNameStatus(result.StandardOutput)
                    .Select(e => new StashFile(e.Path, e.OldPath, e.Change, false, sha))
                    .ToList();

                if (stash.HasUntrackedFiles)
                {
                    var untrackedRevision = sha + "^3";
                    foreach (var path in await ReadTreePathsAsync(untrackedRevision, cancellationToken).ConfigureAwait(false))
                        files.Add(new StashFile(path, null, DiffChangeKind.Added, true, untrackedRevision));
                }
                return files;
            }
        }

        /// <summary>The stash's base commit (its first parent).</summary>
        internal static string BaseRevision(StashEntry stash) =>
            GitArguments.EnsureSafeRef(stash.BaseSha.Length > 0 ? stash.BaseSha : stash.Sha + "^1", nameof(stash));

        /// <summary>Reads the stash list. Caller holds the lock.</summary>
        private async Task<List<StashEntry>> ReadListAsync(CancellationToken cancellationToken)
        {
            var request = Context.Request("stash", "list", "--format=" + StashParser.ListFormat);
            request.ReadOnly = true;
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return StashParser.ParseList(result.StandardOutput);
        }

        /// <summary>Stash commits, newest first. Caller holds the lock.</summary>
        private async Task<List<string>> ReadShasAsync(CancellationToken cancellationToken)
        {
            var request = Context.Request("stash", "list", "--format=%H");
            request.ReadOnly = true;
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return RefParser.SplitLines(result.StandardOutput).ToList();
        }

        /// <summary>Position of the first stash with this commit, or -1. Caller holds the lock.</summary>
        private async Task<int> FindPositionAsync(string sha, CancellationToken cancellationToken) =>
            (await ReadShasAsync(cancellationToken).ConfigureAwait(false)).IndexOf(sha);

        /// <summary>Every file path in a tree (<c>ls-tree -r</c>). Caller holds the lock.</summary>
        private async Task<List<string>> ReadTreePathsAsync(string tree, CancellationToken cancellationToken)
        {
            var request = Context.Request("ls-tree", "-r", "-z", "--name-only", "--full-tree", tree);
            request.ReadOnly = true;
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return StashParser.SplitNul(result.StandardOutput);
        }

        private static GitCommandException NotFoundException(StashEntry stash) =>
            new GitCommandException(new GitError(GitErrorKind.NotFound, $"The stash {GitRepository.Short(stash.Sha)} ({stash.Message}) no longer exists."));

        private static StashResult NotFound(string? sha) =>
            new StashResult(StashStatus.NotFound, sha == null ? "No stash entry at that position." : $"The stash {GitRepository.Short(sha)} no longer exists.", null);

        private static StashResult Failure(GitResult result, StashEntry? stash = null)
        {
            var error = result.ToError();
            var status = error.Kind switch
            {
                GitErrorKind.Conflicts => StashStatus.Conflicts,
                GitErrorKind.LocalChangesWouldBeOverwritten => StashStatus.LocalChangesWouldBeOverwritten,
                GitErrorKind.NotFound => StashStatus.NotFound,
                _ => StashStatus.Failed
            };
            return new StashResult(status, error.Message, error, stash);
        }

        private static string StashRef(int index)
        {
            if (index < 0)
                throw new ArgumentOutOfRangeException(nameof(index));
            return "stash@{" + index.ToString(CultureInfo.InvariantCulture) + "}";
        }
    }
}
