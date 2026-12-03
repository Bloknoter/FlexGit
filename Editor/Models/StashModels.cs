#nullable enable
using System;
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>One entry of <c>git stash list</c>.</summary>
    /// <remarks>
    /// <see cref="Index"/> and <see cref="Name"/> shift whenever a stash is added or removed. The methods that take a
    /// <see cref="StashEntry"/> find the stash by <see cref="Sha"/>, so an out-of-date entry never hits the wrong stash.
    /// </remarks>
    public sealed class StashEntry
    {
        internal StashEntry(int index, string name, string sha, string message, DateTimeOffset? date, string? branch, string description,
            bool hasMessage, string baseSha, bool hasUntrackedFiles)
        {
            Index = index;
            Name = name;
            Sha = sha;
            Message = message;
            Date = date;
            Branch = branch;
            Description = description;
            HasMessage = hasMessage;
            BaseSha = baseSha;
            HasUntrackedFiles = hasUntrackedFiles;
        }

        /// <summary>Position in the stash list (0 = newest) when the list was read.</summary>
        public int Index { get; }

        /// <summary>Stash ref when the list was read, e.g. "stash@{0}".</summary>
        public string Name { get; }

        /// <summary>The stash commit. It identifies the stash for apply, pop, drop, rename, branch and file listing.</summary>
        public string Sha { get; }

        /// <summary>git's full description, e.g. "On main: message" or "WIP on main: abc1234 Last commit subject".</summary>
        public string Message { get; }

        /// <summary>When the stash was created (renaming keeps it).</summary>
        public DateTimeOffset? Date { get; }

        /// <summary>
        /// The branch the stash was made on; null when HEAD was detached ("(no branch)") or the message doesn't follow
        /// git's "On &lt;branch&gt;: " / "WIP on &lt;branch&gt;: " form (for example "autostash").
        /// </summary>
        public string? Branch { get; }

        /// <summary>
        /// <see cref="Message"/> without the "On &lt;branch&gt;: " / "WIP on &lt;branch&gt;: " prefix: the user's message, or
        /// for a stash without one, the abbreviated commit id and subject of the commit it was based on.
        /// </summary>
        public string Description { get; }

        /// <summary>True when the stash was given a message ("On …"), false for git's default "WIP on …".</summary>
        public bool HasMessage { get; }

        /// <summary>The commit HEAD pointed to when the stash was made (the stash's first parent).</summary>
        public string BaseSha { get; }

        /// <summary>
        /// The stash has a third parent, <c>&lt;sha&gt;^3</c>, for untracked files. Recent git versions create it for every
        /// stash pushed with untracked files included, even when there were none; <see cref="StashCommands.GetFilesAsync"/>
        /// lists the actual files.
        /// </summary>
        public bool HasUntrackedFiles { get; }

        public override string ToString() => $"{Name}: {Message}";
    }

    /// <summary>Options for applying or popping a stash.</summary>
    public sealed class StashApplyOptions
    {
        /// <summary>Also restore which changes were staged (<c>--index</c>). Can't be combined with <see cref="MergeWithLocalChanges"/>.</summary>
        public bool RestoreIndex { get; set; }

        /// <summary>
        /// Merge the stash into files that also have local changes instead of refusing with
        /// <see cref="StashStatus.LocalChangesWouldBeOverwritten"/>. Overlapping changes become conflicts in which "ours" is the
        /// local version and "theirs" is the stash. After a clean merge, what was staged before stays staged exactly.
        /// Untracked files of the stash still can't replace existing files (<see cref="StashStatus.UntrackedFilesWouldBeOverwritten"/>).
        /// </summary>
        public bool MergeWithLocalChanges { get; set; }
    }

    /// <summary>A stash apply or pop that stopped on conflicts and can still be finished or undone.</summary>
    public sealed class StashApplyInProgress
    {
        internal StashApplyInProgress(string stashSha, StashEntry? stash, bool wasPop, bool mergedWithLocalChanges, IReadOnlyList<string> paths)
        {
            StashSha = stashSha;
            Stash = stash;
            WasPop = wasPop;
            MergedWithLocalChanges = mergedWithLocalChanges;
            Paths = paths;
        }

        /// <summary>The stash that was applied.</summary>
        public string StashSha { get; }

        /// <summary>The stash as it is listed now; null when it was dropped since.</summary>
        public StashEntry? Stash { get; }

        /// <summary>The operation was a pop (git keeps the stash when a pop conflicts).</summary>
        public bool WasPop { get; }

        /// <summary>The stash was merged into local changes (<see cref="StashApplyOptions.MergeWithLocalChanges"/>).</summary>
        public bool MergedWithLocalChanges { get; }

        /// <summary>Every path the stash touches: what <see cref="StashCommands.UndoApplyAsync"/> restores.</summary>
        public IReadOnlyList<string> Paths { get; }
    }

    /// <summary>One file a stash changes.</summary>
    public sealed class StashFile
    {
        internal StashFile(string path, string? originalPath, DiffChangeKind change, bool isUntracked, string revision)
        {
            Path = path;
            OriginalPath = originalPath;
            Change = change;
            IsUntracked = isUntracked;
            Revision = revision;
        }

        /// <summary>Path relative to the repository root, with '/' separators.</summary>
        public string Path { get; }

        /// <summary>The path in the stash's base commit when the file was renamed, otherwise null.</summary>
        public string? OriginalPath { get; }

        /// <summary>How the stash changes the file compared with its base commit.</summary>
        public DiffChangeKind Change { get; }

        /// <summary>The file was untracked when it was stashed (stored in <c>&lt;sha&gt;^3</c>).</summary>
        public bool IsUntracked { get; }

        /// <summary>
        /// Where the stashed content is: <c>&lt;sha&gt;</c>, or <c>&lt;sha&gt;^3</c> for untracked files. Read it with
        /// <c>History.ReadFileAsync(file.Revision, file.Path)</c> (not for <see cref="DiffChangeKind.Deleted"/> files).
        /// </summary>
        public string Revision { get; }

        public override string ToString() => OriginalPath == null ? $"{Change} {Path}" : $"{Change} {OriginalPath} -> {Path}";
    }
}
