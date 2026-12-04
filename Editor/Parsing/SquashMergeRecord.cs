#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace FlexGit
{
    /// <summary>
    /// What FlexGit remembers about a squash merge it started: stored in <c>&lt;git dir&gt;/flexgit/squash-merge</c> as
    /// NUL-terminated <c>key=value</c> fields, then <c>paths</c> and, per touched path, the path and its index state after
    /// the squash (<see cref="SquashMergeRecord.IndexStates"/>).
    /// </summary>
    internal sealed class SquashMergeRecord
    {
        private const string Header = "flexgit-squash-merge=1";
        private const string PathsMarker = "paths";
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        public SquashMergeRecord(string headSha, string revision, string revisionSha, string backupCommit, string indexTree, string worktreeTree,
            string resultTree, IReadOnlyDictionary<string, string> resultIndex)
        {
            HeadSha = headSha;
            Revision = revision;
            RevisionSha = revisionSha;
            BackupCommit = backupCommit;
            IndexTree = indexTree;
            WorktreeTree = worktreeTree;
            ResultTree = resultTree;
            ResultIndex = resultIndex;
            Paths = resultIndex.Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();
        }

        /// <summary>HEAD when the squash ran (a squash needs a commit to merge into).</summary>
        public string HeadSha { get; }

        public string Revision { get; }

        public string RevisionSha { get; }

        /// <summary>Commit whose tree holds <c>index/</c>, <c>worktree/</c> and <c>result/</c>, kept reachable by a ref.</summary>
        public string BackupCommit { get; }

        /// <summary>The index before the squash (<c>git write-tree</c>).</summary>
        public string IndexTree { get; }

        /// <summary><see cref="IndexTree"/> with the files the squash could overwrite replaced by their contents before it.</summary>
        public string WorktreeTree { get; }

        /// <summary><see cref="IndexTree"/> with the touched paths replaced by their working-tree contents right after the squash.</summary>
        public string ResultTree { get; }

        /// <summary>Per touched path, its index state right after the squash (<see cref="IndexStates"/>).</summary>
        public IReadOnlyDictionary<string, string> ResultIndex { get; }

        /// <summary>The touched paths, sorted.</summary>
        public IReadOnlyList<string> Paths { get; }

        public byte[] Serialize()
        {
            var builder = new StringBuilder();
            void Field(string text) => builder.Append(text).Append('\0');
            Field(Header);
            Field("head=" + HeadSha);
            Field("revision=" + Revision);
            Field("revision-sha=" + RevisionSha);
            Field("backup=" + BackupCommit);
            Field("index=" + IndexTree);
            Field("worktree=" + WorktreeTree);
            Field("result=" + ResultTree);
            Field(PathsMarker);
            foreach (var path in Paths)
            {
                Field(path);
                Field(ResultIndex[path]);
            }
            return s_utf8.GetBytes(builder.ToString());
        }

        /// <summary>Returns null for content that isn't a complete record of this version.</summary>
        public static SquashMergeRecord? Parse(byte[] content)
        {
            if (content == null || content.Length == 0)
                return null;
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(content);
            }
            catch (ArgumentException)
            {
                return null;
            }

            var fields = text.Split('\0');
            if (fields.Length == 0 || fields[0] != Header)
                return null;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            var i = 1;
            for (; i < fields.Length && fields[i] != PathsMarker; i++)
            {
                var separator = fields[i].IndexOf('=');
                if (separator <= 0)
                    return null;
                values[fields[i].Substring(0, separator)] = fields[i].Substring(separator + 1);
            }
            if (i >= fields.Length)
                return null;

            // Pairs of path and state; the text ends with a NUL, so the last field is empty.
            var index = new Dictionary<string, string>(StringComparer.Ordinal);
            for (i++; i + 1 < fields.Length; i += 2)
            {
                if (fields[i].Length == 0 || fields[i + 1].Length == 0)
                    return null;
                index[fields[i]] = fields[i + 1];
            }

            string Required(string key) => values.TryGetValue(key, out var value) ? value : string.Empty;
            var required = new[] { "head", "revision", "revision-sha", "backup", "index", "worktree", "result" }.Select(Required).ToArray();
            if (required.Any(v => v.Length == 0) || index.Count == 0)
                return null;
            return new SquashMergeRecord(required[0], required[1], required[2], required[3], required[4], required[5], required[6], index);
        }

        /// <summary>The state of a path that isn't in the index.</summary>
        public const string Absent = "-";

        /// <summary>An index state with conflict stages (neither "mode sha 0" nor <see cref="Absent"/>).</summary>
        public static bool IsUnmerged(string state) => state != Absent && !state.EndsWith(" 0", StringComparison.Ordinal);

        /// <summary>
        /// The index states of the paths that differ from the tree <c>diff-index --cached --raw -z --no-renames</c> compared
        /// with: <see cref="Absent"/>, "mode sha 0", or for an unmerged path its stages from <paramref name="unmergedOutput"/>
        /// (<c>ls-files -u -z</c>) as "mode sha stage" joined by ','.
        /// </summary>
        public static Dictionary<string, string> IndexStates(string rawDiffOutput, string unmergedOutput)
        {
            var unmerged = ParseStages(unmergedOutput)
                .GroupBy(e => e.Path, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => string.Join(",", g.OrderBy(e => e.Stage).Select(e => e.Mode + " " + e.Sha + " " + e.Stage)),
                    StringComparer.Ordinal);

            var states = new Dictionary<string, string>(StringComparer.Ordinal);
            var fields = (rawDiffOutput ?? string.Empty).Split('\0');
            for (var i = 0; i + 1 < fields.Length; i++)
            {
                var header = fields[i];
                if (!header.StartsWith(":", StringComparison.Ordinal))
                    continue;
                var parts = header.Substring(1).Split(' ');
                var path = fields[++i];
                if (parts.Length < 5 || path.Length == 0)
                    continue;
                var status = parts[4];
                states[path] = status.StartsWith("U", StringComparison.Ordinal)
                    ? (unmerged.TryGetValue(path, out var stages) ? stages : "unmerged")
                    : status.StartsWith("D", StringComparison.Ordinal) ? Absent
                    : parts[1] + " " + parts[3] + " 0";
            }
            // An unmerged path the diff doesn't list (never expected) still counts.
            foreach (var pair in unmerged)
            {
                if (!states.ContainsKey(pair.Key))
                    states[pair.Key] = pair.Value;
            }
            return states;
        }

        /// <summary>Parses <c>ls-files -s -z</c> / <c>ls-files -u -z</c>: "mode sha stage\tpath\0".</summary>
        public static List<(string Path, string Mode, string Sha, int Stage)> ParseStages(string output)
        {
            var entries = new List<(string, string, string, int)>();
            foreach (var record in (output ?? string.Empty).Split('\0'))
            {
                var tab = record.IndexOf('\t');
                if (tab <= 0)
                    continue;
                var parts = record.Substring(0, tab).Split(' ');
                if (parts.Length < 3 || !int.TryParse(parts[2], out var stage))
                    continue;
                entries.Add((record.Substring(tab + 1), parts[0], parts[1], stage));
            }
            return entries;
        }
    }

    /// <summary>Tells a pending squash merge from git's leftover message file.</summary>
    internal static class SquashMergeDetector
    {
        public static string MessagePath(string gitDirectory) => Path.Combine(gitDirectory, "SQUASH_MSG");

        public static string RecordPath(string gitDirectory) => Path.Combine(gitDirectory, "flexgit", "squash-merge");

        /// <summary>The record file, or null when there is none or it can't be read.</summary>
        public static SquashMergeRecord? TryReadRecord(string gitDirectory)
        {
            try
            {
                var path = RecordPath(gitDirectory);
                return File.Exists(path) ? SquashMergeRecord.Parse(File.ReadAllBytes(path)) : null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The record when it belongs to the current HEAD, else null.</summary>
        public static SquashMergeRecord? CurrentRecord(string gitDirectory, RepositoryStatus status)
        {
            var record = TryReadRecord(gitDirectory);
            return record != null && string.Equals(record.HeadSha, status.HeadSha, StringComparison.Ordinal) ? record : null;
        }

        /// <summary>
        /// Some of a squash merge's result is in the index (<paramref name="status"/> of the whole repository): with FlexGit's
        /// record for this HEAD, a path the squash touched is staged or unmerged; without one, any path is. Changes only in
        /// the working tree don't count: unstaging a squash's result ends it, as <c>git reset</c> does.
        /// </summary>
        public static bool HasSquashChanges(RepositoryStatus status, SquashMergeRecord? record)
        {
            var changes = status.Entries.Where(e => e.IsStaged || e.IsConflicted);
            if (record == null)
                return changes.Any();
            var touched = new HashSet<string>(record.Paths, StringComparer.Ordinal);
            return changes.Any(e => touched.Contains(e.Path) || (e.OriginalPath != null && touched.Contains(e.OriginalPath)));
        }

        /// <summary>Where FlexGit notes the SQUASH_MSG it saw with nothing of its squash left (a leftover).</summary>
        public static string StaleMessagePath(string gitDirectory) => Path.Combine(gitDirectory, "flexgit", "stale-squash-message");

        /// <summary>Size and modification time of SQUASH_MSG (a new squash merge rewrites it), or null when there is none.</summary>
        public static string? MessageIdentity(string gitDirectory)
        {
            try
            {
                var file = new FileInfo(MessagePath(gitDirectory));
                return file.Exists
                    ? file.Length.ToString(CultureInfo.InvariantCulture) + " " + file.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                    : null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>The SQUASH_MSG with this identity was noted as a leftover.</summary>
        public static bool IsStale(string gitDirectory, string messageIdentity)
        {
            try
            {
                var path = StaleMessagePath(gitDirectory);
                return File.Exists(path) && File.ReadAllText(path) == messageIdentity;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>Notes the SQUASH_MSG with this identity as a leftover (best effort).</summary>
        public static void MarkStale(string gitDirectory, string messageIdentity)
        {
            var path = StaleMessagePath(gitDirectory);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(temporary, messageIdentity);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(temporary, path);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                UndoSupport.TryDeleteFile(temporary);
            }
        }

        /// <summary>Drops the leftover note (no SQUASH_MSG, or a new squash merge).</summary>
        public static void ForgetStale(string gitDirectory) => UndoSupport.TryDeleteFile(StaleMessagePath(gitDirectory));
    }
}
