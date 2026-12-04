#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FlexGit
{
    public sealed partial class BranchCommands
    {
        private const string HeadsPrefix = "refs/heads/";
        private const string NotIntegratedReason = "remote ref updated since checkout";

        /// <summary>
        /// Overwrites a branch on a remote with a local branch (for example after a rebase), but only when that can't
        /// discard anything unseen. The names may differ: local "feature" can replace "feature-old" on the remote.
        /// </summary>
        /// <remarks>
        /// The push is refused, and nothing is sent, when the destination has no remote-tracking ref
        /// (<see cref="PushStatus.NoTrackingRef"/>), or when the remote-tracking ref has commits that the local branch never
        /// contained, neither now nor in its reflog (<see cref="PushRejectReason.NotIntegrated"/>; this is what
        /// <c>--force-if-includes</c> checks, done here because git's option only works when both names are equal). Otherwise
        /// git pushes with <c>--force-with-lease=&lt;destination&gt;:&lt;remote-tracking commit&gt;</c>, so the remote ref is only
        /// replaced if it is still where the last fetch saw it (else <see cref="PushRejectReason.Stale"/>). A remote that
        /// refuses the update reports <see cref="PushRejectReason.RemoteRejected"/> with its messages in
        /// <see cref="PushResult.RemoteMessages"/>. A rejected ref is unchanged on the remote. The upstream isn't changed.
        /// </remarks>
        /// <param name="branch">Local branch, e.g. "feature" or "refs/heads/feature".</param>
        /// <param name="remote">Name of a configured remote, e.g. "origin".</param>
        /// <param name="destination">Branch on the remote, e.g. "feature-old" or "refs/heads/feature-old".</param>
        /// <returns>
        /// <see cref="PushStatus.Pushed"/>, <see cref="PushStatus.UpToDate"/>, <see cref="PushStatus.Rejected"/> (see
        /// <see cref="PushRefUpdate.RejectReason"/>), <see cref="PushStatus.NoTrackingRef"/>, or <see cref="PushStatus.Failed"/>
        /// (<see cref="GitErrorKind.NotFound"/> for a missing local branch, <see cref="GitErrorKind.RemoteNotFound"/> for an
        /// unknown remote, or the network/authentication error).
        /// </returns>
        /// <exception cref="ArgumentException">A name is empty, starts with '-', or <paramref name="destination"/> is a full ref outside refs/heads/.</exception>
        public async Task<PushResult> ForcePushAsync(string branch, string remote, string destination, IProgress<GitProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            GitArguments.EnsureSafeRef(branch, nameof(branch));
            GitArguments.EnsureSafeRef(remote, nameof(remote));
            GitArguments.EnsureSafeRef(destination, nameof(destination));
            var localRef = branch.StartsWith(HeadsPrefix, StringComparison.Ordinal) ? branch : HeadsPrefix + branch;
            if (destination.StartsWith("refs/", StringComparison.Ordinal) && !destination.StartsWith(HeadsPrefix, StringComparison.Ordinal))
                throw new ArgumentException($"'{destination}' is not a branch; pass a branch name or a refs/heads/ name.", nameof(destination));
            var remoteRef = destination.StartsWith(HeadsPrefix, StringComparison.Ordinal) ? destination : HeadsPrefix + destination;
            var noUpdates = new PushRefUpdate[0];

            using (await Context.LockAsync(cancellationToken).ConfigureAwait(false))
            {
                var localSha = await Context.TryRevParseAsync(localRef, cancellationToken).ConfigureAwait(false);
                if (localSha == null)
                    return Failure(GitErrorKind.NotFound, $"There is no local branch '{branch}'.");
                var remotes = await Context.ReadRemoteNamesAsync(cancellationToken).ConfigureAwait(false);
                if (!remotes.Contains(remote, StringComparer.Ordinal))
                    return Failure(GitErrorKind.RemoteNotFound, $"There is no remote named '{remote}'.");

                var fetchRefSpecs = await ReadFetchRefSpecsAsync(remote, cancellationToken).ConfigureAwait(false);
                var trackingRef = RefSpecMapper.MapToTracking(fetchRefSpecs, remoteRef);
                var trackingSha = trackingRef == null ? null : await Context.TryRevParseAsync(trackingRef, cancellationToken).ConfigureAwait(false);
                if (trackingSha == null)
                    return new PushResult(PushStatus.NoTrackingRef,
                        $"'{remoteRef}' on '{remote}' has no remote-tracking ref, so there is nothing to check a forced update against. Fetch first, or push without force.",
                        noUpdates, null);

                if (!await HasContainedAsync(localRef, localSha, trackingSha, cancellationToken).ConfigureAwait(false))
                {
                    var update = new PushRefUpdate(PushRefStatus.Rejected, localRef, remoteRef, $"[rejected] ({NotIntegratedReason})",
                        PushRejectReason.NotIntegrated, NotIntegratedReason);
                    var message = $"Rejected: {trackingRef} has commits that '{branch}' never contained. Integrate them, then push again.";
                    return new PushResult(PushStatus.Rejected, message, new[] { update }, new GitError(GitErrorKind.Rejected, message));
                }

                var arguments = new List<string>
                {
                    "--no-follow-tags",
                    "--force-with-lease=" + remoteRef + ":" + trackingSha,
                    remote,
                    localRef + ":" + remoteRef
                };
                return await _repository.RunPushCoreAsync(arguments, progress, cancellationToken).ConfigureAwait(false);
            }

            PushResult Failure(GitErrorKind kind, string message) =>
                new PushResult(PushStatus.Failed, message, noUpdates, new GitError(kind, message));
        }

        /// <summary>The remote's fetch refspecs (<c>remote.&lt;name&gt;.fetch</c>). Caller holds the lock.</summary>
        private async Task<List<string>> ReadFetchRefSpecsAsync(string remote, CancellationToken cancellationToken)
        {
            var request = Context.Request("config", "-z", "--get-all", "remote." + remote + ".fetch");
            request.ReadOnly = true;
            var result = await Context.RunAsync(request, cancellationToken).ConfigureAwait(false);
            return result.Succeeded
                ? result.StandardOutput.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries).ToList()
                : new List<string>();
        }

        /// <summary>
        /// True when <paramref name="commit"/> is reachable from the branch's tip or from any entry of its reflog, i.e. the
        /// branch contained it at some point. Caller holds the lock.
        /// </summary>
        private async Task<bool> HasContainedAsync(string localRef, string localSha, string commit, CancellationToken cancellationToken)
        {
            if (string.Equals(localSha, commit, StringComparison.Ordinal))
                return true;

            var reflog = Context.Request("rev-list", "--walk-reflogs", localRef);
            reflog.ReadOnly = true;
            var entries = await Context.RunAsync(reflog, cancellationToken).ConfigureAwait(false);

            // "<commit> ^<tip> ^<reflog entries>" lists nothing when one of them reaches the commit. "^" lines rather than
            // "--not": older git (2.32) refuses options on stdin.
            var input = new StringBuilder();
            input.Append(commit).Append('\n').Append('^').Append(localSha).Append('\n');
            if (entries.Succeeded)
            {
                foreach (var line in RefParser.SplitLines(entries.StandardOutput))
                {
                    var sha = line.Trim();
                    if (sha.Length > 0)
                        input.Append('^').Append(sha).Append('\n');
                }
            }

            var check = Context.Request("rev-list", "--ignore-missing", "--max-count=1", "--stdin");
            check.ReadOnly = true;
            check.StandardInput = GitArguments.Utf8(input.ToString());
            var result = await Context.RunCheckedAsync(check, cancellationToken).ConfigureAwait(false);
            return result.StandardOutput.Trim().Length == 0;
        }
    }
}
