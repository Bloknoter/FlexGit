#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace FlexGit
{
    /// <summary>Set operations on repository-relative paths ('/' separators).</summary>
    internal static class PathSets
    {
        /// <summary>
        /// The local paths that collide with <paramref name="others"/>: the same path, or one is a folder of the other
        /// (a local file "a" blocks "a/b" and the other way round). Sorted, ordinal.
        /// </summary>
        public static List<string> Overlapping(IEnumerable<string> localPaths, IEnumerable<string> others)
        {
            var otherPaths = new HashSet<string>(others, StringComparer.Ordinal);
            var otherFolders = new HashSet<string>(otherPaths.SelectMany(ParentFolders), StringComparer.Ordinal);
            return localPaths
                .Where(p => otherPaths.Contains(p) || otherFolders.Contains(p) || ParentFolders(p).Any(otherPaths.Contains))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>"a/b/c" → "a/b", "a".</summary>
        public static IEnumerable<string> ParentFolders(string path)
        {
            for (var slash = path.LastIndexOf('/'); slash > 0; slash = path.LastIndexOf('/', slash - 1))
                yield return path.Substring(0, slash);
        }
    }
}
