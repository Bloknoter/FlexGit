#nullable enable
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>A squash merge whose result isn't committed yet (<see cref="RepositoryState.SquashMerging"/>).</summary>
    public sealed class SquashMergeInfo
    {
        internal SquashMergeInfo(string? revision, string? revisionSha, string message, IReadOnlyList<string> conflictedPaths,
            IReadOnlyList<string> paths, bool canUndo)
        {
            Revision = revision;
            RevisionSha = revisionSha;
            Message = message;
            ConflictedPaths = conflictedPaths;
            Paths = paths;
            CanUndo = canUndo;
        }

        /// <summary>The revision as passed to <see cref="GitRepository.MergeAsync"/>, e.g. "feature"; null when FlexGit didn't start the squash.</summary>
        public string? Revision { get; }

        /// <summary>The commit that was squashed; null when FlexGit didn't start the squash.</summary>
        public string? RevisionSha { get; }

        /// <summary>
        /// git's prepared commit message (<c>SQUASH_MSG</c>: "Squashed commit of the following:" and the squashed commits).
        /// <see cref="GitRepository.CommitAsync"/> with a null message, or <see cref="GitRepository.ContinueMergeAsync"/>, uses it.
        /// </summary>
        public string Message { get; }

        public bool HasConflicts => ConflictedPaths.Count > 0;

        /// <summary>Unmerged paths, sorted.</summary>
        public IReadOnlyList<string> ConflictedPaths { get; }

        /// <summary>
        /// The paths the squash changed in the index, sorted. When FlexGit didn't start the squash it can't know them, and
        /// these are the staged and unmerged paths instead.
        /// </summary>
        public IReadOnlyList<string> Paths { get; }

        /// <summary>
        /// FlexGit started this squash and kept what <see cref="GitRepository.UndoSquashMergeAsync"/> needs. False for a squash
        /// started by git itself or another tool.
        /// </summary>
        public bool CanUndo { get; }

        public override string ToString() => $"Squash merge of {Revision ?? "?"}: {Paths.Count} path(s), {ConflictedPaths.Count} conflicted";
    }
}
