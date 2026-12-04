#nullable enable
using System;
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>Base class of operation results: a status enum, a human-readable message and the git error (if any).</summary>
    public abstract class GitOperationResult<TStatus> where TStatus : struct, Enum
    {
        protected GitOperationResult(TStatus status, string message, GitError? error)
        {
            Status = status;
            Message = message ?? string.Empty;
            Error = error;
        }

        /// <summary>Outcome of the operation.</summary>
        public TStatus Status { get; }

        /// <summary>Human-readable summary (git's most relevant output line on failure).</summary>
        public string Message { get; }

        /// <summary>Details of the git failure, or null when git succeeded.</summary>
        public GitError? Error { get; }

        /// <summary>True when the operation achieved its goal.</summary>
        public abstract bool Succeeded { get; }

        public override string ToString() => $"{Status}: {Message}";
    }

    public enum CommitStatus
    {
        Committed,
        NothingToCommit,
        Failed
    }

    /// <summary>Result of <see cref="GitRepository.CommitAsync"/>.</summary>
    public sealed class CommitResult : GitOperationResult<CommitStatus>
    {
        internal CommitResult(CommitStatus status, string message, string? commitSha, GitError? error)
            : base(status, message, error)
        {
            CommitSha = commitSha;
        }

        /// <summary>Id of the new commit.</summary>
        public string? CommitSha { get; }

        public override bool Succeeded => Status == CommitStatus.Committed;
    }

    public enum SwitchStatus
    {
        Switched,
        LocalChangesWouldBeOverwritten,
        NotFound,
        AlreadyExists,
        Failed
    }

    /// <summary>Result of switching branches or detaching HEAD.</summary>
    public sealed class SwitchResult : GitOperationResult<SwitchStatus>
    {
        internal SwitchResult(SwitchStatus status, string message, string? branch, string? headSha, GitError? error)
            : base(status, message, error)
        {
            Branch = branch;
            HeadSha = headSha;
        }

        /// <summary>The branch HEAD now points to (null when detached or on failure).</summary>
        public string? Branch { get; }

        /// <summary>The commit HEAD now points to.</summary>
        public string? HeadSha { get; }

        public override bool Succeeded => Status == SwitchStatus.Switched;
    }

    public enum StashStatus
    {
        Succeeded,
        /// <summary>Push only: there were no local changes, so no stash was created.</summary>
        NothingToStash,
        /// <summary>The stash was applied with conflicts (<see cref="StashResult.Paths"/>). It can be finished or undone.</summary>
        Conflicts,
        /// <summary>
        /// Local changes overlap the stash (<see cref="StashResult.Paths"/>); nothing was changed. Apply with
        /// <see cref="StashApplyOptions.MergeWithLocalChanges"/> to merge them, or commit/stash them first.
        /// </summary>
        LocalChangesWouldBeOverwritten,
        /// <summary>The stash doesn't exist (any more), or there is no stash apply to finish or undo.</summary>
        NotFound,
        Failed,
        /// <summary>Untracked files of the stash already exist on disk (<see cref="StashResult.Paths"/>); nothing was changed.</summary>
        UntrackedFilesWouldBeOverwritten,
        /// <summary>A branch with that name already exists; nothing was changed.</summary>
        AlreadyExists
    }

    /// <summary>Result of stash push, apply, pop, branch, undo and finish.</summary>
    public sealed class StashResult : GitOperationResult<StashStatus>
    {
        private static readonly string[] s_noPaths = new string[0];

        internal StashResult(StashStatus status, string message, GitError? error, StashEntry? stash = null, IReadOnlyList<string>? paths = null)
            : base(status, message, error)
        {
            Stash = stash;
            Paths = paths ?? s_noPaths;
        }

        /// <summary>
        /// After a push, the stash that was created (null for <see cref="StashStatus.NothingToStash"/>). After apply, pop,
        /// branch, undo or finish, the stash that was used, as it was listed before the operation.
        /// </summary>
        public StashEntry? Stash { get; }

        /// <summary>
        /// The blocking paths for <see cref="StashStatus.LocalChangesWouldBeOverwritten"/> and
        /// <see cref="StashStatus.UntrackedFilesWouldBeOverwritten"/>, or the conflicted paths for
        /// <see cref="StashStatus.Conflicts"/>. Empty otherwise.
        /// </summary>
        public IReadOnlyList<string> Paths { get; }

        public override bool Succeeded => Status == StashStatus.Succeeded;
    }

    public enum ConflictResolutionStatus
    {
        /// <summary>No conflict markers remain (and the file was staged, unless staging was turned off).</summary>
        Resolved,
        /// <summary>Some files still contain conflict markers; nothing was staged.</summary>
        ConflictMarkersFound,
        Failed,
        /// <summary>The given hunks were written; other hunks still have markers, so the file was not staged.</summary>
        PartiallyResolved,
        /// <summary>The file changed after it was read (or was deleted); nothing was written. Read it again.</summary>
        FileChanged
    }

    /// <summary>Result of resolving conflicts or marking them as resolved.</summary>
    public sealed class ConflictResolutionResult : GitOperationResult<ConflictResolutionStatus>
    {
        internal ConflictResolutionResult(ConflictResolutionStatus status, string message, IReadOnlyList<string> filesWithMarkers, GitError? error,
            int remainingHunks = 0)
            : base(status, message, error)
        {
            FilesWithMarkers = filesWithMarkers;
            RemainingHunks = remainingHunks;
        }

        /// <summary>Files that still contain &lt;&lt;&lt;&lt;&lt;&lt;&lt; / ======= / &gt;&gt;&gt;&gt;&gt;&gt;&gt; markers.</summary>
        public IReadOnlyList<string> FilesWithMarkers { get; }

        /// <summary>Hunks that still have conflict markers after a hunk resolution (0 otherwise).</summary>
        public int RemainingHunks { get; }

        public override bool Succeeded => Status == ConflictResolutionStatus.Resolved;
    }

    public enum MergeStatus
    {
        UpToDate,
        FastForwarded,
        Merged,
        /// <summary>
        /// Squash merge: changes are staged but not committed. The repository reports
        /// <see cref="RepositoryState.SquashMerging"/> until it is committed or undone.
        /// </summary>
        Squashed,
        /// <summary>
        /// The merge stopped on conflicts. After a squash merge the repository is <see cref="RepositoryState.SquashMerging"/>,
        /// otherwise <see cref="RepositoryState.Merging"/>.
        /// </summary>
        Conflicts,
        /// <summary>
        /// Uncommitted changes to tracked files block the merge (<see cref="MergeResult.BlockingLocalChanges"/>, plus any
        /// untracked files in <see cref="MergeResult.BlockingUntrackedFiles"/>). Nothing was changed.
        /// </summary>
        LocalChangesWouldBeOverwritten,
        CannotFastForward,
        Aborted,
        NoMergeInProgress,
        Failed,
        /// <summary>Untracked files are where the merge puts files (<see cref="MergeResult.BlockingUntrackedFiles"/>). Nothing was changed.</summary>
        UntrackedFilesWouldBeOverwritten
    }

    /// <summary>Result of merge, merge abort and merge continue, and of undoing a squash merge.</summary>
    public sealed class MergeResult : GitOperationResult<MergeStatus>
    {
        private static readonly string[] s_noPaths = new string[0];

        internal MergeResult(MergeStatus status, string message, string? headSha, GitError? error,
            IReadOnlyList<string>? blockingUntrackedFiles = null, IReadOnlyList<string>? blockingLocalChanges = null)
            : base(status, message, error)
        {
            HeadSha = headSha;
            BlockingUntrackedFiles = blockingUntrackedFiles ?? s_noPaths;
            BlockingLocalChanges = blockingLocalChanges ?? s_noPaths;
        }

        /// <summary>HEAD after the operation.</summary>
        public string? HeadSha { get; }

        /// <summary>
        /// Untracked files (or folders of them) in the way of files the merge writes, for
        /// <see cref="MergeStatus.UntrackedFilesWouldBeOverwritten"/> and <see cref="MergeStatus.LocalChangesWouldBeOverwritten"/>.
        /// Sorted; empty otherwise. FlexGit works the list out itself (git only prints it as text), so in rare rename cases git
        /// may refuse because of a file it doesn't contain.
        /// </summary>
        public IReadOnlyList<string> BlockingUntrackedFiles { get; }

        /// <summary>
        /// Tracked files whose uncommitted changes block the merge: changes to files the merge writes, and, for a merge that
        /// isn't a fast-forward, every staged change. For an undo of a squash merge, the files changed since the squash.
        /// Sorted; empty otherwise.
        /// </summary>
        public IReadOnlyList<string> BlockingLocalChanges { get; }

        public override bool Succeeded =>
            Status == MergeStatus.UpToDate || Status == MergeStatus.FastForwarded || Status == MergeStatus.Merged ||
            Status == MergeStatus.Squashed || Status == MergeStatus.Aborted;
    }

    public enum PullStatus
    {
        UpToDate,
        FastForwarded,
        Merged,
        Rebased,
        Conflicts,
        LocalChangesWouldBeOverwritten,
        NoUpstream,
        CannotFastForward,
        Failed
    }

    /// <summary>Result of <see cref="GitRepository.PullAsync"/>.</summary>
    public sealed class PullResult : GitOperationResult<PullStatus>
    {
        internal PullResult(PullStatus status, string message, string? headSha, GitError? error)
            : base(status, message, error)
        {
            HeadSha = headSha;
        }

        /// <summary>HEAD after the pull.</summary>
        public string? HeadSha { get; }

        public override bool Succeeded =>
            Status == PullStatus.UpToDate || Status == PullStatus.FastForwarded || Status == PullStatus.Merged || Status == PullStatus.Rebased;
    }

    public enum FetchStatus
    {
        Succeeded,
        Failed
    }

    /// <summary>Result of <see cref="GitRepository.FetchAsync"/>.</summary>
    public sealed class FetchResult : GitOperationResult<FetchStatus>
    {
        internal FetchResult(FetchStatus status, string message, GitError? error)
            : base(status, message, error)
        {
        }

        public override bool Succeeded => Status == FetchStatus.Succeeded;
    }

    public enum PushStatus
    {
        Pushed,
        UpToDate,
        /// <summary>At least one ref was rejected; <see cref="PushRefUpdate.RejectReason"/> says why. Rejected refs are unchanged on the remote.</summary>
        Rejected,
        Failed,
        /// <summary>
        /// <see cref="BranchCommands.ForcePushAsync"/> only: the destination has no remote-tracking ref (the remote's fetch
        /// refspecs don't map it, or it was never fetched), so there is nothing to check the lease against. Nothing was sent.
        /// </summary>
        NoTrackingRef
    }

    /// <summary>How a single ref was updated by a push.</summary>
    public enum PushRefStatus
    {
        FastForward,
        Forced,
        Deleted,
        New,
        Rejected,
        UpToDate
    }

    /// <summary>Why a ref was rejected (<see cref="PushRefUpdate.RejectReason"/>).</summary>
    public enum PushRejectReason
    {
        /// <summary>The ref wasn't rejected.</summary>
        None,
        /// <summary>The remote has commits the local branch doesn't have and the push wasn't forced: fetch and integrate them first.</summary>
        NonFastForward,
        /// <summary>
        /// Force-with-lease failed: the remote ref is no longer where the remote-tracking ref says (someone pushed since
        /// the last fetch). Fetch, integrate, then push again.
        /// </summary>
        Stale,
        /// <summary>
        /// The remote-tracking ref has commits the local branch never contained (fetched but not integrated), so forcing
        /// would discard them. Integrate them, then push again.
        /// </summary>
        NotIntegrated,
        /// <summary>The remote refused the update (hook, protected branch, permissions, its own non-fast-forward rule); see <see cref="PushRefUpdate.Reason"/> and <see cref="PushResult.RemoteMessages"/>.</summary>
        RemoteRejected,
        /// <summary>The ref (usually a tag) already exists on the remote.</summary>
        AlreadyExists,
        /// <summary>Any other rejection; see <see cref="PushRefUpdate.Reason"/>.</summary>
        Other
    }

    /// <summary>One line of <c>git push --porcelain</c>.</summary>
    public sealed class PushRefUpdate
    {
        internal PushRefUpdate(PushRefStatus status, string source, string destination, string summary,
            PushRejectReason rejectReason = PushRejectReason.None, string reason = "")
        {
            Status = status;
            Source = source;
            Destination = destination;
            Summary = summary;
            RejectReason = rejectReason;
            Reason = reason ?? string.Empty;
        }

        public PushRefStatus Status { get; }

        /// <summary>Local ref (empty for deletions).</summary>
        public string Source { get; }

        /// <summary>Remote ref.</summary>
        public string Destination { get; }

        /// <summary>git's summary, e.g. "abc..def" or "[rejected] (fetch first)".</summary>
        public string Summary { get; }

        /// <summary>Why the ref was rejected; <see cref="PushRejectReason.None"/> unless <see cref="Status"/> is <see cref="PushRefStatus.Rejected"/>.</summary>
        public PushRejectReason RejectReason { get; }

        /// <summary>
        /// For a rejected ref, git's reason text, e.g. "stale info" or, for <see cref="PushRejectReason.RemoteRejected"/>,
        /// the remote's own reason such as "pre-receive hook declined". Empty otherwise.
        /// </summary>
        public string Reason { get; }

        public override string ToString() => $"{Status} {Source}:{Destination} {Summary}";
    }

    /// <summary>Result of a push.</summary>
    public sealed class PushResult : GitOperationResult<PushStatus>
    {
        private static readonly string[] s_noMessages = new string[0];

        internal PushResult(PushStatus status, string message, IReadOnlyList<PushRefUpdate> refUpdates, GitError? error,
            IReadOnlyList<string>? remoteMessages = null)
            : base(status, message, error)
        {
            RefUpdates = refUpdates;
            RemoteMessages = remoteMessages ?? s_noMessages;
        }

        /// <summary>Per-ref outcome.</summary>
        public IReadOnlyList<PushRefUpdate> RefUpdates { get; }

        /// <summary>
        /// What the remote printed (git's "remote:" lines without that prefix and without progress), e.g. a hook's or a
        /// hosting service's explanation of a rejection. For display only.
        /// </summary>
        public IReadOnlyList<string> RemoteMessages { get; }

        public override bool Succeeded => Status == PushStatus.Pushed || Status == PushStatus.UpToDate;
    }

    public enum RebaseStatus
    {
        Completed,
        UpToDate,
        Conflicts,
        /// <summary>
        /// Uncommitted changes to tracked files (<see cref="RebaseResult.BlockingLocalChanges"/>, all of them: a rebase needs a
        /// clean index and working tree unless it auto-stashes), plus any untracked files in the way. Nothing was changed.
        /// </summary>
        LocalChangesWouldBeOverwritten,
        Aborted,
        NoRebaseInProgress,
        Failed,
        /// <summary>Untracked files are where the rebase's new base has files (<see cref="RebaseResult.BlockingUntrackedFiles"/>). The rebase didn't start.</summary>
        UntrackedFilesWouldBeOverwritten
    }

    /// <summary>Result of rebase start/continue/skip/abort.</summary>
    public sealed class RebaseResult : GitOperationResult<RebaseStatus>
    {
        private static readonly string[] s_noPaths = new string[0];

        internal RebaseResult(RebaseStatus status, string message, string? headSha, GitError? error,
            IReadOnlyList<string>? blockingUntrackedFiles = null, IReadOnlyList<string>? blockingLocalChanges = null)
            : base(status, message, error)
        {
            HeadSha = headSha;
            BlockingUntrackedFiles = blockingUntrackedFiles ?? s_noPaths;
            BlockingLocalChanges = blockingLocalChanges ?? s_noPaths;
        }

        public string? HeadSha { get; }

        /// <summary>
        /// When the rebase refused to start: untracked files (or folders of them) in the way of the new base's files. Sorted;
        /// empty otherwise. Worked out by FlexGit, as for <see cref="MergeResult.BlockingUntrackedFiles"/>.
        /// </summary>
        public IReadOnlyList<string> BlockingUntrackedFiles { get; }

        /// <summary>When the rebase refused to start: the tracked files with uncommitted changes. Sorted; empty otherwise.</summary>
        public IReadOnlyList<string> BlockingLocalChanges { get; }

        public override bool Succeeded =>
            Status == RebaseStatus.Completed || Status == RebaseStatus.UpToDate || Status == RebaseStatus.Aborted;
    }

    public enum CloneStatus
    {
        Cloned,
        DirectoryNotEmpty,
        Failed
    }

    /// <summary>Result of <see cref="GitRepository.CloneAsync"/>.</summary>
    public sealed class CloneResult : GitOperationResult<CloneStatus>
    {
        internal CloneResult(CloneStatus status, string message, GitRepository? repository, GitError? error)
            : base(status, message, error)
        {
            Repository = repository;
        }

        /// <summary>The cloned repository (null on failure).</summary>
        public GitRepository? Repository { get; }

        public override bool Succeeded => Status == CloneStatus.Cloned;
    }

    public enum LfsLockStatus
    {
        Locked,
        Unlocked,
        /// <summary>Someone else holds the lock.</summary>
        LockedByOtherUser,
        Failed
    }

    /// <summary>Result of an LFS lock/unlock request.</summary>
    public sealed class LfsLockResult : GitOperationResult<LfsLockStatus>
    {
        internal LfsLockResult(LfsLockStatus status, string message, LfsLock? lockInfo, GitError? error)
            : base(status, message, error)
        {
            Lock = lockInfo;
        }

        /// <summary>The lock that was created (for lock requests).</summary>
        public LfsLock? Lock { get; }

        public override bool Succeeded => Status == LfsLockStatus.Locked || Status == LfsLockStatus.Unlocked;
    }
}
