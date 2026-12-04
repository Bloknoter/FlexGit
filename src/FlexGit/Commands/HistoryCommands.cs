#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    /// <summary>Commit history and file contents. Access through <see cref="GitRepository.History"/>.</summary>
    public sealed class HistoryCommands
    {
        private readonly GitRepository _repository;

        internal HistoryCommands(GitRepository repository) => _repository = repository;

        private GitContext Context => _repository.Context;

        /// <summary>Returns commits newest first, or in <see cref="LogQuery.Order"/> (paged with <see cref="LogQuery.Skip"/>/<see cref="LogQuery.MaxCount"/>).</summary>
        public async Task<IReadOnlyList<CommitInfo>> GetLogAsync(LogQuery? query = null, CancellationToken cancellationToken = default)
        {
            query ??= new LogQuery();
            if (query.MaxCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(query), "MaxCount must be positive.");

            if (query.Revisions != null && query.Revisions.Count == 0)
                return new CommitInfo[0];

            var request = Context.Request(
                "log",
                "--format=" + LogParser.Format,
                "--max-count=" + query.MaxCount.ToString(CultureInfo.InvariantCulture),
                "--skip=" + Math.Max(0, query.Skip).ToString(CultureInfo.InvariantCulture));
            request.ReadOnly = true;
            request.AddIf(query.FirstParentOnly, "--first-parent");

            if (query.Order == LogOrder.Date)
                request.Add("--date-order");
            else if (query.Order == LogOrder.Topological)
                request.Add("--topo-order");

            if (query.Revisions != null)
            {
                // Tips go through stdin: thousands of them would overflow the command line.
                var builder = new StringBuilder();
                foreach (var revision in query.Revisions)
                    builder.Append(GitArguments.EnsureSafeRef(revision, nameof(query.Revisions))).Append('\n');
                request.Add("--stdin");
                request.StandardInput = new UTF8Encoding(false).GetBytes(builder.ToString());
            }
            else if (query.AllRefs)
                request.Add("--exclude=refs/flexgit/*").Add("--all"); // FlexGit's internal undo data (stash apply backups)
            else if (query.Revision != null)
                request.Add("--end-of-options").Add(GitArguments.EnsureSafeRef(query.Revision, nameof(query.Revision)));
            // else: git defaults to HEAD (and reports an unborn branch distinctly).

            request.Add("--");
            if (query.Path != null)
                request.Add(GitArguments.LiteralPathspec(Context.ToRepositoryPath(query.Path)));

            var result = await Context.RunLockedAsync(request, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                // A branch without commits has no history: return an empty list instead of failing.
                if (query.Revisions == null && query.Revision == null && !query.AllRefs &&
                    (result.StandardError.IndexOf("does not have any commits yet", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     result.StandardError.IndexOf("bad revision 'HEAD'", StringComparison.OrdinalIgnoreCase) >= 0))
                    return new CommitInfo[0];
                result.EnsureSuccess();
            }

            return LogParser.Parse(result.StandardOutput);
        }

        /// <summary>
        /// Counts the commits <paramref name="query"/> selects (<c>git rev-list --count</c>) without listing them: a revision or
        /// a range such as "main..feature", <see cref="LogQuery.Revisions"/>, <see cref="LogQuery.AllRefs"/>,
        /// <see cref="LogQuery.Path"/> and <see cref="LogQuery.FirstParentOnly"/> apply; <see cref="LogQuery.Skip"/>,
        /// <see cref="LogQuery.MaxCount"/> and <see cref="LogQuery.Order"/> don't. A branch without commits counts 0.
        /// </summary>
        /// <exception cref="GitCommandException">The revision doesn't exist (<see cref="GitErrorKind.NotFound"/>).</exception>
        public async Task<int> CountAsync(LogQuery? query = null, CancellationToken cancellationToken = default)
        {
            query ??= new LogQuery();
            if (query.Revisions != null && query.Revisions.Count == 0)
                return 0;
            var request = Context.Request("rev-list", "--count");
            request.ReadOnly = true;
            request.AddIf(query.FirstParentOnly, "--first-parent");
            if (query.Revisions != null)
            {
                // Tips go through stdin, as in GetLogAsync: thousands of them would overflow the command line.
                var builder = new StringBuilder();
                foreach (var revision in query.Revisions)
                    builder.Append(GitArguments.EnsureSafeRef(revision, nameof(query.Revisions))).Append('\n');
                request.Add("--stdin");
                request.StandardInput = new UTF8Encoding(false).GetBytes(builder.ToString());
            }
            else if (query.AllRefs)
                request.Add("--exclude=refs/flexgit/*").Add("--all");
            else
                request.Add("--end-of-options").Add(query.Revision != null ? GitArguments.EnsureSafeRef(query.Revision, nameof(query.Revision)) : "HEAD");
            request.Add("--");
            if (query.Path != null)
                request.Add(GitArguments.LiteralPathspec(Context.ToRepositoryPath(query.Path)));

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var result = await Context.RunAsync(request, cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded)
                {
                    if (query.Revisions == null && query.Revision == null && !query.AllRefs &&
                        await Context.TryRevParseAsync("HEAD", cancellationToken).ConfigureAwait(false) == null)
                        return 0;
                    throw new GitCommandException(result.ToError());
                }
                return int.Parse(result.StandardOutput.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
            }
        }

        /// <summary>Returns a single commit, or null when the revision doesn't exist.</summary>
        public async Task<CommitInfo?> GetCommitAsync(string revision, CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(revision, nameof(revision));
            var request = Context.Request("log", "--max-count=1", "--format=" + LogParser.Format, "--end-of-options", revision, "--");
            request.ReadOnly = true;
            var result = await Context.RunLockedAsync(request, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                var error = result.ToError();
                if (error.Kind == GitErrorKind.NotFound)
                    return null;
                throw new GitCommandException(error);
            }
            return LogParser.Parse(result.StandardOutput).FirstOrDefault();
        }

        /// <summary>
        /// Lists the files a commit changes, sorted by <see cref="CommitFile.Path"/> (ordinal). A commit is compared with its
        /// first parent (so a merge shows what it brought into the first-parent line); a root commit with the empty tree.
        /// </summary>
        /// <exception cref="GitCommandException">The commit doesn't exist (<see cref="GitErrorKind.NotFound"/>), or git failed.</exception>
        public async Task<IReadOnlyList<CommitFile>> GetCommitFilesAsync(string commit, CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(commit, nameof(commit));

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var (sha, baseTree) = await Context.ResolveCommitBaseAsync(commit, cancellationToken).ConfigureAwait(false);

                var request = Context.Request("diff-tree", "-r", "-z", "--name-status", "--find-renames", "--no-commit-id", baseTree, sha);
                request.ReadOnly = true;
                var result = await Context.RunCheckedAsync(request, cancellationToken).ConfigureAwait(false);
                return StashParser.ParseNameStatus(result.StandardOutput)
                    .Select(e => new CommitFile(e.Path, e.OldPath, e.Change))
                    .OrderBy(f => f.Path, StringComparer.Ordinal)
                    .ToList();
            }
        }

        /// <summary>
        /// Reads a file's content at a revision. With <paramref name="applyFilters"/> (default) git's filters run,
        /// so Git LFS files return their real content instead of the pointer, and line endings match a checkout.
        /// </summary>
        public async Task<byte[]> ReadFileAsync(string revision, string path, bool applyFilters = true, CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(revision, nameof(revision));
            var objectName = revision + ":" + Context.ToRepositoryPath(path);
            var request = applyFilters
                ? Context.Request("cat-file", "--filters", objectName)
                : Context.Request("cat-file", "blob", objectName);
            request.ReadOnly = true;
            var result = await Context.RunLockedCheckedAsync(request, cancellationToken).ConfigureAwait(false);
            return result.StandardOutputBytes;
        }
    }
}
