#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    public sealed partial class BranchCommands
    {
        private static readonly string[] s_onlyOnNamespaces = { "refs/heads/", "refs/remotes/", "refs/tags/" };

        /// <summary>
        /// The commits reachable from <paramref name="reference"/> but from no other local branch, remote-tracking branch or
        /// tag, nor from a detached HEAD: what deleting it would lose. Newest first, at most <paramref name="maxCount"/>, with
        /// the exact total in <see cref="CommitList.TotalCount"/>.
        /// </summary>
        /// <remarks>
        /// Other refs (notes, stash, <c>refs/original</c>, prefetch refs, FlexGit's internal <c>refs/flexgit/*</c>) don't count,
        /// so commits the user can't see on any branch are reported. HEAD on the queried branch and symbolic refs such as
        /// origin/HEAD are the same ref, not another one. The other refs are passed to git through stdin, so any number works.
        /// </remarks>
        /// <param name="reference">
        /// "feature", "origin/feature", or a full name such as "refs/heads/feature". A short name is looked up as a local
        /// branch, then as a remote-tracking branch, then as a tag. A symbolic ref (origin/HEAD) means its target.
        /// </param>
        /// <param name="maxCount">How many commits to return (0 = only the total).</param>
        /// <exception cref="GitCommandException"><see cref="GitErrorKind.NotFound"/> when no such ref exists.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is negative.</exception>
        public async Task<CommitList> ListCommitsOnlyOnAsync(string reference, int maxCount = 100, CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(reference, nameof(reference));
            if (maxCount < 0)
                throw new ArgumentOutOfRangeException(nameof(maxCount), "maxCount can't be negative.");

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var list = Context.Request("for-each-ref", "--format=%(refname)%00%(symref)", "refs/heads", "refs/remotes", "refs/tags");
                list.ReadOnly = true;
                var refs = ParseRefsWithTargets((await Context.RunCheckedAsync(list, cancellationToken).ConfigureAwait(false)).StandardOutput);
                var target = ResolveOnlyOnRef(reference, refs)
                             ?? throw new GitCommandException(new GitError(GitErrorKind.NotFound,
                                 $"'{reference}' is not a local branch, remote-tracking branch or tag."));

                // Exit code 1: HEAD is detached, so it is a ref of its own. Attached, it is one of the branches (or unborn).
                var symbolicHead = Context.Request("symbolic-ref", "--quiet", "HEAD");
                symbolicHead.ReadOnly = true;
                var detached = (await Context.RunAsync(symbolicHead, cancellationToken).ConfigureAwait(false)).ExitCode == 1;

                var input = new StringBuilder();
                // "^ref" lines rather than "--not": older git (2.32) refuses options on stdin.
                input.Append(target).Append('\n');
                foreach (var pair in refs)
                {
                    if (pair.Value == null && !string.Equals(pair.Key, target, StringComparison.Ordinal))
                        input.Append('^').Append(pair.Key).Append('\n');
                }
                if (detached)
                    input.Append("^HEAD\n");
                var standardInput = GitArguments.Utf8(input.ToString());

                var count = Context.Request("rev-list", "--count", "--stdin");
                count.ReadOnly = true;
                count.StandardInput = standardInput;
                var total = int.Parse((await Context.RunCheckedAsync(count, cancellationToken).ConfigureAwait(false)).StandardOutput.Trim(),
                    NumberStyles.None, CultureInfo.InvariantCulture);

                IReadOnlyList<CommitInfo> commits = new CommitInfo[0];
                if (total > 0 && maxCount > 0)
                {
                    var log = Context.Request("log", "--format=" + LogParser.Format,
                        "--max-count=" + maxCount.ToString(CultureInfo.InvariantCulture), "--stdin", "--");
                    log.ReadOnly = true;
                    log.StandardInput = standardInput;
                    commits = LogParser.Parse((await Context.RunCheckedAsync(log, cancellationToken).ConfigureAwait(false)).StandardOutput);
                }
                return new CommitList(commits, total);
            }
        }

        /// <summary>The full name of the ref <paramref name="reference"/> means (a symbolic ref's target), or null.</summary>
        private static string? ResolveOnlyOnRef(string reference, Dictionary<string, string?> refs)
        {
            var candidates = reference.StartsWith("refs/", StringComparison.Ordinal)
                ? new[] { reference }
                : Array.ConvertAll(s_onlyOnNamespaces, prefix => prefix + reference);
            foreach (var candidate in candidates)
            {
                if (!refs.TryGetValue(candidate, out var symbolicTarget))
                    continue;
                if (symbolicTarget == null)
                    return candidate;
                return refs.TryGetValue(symbolicTarget, out var next) && next == null ? symbolicTarget : null;
            }
            return null;
        }

        /// <summary>Parses "%(refname)%00%(symref)" lines: ref name to its symbolic target (null for an ordinary ref).</summary>
        private static Dictionary<string, string?> ParseRefsWithTargets(string output)
        {
            var refs = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var line in RefParser.SplitLines(output))
            {
                var nul = line.IndexOf('\0');
                if (nul <= 0)
                    continue;
                var symbolicTarget = line.Substring(nul + 1);
                refs[line.Substring(0, nul)] = symbolicTarget.Length > 0 ? symbolicTarget : null;
            }
            return refs;
        }
    }
}
