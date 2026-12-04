#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    /// <summary>Line-by-line differences of changed files. Access through <see cref="GitRepository.Diff"/>.</summary>
    public sealed class DiffCommands
    {
        /// <summary>LFS pointers are under 1024 bytes (a few lines), so this much context shows both pointers whole.</summary>
        private const int LfsPointerContextLines = 32;

        /// <summary>git's default <c>core.bigFileThreshold</c>: larger files are treated as binary.</summary>
        private const long BigFileThreshold = 512L * 1024 * 1024;

        /// <summary>git's binary heuristic looks for a NUL byte in the first 8000 bytes.</summary>
        private const int BinaryProbeLength = 8000;

        private readonly GitRepository _repository;

        internal DiffCommands(GitRepository repository) => _repository = repository;

        private GitContext Context => _repository.Context;

        /// <summary>
        /// Compares one file in HEAD with the working tree, staged and unstaged changes together (what <c>git diff HEAD</c>
        /// shows). New files, staged or untracked, are <see cref="DiffChangeKind.Added"/> with every line added. Deleted files
        /// are <see cref="DiffChangeKind.Deleted"/> with every old line removed.
        /// </summary>
        /// <remarks>
        /// Runs <c>git diff-index -p</c>, so line-ending conversion (<c>core.autocrlf</c>, <c>text</c>/<c>eol</c> attributes)
        /// and binary detection are git's own. User settings such as colours, external diff tools and prefixes don't
        /// affect it. Git LFS files have no hunks: see <see cref="FileDiff.IsLfs"/>. A path that doesn't exist on either
        /// side returns <see cref="DiffChangeKind.None"/>.
        /// </remarks>
        /// <param name="path">The file, absolute or relative to the repository root.</param>
        /// <param name="contextLines">Unchanged lines shown around each change (git's default is 3).</param>
        /// <param name="originalPath">
        /// For a staged rename, the path in HEAD (<see cref="StatusEntry.OriginalPath"/>). git detects a rename only when it
        /// sees both paths. Without it, a renamed file shows as <see cref="DiffChangeKind.Added"/>.
        /// </param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="contextLines"/> is negative.</exception>
        /// <exception cref="GitCommandException">git failed.</exception>
        public async Task<FileDiff> GetWorkingTreeDiffAsync(string path, int contextLines = 3, string? originalPath = null,
            CancellationToken cancellationToken = default)
        {
            if (contextLines < 0)
                throw new ArgumentOutOfRangeException(nameof(contextLines), "Context lines cannot be negative.");
            var repositoryPath = Context.ToRepositoryPath(path);
            var repositoryOriginalPath = string.IsNullOrWhiteSpace(originalPath) ? null : Context.ToRepositoryPath(originalPath!);
            var pathspecs = new List<string> { repositoryPath };
            if (repositoryOriginalPath != null && !string.Equals(repositoryOriginalPath, repositoryPath, StringComparison.Ordinal))
                pathspecs.Add(repositoryOriginalPath);
            var fullPath = _repository.GetFullPath(repositoryPath);

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var attributes = await ReadAttributesAsync(repositoryPath, cancellationToken).ConfigureAwait(false);
                var isLfs = attributes.TryGetValue("filter", out var filter) && filter == "lfs";

                var sections = await RunDiffIndexAsync(pathspecs, isLfs ? Math.Max(contextLines, LfsPointerContextLines) : contextLines,
                    cancellationToken).ConfigureAwait(false);
                var section = sections.FirstOrDefault(s => string.Equals(s.NewPath, repositoryPath, StringComparison.Ordinal));
                var newSize = FileLengthOrNull(fullPath);
                if (section == null)
                    return await DiffUnchangedOrUntrackedAsync(repositoryPath, fullPath, newSize, isLfs, attributes, cancellationToken).ConfigureAwait(false);

                // The new side is the working-tree file (real content even for LFS).
                return await ToFileDiffAsync(section, repositoryPath, isLfs, newSize, false, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Compares one file of a stash with the commit the stash was based on: what applying the stash would change, in the
        /// same <see cref="FileDiff"/> form as <see cref="GetWorkingTreeDiffAsync"/>. Files that were untracked when they were
        /// stashed are <see cref="DiffChangeKind.Added"/> with <see cref="FileDiff.IsUntracked"/> and every line added.
        /// </summary>
        /// <remarks>
        /// Runs <c>git diff-tree -p</c> with the same pinned options as the working-tree diff. Binary and Git LFS files follow
        /// the same rules: no hunks, and LFS sizes are the real content's sizes, read from the pointers.
        /// <see cref="FileDiff.OldSize"/> is the size in the base commit, <see cref="FileDiff.NewSize"/> the size in the stash.
        /// A path the stash doesn't change returns <see cref="DiffChangeKind.None"/> with no sizes. The stash doesn't need to
        /// be listed any more, as long as git still has its commit.
        /// </remarks>
        /// <param name="stash">The stash, from <see cref="StashCommands.ListAsync"/>.</param>
        /// <param name="path">The file, absolute or relative to the repository root (<see cref="StashFile.Path"/>).</param>
        /// <param name="contextLines">Unchanged lines shown around each change (git's default is 3).</param>
        /// <param name="originalPath">For a renamed file, the path in the base commit (<see cref="StashFile.OriginalPath"/>).</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="contextLines"/> is negative.</exception>
        /// <exception cref="GitCommandException">git failed, for example because the stash commit no longer exists.</exception>
        public async Task<FileDiff> GetStashFileDiffAsync(StashEntry stash, string path, int contextLines = 3, string? originalPath = null,
            CancellationToken cancellationToken = default)
        {
            if (stash == null)
                throw new ArgumentNullException(nameof(stash));
            if (contextLines < 0)
                throw new ArgumentOutOfRangeException(nameof(contextLines), "Context lines cannot be negative.");
            var sha = GitArguments.EnsureSafeRef(stash.Sha, nameof(stash));
            var baseRevision = StashCommands.BaseRevision(stash);
            var repositoryPath = Context.ToRepositoryPath(path);
            var repositoryOriginalPath = string.IsNullOrWhiteSpace(originalPath) ? null : Context.ToRepositoryPath(originalPath!);
            var pathspecs = new List<string> { repositoryPath };
            if (repositoryOriginalPath != null && !string.Equals(repositoryOriginalPath, repositoryPath, StringComparison.Ordinal))
                pathspecs.Add(repositoryOriginalPath);

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var attributes = await ReadAttributesAsync(repositoryPath, cancellationToken).ConfigureAwait(false);
                var isLfs = attributes.TryGetValue("filter", out var filter) && filter == "lfs";

                var request = PatchRequest("diff-tree", new[] { "-r", "--no-commit-id", baseRevision, sha }, pathspecs,
                    isLfs ? Math.Max(contextLines, LfsPointerContextLines) : contextLines);
                var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
                var section = DiffParser.Parse(result.StandardOutputBytes)
                    .FirstOrDefault(s => string.Equals(s.NewPath, repositoryPath, StringComparison.Ordinal));
                if (section != null)
                    return await ToFileDiffAsync(section, repositoryPath, isLfs, null, true, cancellationToken).ConfigureAwait(false);

                var none = new DiffHunk[0];
                if (!stash.HasUntrackedFiles)
                    return new FileDiff(repositoryPath, null, DiffChangeKind.None, false, false, isLfs, null, null, none);

                var untracked = await FindUntrackedBlobAsync(sha + "^3", repositoryPath, cancellationToken).ConfigureAwait(false);
                if (untracked == null)
                    return new FileDiff(repositoryPath, null, DiffChangeKind.None, false, false, isLfs, null, null, none);

                var (blobId, size) = untracked.Value;
                if (isLfs)
                {
                    // Stashed untracked files went through the clean filter: the blob is the pointer.
                    var pointer = size <= 1024 ? await ReadBlobAsync(blobId, cancellationToken).ConfigureAwait(false) : null;
                    var realSize = pointer == null ? null : DiffParser.ParseLfsPointerSize(SplitText(pointer));
                    return new FileDiff(repositoryPath, null, DiffChangeKind.Added, true, false, true, null, realSize ?? size, none);
                }
                return await CreateAddedDiffAsync(repositoryPath, size, attributes,
                    async () => TextOrNull(await ReadBlobAsync(blobId, cancellationToken).ConfigureAwait(false))).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Compares one file of a commit with the commit's first parent (a root commit with the empty tree): what the commit
        /// changed in that file, in the same <see cref="FileDiff"/> form as <see cref="GetWorkingTreeDiffAsync"/>.
        /// </summary>
        /// <remarks>
        /// Runs <c>git diff-tree -p</c> with the same pinned options as the working-tree diff. Binary and Git LFS files follow
        /// the same rules: no hunks, and LFS sizes are the real content's sizes, read from the pointers.
        /// <see cref="FileDiff.IsLfs"/> comes from the <c>.gitattributes</c> of the working tree, not of the commit.
        /// <see cref="FileDiff.OldSize"/> is the size in the parent, <see cref="FileDiff.NewSize"/> the size in the commit.
        /// A path the commit doesn't change returns <see cref="DiffChangeKind.None"/> with no sizes.
        /// </remarks>
        /// <param name="commit">A commit id or any revision that names a commit.</param>
        /// <param name="path">The file, absolute or relative to the repository root (<see cref="CommitFile.Path"/>).</param>
        /// <param name="contextLines">Unchanged lines shown around each change (git's default is 3).</param>
        /// <param name="originalPath">For a renamed file, the path in the parent (<see cref="CommitFile.OriginalPath"/>).</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="contextLines"/> is negative.</exception>
        /// <exception cref="GitCommandException">The commit doesn't exist (<see cref="GitErrorKind.NotFound"/>), or git failed.</exception>
        public async Task<FileDiff> GetCommitFileDiffAsync(string commit, string path, int contextLines = 3, string? originalPath = null,
            CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(commit, nameof(commit));
            if (contextLines < 0)
                throw new ArgumentOutOfRangeException(nameof(contextLines), "Context lines cannot be negative.");
            var repositoryPath = Context.ToRepositoryPath(path);
            var repositoryOriginalPath = string.IsNullOrWhiteSpace(originalPath) ? null : Context.ToRepositoryPath(originalPath!);
            var pathspecs = new List<string> { repositoryPath };
            if (repositoryOriginalPath != null && !string.Equals(repositoryOriginalPath, repositoryPath, StringComparison.Ordinal))
                pathspecs.Add(repositoryOriginalPath);

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var (sha, baseRevision) = await Context.ResolveCommitBaseAsync(commit, cancellationToken).ConfigureAwait(false);
                var attributes = await ReadAttributesAsync(repositoryPath, cancellationToken).ConfigureAwait(false);
                var isLfs = attributes.TryGetValue("filter", out var filter) && filter == "lfs";

                var request = PatchRequest("diff-tree", new[] { "-r", "--no-commit-id", baseRevision, sha }, pathspecs,
                    isLfs ? Math.Max(contextLines, LfsPointerContextLines) : contextLines);
                var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
                var section = DiffParser.Parse(result.StandardOutputBytes)
                    .FirstOrDefault(s => string.Equals(s.NewPath, repositoryPath, StringComparison.Ordinal));
                if (section != null)
                    return await ToFileDiffAsync(section, repositoryPath, isLfs, null, true, cancellationToken).ConfigureAwait(false);
                return new FileDiff(repositoryPath, null, DiffChangeKind.None, false, false, isLfs, null, null, new DiffHunk[0]);
            }
        }

        /// <summary>
        /// Turns a patch section into a <see cref="FileDiff"/>. The new size is <paramref name="workingTreeSize"/>, or with
        /// <paramref name="newSideIsBlob"/> the size of the new blob (the LFS pointer's size for LFS files). Caller holds the lock.
        /// </summary>
        private async Task<FileDiff> ToFileDiffAsync(DiffSection section, string repositoryPath, bool isLfs, long? workingTreeSize, bool newSideIsBlob,
            CancellationToken cancellationToken)
        {
            var hunks = section.Hunks;
            long? oldSize = null;
            var newSize = workingTreeSize;
            if (isLfs)
            {
                // git compared pointers: take the real sizes from the pointers and hide the pointer lines.
                var lines = hunks.SelectMany(h => h.Lines).ToList();
                oldSize = DiffParser.ParseLfsPointerSize(lines.Where(l => l.Kind != DiffLineKind.Added).Select(l => l.Text));
                if (newSideIsBlob)
                    newSize = DiffParser.ParseLfsPointerSize(lines.Where(l => l.Kind != DiffLineKind.Removed).Select(l => l.Text));
                hunks = new DiffHunk[0];
            }
            if (oldSize == null && section.OldObjectId != null)
                oldSize = await ReadObjectSizeAsync(section.OldObjectId, cancellationToken).ConfigureAwait(false);
            if (newSideIsBlob && newSize == null && section.NewObjectId != null)
                newSize = await ReadObjectSizeAsync(section.NewObjectId, cancellationToken).ConfigureAwait(false);
            if (section.Change == DiffChangeKind.Deleted)
                newSize = null; // also when only the index entry was removed and the file is still on disk (untracked)

            return new FileDiff(repositoryPath, section.Change == DiffChangeKind.Renamed ? section.OldPath : null, section.Change,
                false, section.IsBinary, isLfs, oldSize, newSize, hunks);
        }

        /// <summary>No diff from git: the file is unchanged, untracked (git doesn't diff those) or missing. Caller holds the lock.</summary>
        private async Task<FileDiff> DiffUnchangedOrUntrackedAsync(string repositoryPath, string fullPath, long? size, bool isLfs,
            IReadOnlyDictionary<string, string> attributes, CancellationToken cancellationToken)
        {
            var none = new DiffHunk[0];
            if (size == null)
                return new FileDiff(repositoryPath, null, DiffChangeKind.None, false, false, isLfs, null, null, none);

            var tracked = Context.Request("ls-files", "-z", "--cached", "--", GitArguments.LiteralPathspec(repositoryPath));
            tracked.ReadOnly = true;
            if ((await Context.RunCheckedAsync(tracked, cancellationToken).ConfigureAwait(false)).StandardOutputBytes.Length > 0)
                return new FileDiff(repositoryPath, null, DiffChangeKind.None, false, false, isLfs, size, size, none);

            if (isLfs)
                return new FileDiff(repositoryPath, null, DiffChangeKind.Added, true, false, true, null, size, none);

            return await CreateAddedDiffAsync(repositoryPath, size.Value, attributes, () => ReadTextOrNullAsync(fullPath, cancellationToken))
                .ConfigureAwait(false);
        }

        /// <summary>
        /// The diff of an untracked file: every line added, or binary by git's rules (the binary attribute <c>-diff</c>, a NUL
        /// byte near the start, or a file above core.bigFileThreshold). <paramref name="readTextOrNull"/> returns null for binary content.
        /// </summary>
        private static async Task<FileDiff> CreateAddedDiffAsync(string repositoryPath, long size, IReadOnlyDictionary<string, string> attributes,
            Func<Task<byte[]?>> readTextOrNull)
        {
            var isBinary = (attributes.TryGetValue("diff", out var diff) && diff == "unset") || size > BigFileThreshold;
            var content = isBinary ? null : await readTextOrNull().ConfigureAwait(false);
            return content == null
                ? new FileDiff(repositoryPath, null, DiffChangeKind.Added, true, true, false, null, size, new DiffHunk[0])
                : new FileDiff(repositoryPath, null, DiffChangeKind.Added, true, false, false, null, size, DiffParser.CreateAddedHunks(content));
        }

        /// <summary>Blob id and size of a file in a tree (<c>ls-tree -l</c>), or null when it isn't there. Caller holds the lock.</summary>
        private async Task<(string BlobId, long Size)?> FindUntrackedBlobAsync(string tree, string repositoryPath, CancellationToken cancellationToken)
        {
            var request = Context.Request("ls-tree", "-l", "-z", "--full-tree", tree, "--", GitArguments.LiteralPathspec(repositoryPath));
            request.ReadOnly = true;
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            foreach (var record in StashParser.SplitNul(result.StandardOutput))
            {
                // "<mode> SP <type> SP <object> SP+ <size> TAB <path>"
                var tab = record.IndexOf('\t');
                if (tab < 0 || !string.Equals(record.Substring(tab + 1), repositoryPath, StringComparison.Ordinal))
                    continue;
                var fields = record.Substring(0, tab).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 4 || fields[1] != "blob")
                    continue;
                if (long.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                    return (fields[2], size);
            }
            return null;
        }

        /// <summary>Raw content of a blob, as git stores it. Caller holds the lock.</summary>
        private async Task<byte[]> ReadBlobAsync(string blobId, CancellationToken cancellationToken)
        {
            var request = Context.Request("cat-file", "blob", blobId);
            request.ReadOnly = true;
            return (await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false)).StandardOutputBytes;
        }

        private static byte[]? TextOrNull(byte[] content) =>
            Array.IndexOf(content, (byte)0, 0, Math.Min(content.Length, BinaryProbeLength)) >= 0 ? null : content;

        private static IEnumerable<string> SplitText(byte[] content) =>
            System.Text.Encoding.UTF8.GetString(content).Split('\n').Select(l => l.TrimEnd('\r'));

        /// <summary>Runs diff-index against HEAD, or against the empty tree on a branch without commits. Caller holds the lock.</summary>
        private async Task<List<DiffSection>> RunDiffIndexAsync(IReadOnlyList<string> repositoryPaths, int contextLines, CancellationToken cancellationToken)
        {
            var result = await Context.RunAsync(PatchRequest("diff-index", new[] { "HEAD" }, repositoryPaths, contextLines), cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded && await Context.TryRevParseAsync("HEAD", cancellationToken).ConfigureAwait(false) == null)
            {
                var treeId = await Context.ReadEmptyTreeAsync(cancellationToken).ConfigureAwait(false);
                result = await Context.RunAsync(PatchRequest("diff-index", new[] { treeId }, repositoryPaths, contextLines), cancellationToken).ConfigureAwait(false);
            }
            result.EnsureSuccess();
            return DiffParser.Parse(result.StandardOutputBytes);
        }

        /// <summary>A patch from plumbing (<c>diff-index</c> or <c>diff-tree</c>) in the format <see cref="DiffParser"/> reads.</summary>
        private GitRunRequest PatchRequest(string command, IEnumerable<string> revisions, IReadOnlyList<string> repositoryPaths, int contextLines)
        {
            // Plumbing ignores diff.noprefix, diff.external, color.diff and similar user settings; the flags pin the rest.
            var request = Context.Request(command, "--patch", "--full-index", "--find-renames", "--no-color", "--no-ext-diff",
                "--no-textconv", "--src-prefix=a/", "--dst-prefix=b/", "--unified=" + contextLines.ToString(CultureInfo.InvariantCulture));
            request.ReadOnly = true;
            request.Arguments.AddRange(revisions);
            request.Add("--");
            request.Arguments.AddRange(repositoryPaths.Select(GitArguments.LiteralPathspec));
            return request;
        }

        /// <summary>Reads the <c>filter</c> and <c>diff</c> attributes of a path. Caller holds the lock.</summary>
        private async Task<IReadOnlyDictionary<string, string>> ReadAttributesAsync(string repositoryPath, CancellationToken cancellationToken)
        {
            var request = Context.Request("check-attr", "-z", "--stdin", "filter", "diff");
            request.ReadOnly = true;
            request.StandardInput = GitArguments.NulSeparatedPaths(new[] { repositoryPath });
            var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return DiffParser.ParseAttributes(result.StandardOutput, repositoryPath);
        }

        /// <summary>Size of a blob, or null if git can't read it (the size is informational). Caller holds the lock.</summary>
        private async Task<long?> ReadObjectSizeAsync(string objectId, CancellationToken cancellationToken)
        {
            var request = Context.Request("cat-file", "-s", objectId);
            request.ReadOnly = true;
            var result = await Context.RunAsync(request, cancellationToken).ConfigureAwait(false);
            return result.Succeeded && long.TryParse(result.StandardOutput.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                ? size
                : (long?)null;
        }

        private static long? FileLengthOrNull(string fullPath)
        {
            var info = new FileInfo(fullPath);
            return info.Exists ? info.Length : (long?)null;
        }

        /// <summary>Reads the file, or returns null when it is binary by git's NUL-byte check (only that part is read then).</summary>
        private static Task<byte[]?> ReadTextOrNullAsync(string fullPath, CancellationToken cancellationToken)
        {
            return Task.Run(() =>
            {
                using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var content = new byte[stream.Length];
                var probe = ReadUpTo(stream, content, 0, Math.Min(content.Length, BinaryProbeLength));
                if (Array.IndexOf(content, (byte)0, 0, probe) >= 0)
                    return null;
                var length = probe + ReadUpTo(stream, content, probe, content.Length - probe);
                if (length < content.Length)
                    Array.Resize(ref content, length); // the file shrank while it was read
                return (byte[]?)content;
            }, cancellationToken);
        }

        private static int ReadUpTo(Stream stream, byte[] buffer, int offset, int count)
        {
            var total = 0;
            int read;
            while (total < count && (read = stream.Read(buffer, offset + total, count - total)) > 0)
                total += read;
            return total;
        }
    }
}
