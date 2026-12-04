#nullable enable
namespace FlexGit
{
    /// <summary>One file a commit changes compared with its first parent (or with the empty tree for a root commit).</summary>
    public sealed class CommitFile
    {
        internal CommitFile(string path, string? originalPath, DiffChangeKind change)
        {
            Path = path;
            OriginalPath = originalPath;
            Change = change;
        }

        /// <summary>Path relative to the repository root, with '/' separators.</summary>
        public string Path { get; }

        /// <summary>The path in the parent commit when the file was renamed or copied, otherwise null.</summary>
        public string? OriginalPath { get; }

        /// <summary>How the commit changes the file.</summary>
        public DiffChangeKind Change { get; }
    }
}
