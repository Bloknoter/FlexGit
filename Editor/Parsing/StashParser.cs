#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FlexGit
{
    /// <summary>One entry of <c>git diff-tree -z --name-status</c>.</summary>
    internal sealed class NameStatusEntry
    {
        public NameStatusEntry(string path, string? oldPath, DiffChangeKind change)
        {
            Path = path;
            OldPath = oldPath;
            Change = change;
        }

        public string Path { get; }

        /// <summary>The old path of a rename, otherwise null.</summary>
        public string? OldPath { get; }

        public DiffChangeKind Change { get; }
    }

    /// <summary>Parses <c>git stash list</c> (with <see cref="ListFormat"/>) and the plumbing output stash operations read.</summary>
    internal static class StashParser
    {
        /// <summary>Selector, sha, reflog subject, committer date, parents: NUL-separated, one stash per line.</summary>
        public const string ListFormat = "%gd%x00%H%x00%gs%x00%cI%x00%P";

        private const string NoBranch = "(no branch)";

        private static readonly Regex s_stashIndex = new Regex(@"\{(\d+)\}", RegexOptions.Compiled);

        public static List<StashEntry> ParseList(string output)
        {
            var entries = new List<StashEntry>();
            foreach (var line in RefParser.SplitLines(output))
            {
                var f = line.Split('\0');
                if (f.Length < 5)
                    continue;
                var match = s_stashIndex.Match(f[0]);
                var index = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : entries.Count;
                var parents = f[4].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                ParseSubject(f[2], out var branch, out var description, out var hasMessage);
                entries.Add(new StashEntry(index, f[0], f[1], f[2], RefParser.ParseDate(f[3]), branch, description, hasMessage,
                    parents.Length > 0 ? parents[0] : string.Empty, parents.Length > 2));
            }
            return entries;
        }

        /// <summary>
        /// Splits "On &lt;branch&gt;: message" / "WIP on &lt;branch&gt;: abc1234 subject". Branch names can't contain ':', so the
        /// first ": " ends the branch. Anything else (e.g. "autostash") is a message without a branch.
        /// </summary>
        public static void ParseSubject(string subject, out string? branch, out string description, out bool hasMessage)
        {
            subject ??= string.Empty;
            string rest;
            if (subject.StartsWith("WIP on ", StringComparison.Ordinal))
            {
                rest = subject.Substring("WIP on ".Length);
                hasMessage = false;
            }
            else if (subject.StartsWith("On ", StringComparison.Ordinal))
            {
                rest = subject.Substring("On ".Length);
                hasMessage = true;
            }
            else
            {
                branch = null;
                description = subject;
                hasMessage = true;
                return;
            }

            var separator = rest.IndexOf(": ", StringComparison.Ordinal);
            if (separator <= 0)
            {
                branch = null;
                description = subject;
                hasMessage = true;
                return;
            }

            var name = rest.Substring(0, separator);
            branch = name == NoBranch ? null : name;
            description = rest.Substring(separator + 2);
        }

        /// <summary>The branch part of a stash message ("(no branch)" when there is none), for <c>git stash store</c>.</summary>
        public static string FormatMessage(string? branch, string description) => "On " + (branch ?? NoBranch) + ": " + description;

        /// <summary>Reads <c>git diff-tree -z --name-status</c>: a status field, then one path (two for renames and copies).</summary>
        public static List<NameStatusEntry> ParseNameStatus(string output)
        {
            var fields = (output ?? string.Empty).Split('\0');
            var entries = new List<NameStatusEntry>();
            var i = 0;
            while (i < fields.Length)
            {
                var status = fields[i++];
                if (status.Length == 0)
                    continue;
                var code = status[0];
                if ((code == 'R' || code == 'C') && i + 1 < fields.Length)
                {
                    var from = fields[i++];
                    var to = fields[i++];
                    entries.Add(code == 'R'
                        ? new NameStatusEntry(to, from, DiffChangeKind.Renamed)
                        : new NameStatusEntry(to, null, DiffChangeKind.Added));
                    continue;
                }
                if (i >= fields.Length)
                    break;
                var path = fields[i++];
                var change = code switch
                {
                    'A' => DiffChangeKind.Added,
                    'D' => DiffChangeKind.Deleted,
                    _ => DiffChangeKind.Modified
                };
                entries.Add(new NameStatusEntry(path, null, change));
            }
            return entries;
        }

        /// <summary>Splits NUL-terminated output (<c>-z</c>) into its non-empty items.</summary>
        public static List<string> SplitNul(string output)
        {
            var items = new List<string>();
            foreach (var item in (output ?? string.Empty).Split('\0'))
            {
                if (item.Length > 0)
                    items.Add(item);
            }
            return items;
        }
    }

    /// <summary>
    /// What FlexGit remembers about a stash apply that stopped on conflicts: stored in <c>&lt;git dir&gt;/flexgit/stash-apply</c>
    /// as NUL-terminated <c>key=value</c> fields, then <c>paths</c> and the touched paths.
    /// </summary>
    internal sealed class StashApplyRecord
    {
        private const string Header = "flexgit-stash-apply=1";
        private const string PathsMarker = "paths";
        private static readonly UTF8Encoding s_utf8 = new UTF8Encoding(false);

        public StashApplyRecord(string stashSha, bool wasPop, bool mergedWithLocalChanges, string? headSha, string backupCommit,
            string indexTree, string worktreeTree, IReadOnlyList<string> paths)
        {
            StashSha = stashSha;
            WasPop = wasPop;
            MergedWithLocalChanges = mergedWithLocalChanges;
            HeadSha = headSha;
            BackupCommit = backupCommit;
            IndexTree = indexTree;
            WorktreeTree = worktreeTree;
            Paths = paths;
        }

        public string StashSha { get; }

        public bool WasPop { get; }

        public bool MergedWithLocalChanges { get; }

        /// <summary>HEAD when the stash was applied; null on a branch without commits.</summary>
        public string? HeadSha { get; }

        /// <summary>Commit whose tree holds <c>index/</c> and <c>worktree/</c>, kept reachable by a ref.</summary>
        public string BackupCommit { get; }

        /// <summary>The index before the apply (<c>git write-tree</c>).</summary>
        public string IndexTree { get; }

        /// <summary>The index tree with the touched paths replaced by their working-tree contents before the apply.</summary>
        public string WorktreeTree { get; }

        public IReadOnlyList<string> Paths { get; }

        public byte[] Serialize()
        {
            var builder = new StringBuilder();
            void Field(string text) => builder.Append(text).Append('\0');
            Field(Header);
            Field("stash=" + StashSha);
            Field("pop=" + (WasPop ? "1" : "0"));
            Field("merge=" + (MergedWithLocalChanges ? "1" : "0"));
            Field("head=" + (HeadSha ?? string.Empty));
            Field("backup=" + BackupCommit);
            Field("index=" + IndexTree);
            Field("worktree=" + WorktreeTree);
            Field(PathsMarker);
            foreach (var path in Paths)
                Field(path);
            return s_utf8.GetBytes(builder.ToString());
        }

        /// <summary>Returns null for content that isn't a complete record of this version.</summary>
        public static StashApplyRecord? Parse(byte[] content)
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

            var paths = new List<string>();
            for (i++; i < fields.Length; i++)
            {
                if (fields[i].Length > 0)
                    paths.Add(fields[i]);
            }

            string Required(string key) => values.TryGetValue(key, out var value) && value.Length > 0 ? value : string.Empty;
            var stash = Required("stash");
            var backup = Required("backup");
            var index = Required("index");
            var worktree = Required("worktree");
            if (stash.Length == 0 || backup.Length == 0 || index.Length == 0 || worktree.Length == 0 ||
                !values.TryGetValue("pop", out var pop) || !values.TryGetValue("merge", out var merge) || !values.TryGetValue("head", out var head))
                return null;

            return new StashApplyRecord(stash, pop == "1", merge == "1", head.Length == 0 ? null : head, backup, index, worktree, paths);
        }
    }
}
