#nullable enable
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>The first commits of a selection (newest first) plus the exact number of commits in the whole selection.</summary>
    public sealed class CommitList
    {
        internal CommitList(IReadOnlyList<CommitInfo> commits, int totalCount)
        {
            Commits = commits;
            TotalCount = totalCount;
        }

        /// <summary>The newest commits, at most the requested number.</summary>
        public IReadOnlyList<CommitInfo> Commits { get; }

        /// <summary>How many commits the selection has in total.</summary>
        public int TotalCount { get; }

        /// <summary>True when <see cref="Commits"/> doesn't hold all of them.</summary>
        public bool HasMore => TotalCount > Commits.Count;

        public override string ToString() => $"{Commits.Count} of {TotalCount} commit(s)";
    }
}
