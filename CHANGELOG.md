# Changelog

All notable changes to this library are documented here.
The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and the library uses [Semantic Versioning](https://semver.org/).

## [2.4.0] - 2026-12-04

### Added
- `LogQuery.Revisions`: explicit tips to walk from (shas, branches, tags, ...), sent to `git log --stdin`, so any number works. Each is checked like other refs. It overrides `Revision` and `AllRefs`; an empty list returns no commits.
- `LogQuery.Order` with `LogOrder` (`Default`, `Date`, `Topological`).
- `TagInfo.TargetType` with `GitObjectType` (`Commit`, `Tree`, `Blob`, `Tag`): the type of the object an annotated tag points to (one level, so a tag of a tag reports `Tag`).
- `History.GetCommitFilesAsync(commit)`: the files a commit changes (`CommitFile`: `Path`, `OriginalPath`, `Change`), compared with its first parent (the empty tree for a root commit), sorted by path. An unknown commit gives `GitErrorKind.NotFound`.
- `Diff.GetCommitFileDiffAsync(commit, path, contextLines, originalPath)`: one file of a commit in the same `FileDiff` form as the stash and working-tree diffs. A path the commit didn't touch gives `DiffChangeKind.None`. Git LFS files are detected from the working tree's `.gitattributes`.
- `Branches.ForcePushAsync(branch, remote, destination)`: a safe force push of a local branch to a named branch on a remote, which may have another name. It needs the destination's remote-tracking ref (`PushStatus.NoTrackingRef` without one), refuses when that ref holds commits the branch never had (if-includes, checked against the branch and its reflog), and pushes with `--force-with-lease` against it. A rejected push changes nothing on the remote.
- `PushRefUpdate.RejectReason` (`PushRejectReason`: `NonFastForward`, `Stale`, `NotIntegrated`, `RemoteRejected`, `AlreadyExists`, `Other`) and `Reason` (git's text, such as the remote's reason), and `PushResult.RemoteMessages` (the `remote:` lines, for hook messages).
- `Branches.ListCommitsOnlyOnAsync(reference, maxCount)`: the commits only one branch or remote-tracking branch has, not reachable from any other branch, remote-tracking branch, tag or a detached HEAD. Newest first, with the exact `TotalCount` (`CommitList`). Refs go to git on stdin, so thousands of them work.
- `History.CountAsync(query)`: the exact number of commits a `LogQuery` selects (a revision, a range such as `main..feature`, explicit tips, all refs, a path, first parent), without listing them.
- `MergeResult` and `RebaseResult`: `BlockingUntrackedFiles` and `BlockingLocalChanges` list the files that keep a merge (also `--squash` and fast-forward) or a rebase from starting, with the new status `UntrackedFilesWouldBeOverwritten`. Nothing is changed when git refuses.
- Squash merges: while a squash merge's result is staged or stopped on conflicts, `GetStatusAsync` reports `RepositoryState.SquashMerging`, also for squash conflicts (`ConflictOverview.Operation`). `GetSquashMergeAsync()` returns the squashed revision, git's prepared message, the conflicted and touched paths, and `CanUndo`. `UndoSquashMergeAsync()` restores every path a squash FlexGit started touched, in the index and the working tree; it changes nothing and lists the files when they were changed after the squash. Only the index counts: once nothing of the squash is staged or unmerged (discarded or unstaged), git's leftover `SQUASH_MSG` is ignored, also when other work is staged later. Another squash merge while one is pending is refused with the new `GitErrorKind.OperationInProgress`.

### Changed
- A merge or rebase blocked only by untracked files reports `UntrackedFilesWouldBeOverwritten` instead of `LocalChangesWouldBeOverwritten`.
- `ContinueMergeAsync` also commits a pending squash merge (with git's prepared message), and `CommitAsync` finishes one. With git's prepared squash message (`CommitAsync(null)`), git's `# Conflicts:` comment lines are left out of the commit message.
- Squash merges run with `--no-autostash`: with `merge.autoStash` set, git would keep unrelated local changes in its autostash, out of reach of `UndoSquashMergeAsync`. Local changes in the way are reported instead.
- `History.CountAsync`, like `GetLogAsync` with `AllRefs`, leaves out `refs/flexgit/*`, where FlexGit keeps the undo data of stash applies and squash merges.

## [2.3.0] - 2026-12-03

### Added
- `StashEntry`: `Branch` (null for a detached HEAD), `Description` (the message without the "On branch: " prefix), `HasMessage`, `BaseSha` and `HasUntrackedFiles`.
- `StashResult.Stash` (the stash created, applied or popped) and `StashResult.Paths` (the files that block an apply, or the conflicted files). New `StashStatus` values `UntrackedFilesWouldBeOverwritten` and `AlreadyExists`.
- `ApplyAsync`, `PopAsync` and `DropAsync` overloads that take a `StashEntry` and find it by its commit, so a list that has shifted never hits the wrong stash.
- `StashApplyOptions`: `RestoreIndex`, and `MergeWithLocalChanges` to merge a stash into files that have local changes (ours = local, theirs = stash; staging is kept after a clean merge).
- Checks before git changes anything: apply, pop and branch refuse during a merge/rebase/cherry-pick/revert, with unmerged files, or while a conflicted stash apply is in progress; they report untracked files of the stash that already exist, and local changes the stash would overwrite.
- Conflicted applies are recorded: `GetApplyInProgressAsync`, `FinishApplyAsync(dropStash)` and `UndoApplyAsync`, which restores every path the stash touched (index and files) to what it was before the apply. The record survives restarts and is dropped when it no longer applies.
- `Stash.GetFilesAsync(stash)`: the files a stash changes, untracked ones included, with the revision to read each from. `Diff.GetStashFileDiffAsync(stash, path)`: a stashed file's diff in the same `FileDiff` form as the working-tree diff.
- `Stash.BranchAsync(name, stash)` (`git stash branch`) and `Stash.RenameAsync(stash, message)`.

### Changed
- The `int` overloads of `ApplyAsync` and `PopAsync` run the same checks, record a conflicted apply, and refuse while one is in progress.
- `PushAsync` detects `NothingToStash` from the stash list instead of git's message.
- `History.GetLogAsync` with `AllRefs` leaves out `refs/flexgit/*`, where the undo data of a conflicted stash apply is kept.

## [2.2.0] - 2026-11-21

### Added
- `repo.Diff.GetWorkingTreeDiffAsync(path, contextLines, originalPath)`: one file's changes between HEAD and the working tree (staged and unstaged together), computed by `git diff-index -p`.
  - Returns hunks with old/new line numbers and each line marked unchanged, removed or added. Also returns the change kind (added, deleted, modified, renamed), a binary flag, the old and new file sizes, and the rename's old path.
  - Untracked files are diffed as every line added. Deleted files show every old line as removed.
  - Git LFS files have no hunks (git only compares pointers). Their sizes are those of the real content.

## [2.1.0] - 2026-11-20

### Added
- Per-hunk conflict resolution in `repo.Conflicts`:
  - `GetOverviewAsync`: the operation that stopped, plus a summary of every unmerged file (kind, binary, number of hunks).
  - `GetFileAsync`: one file's hunks (ours/theirs/base text, marker labels, line numbers) and the text around them.
  - `ResolveAsync`: resolves each hunk its own way (ours, theirs, ours then theirs, theirs then ours, or custom text). It stages the file once no markers remain, and never overwrites a file that changed after it was read.
  - `ConflictHunk.GetChoiceLabel`: display text such as "Use HEAD then feature".
  - `ConflictedFile.GetResolvedText`: previews the result without writing.
  - `RestoreConflictAsync`: rebuilds a conflicted file's markers from git, optionally in diff3 style.
- `ConflictResolutionStatus.PartiallyResolved` and `FileChanged`, and `ConflictResolutionResult.RemainingHunks`.

## [2.0.0] - 2026-11-17

Complete rewrite on top of the git command line, replacing the LibGit2Sharp-based v1. The API is not compatible with v1.

### Added
- Git LFS support through git's own filters and hooks. New `Lfs` API: install check, track/untrack, locks, pull/fetch.
- Credentials through git's credential helpers (Git Credential Manager), SSH remotes, and hooks.
- Repository: open/init/clone with progress; status (porcelain v2); commit with author override, amend and allow-empty; reset.
- Branches: list/create/delete/rename, switch (never discards local changes unless asked), detach, upstream management, remote delete.
- Fetch, pull (merge, rebase, fast-forward only, autostash), and push. Push sets the upstream on the first push and reports per-ref results.
- Merge with abort/continue, rebase with continue/skip/abort, conflict helpers (ours/theirs, conflict-marker check), stash, tags (push/delete remote), history (log, commit, file contents with LFS smudge), config.
- `RunRawAsync` to run any git command.
- Results with status enums for expected outcomes; `GitCommandException` with a `GitErrorKind` for failures; cancellation kills the git process tree.
- Releases attach `FlexGit.dll` (netstandard2.1), `FlexGit.xml` and `FlexGit.pdb`.
- If using in a Unity project: Editor-only package `com.bloknoter.flexgit`, installed by git URL `https://github.com/Bloknoter/FlexGit.git#upm/vX.Y.Z`.

### Removed
- LibGit2Sharp and its native libraries.
