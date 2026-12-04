#nullable enable
using System;
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>Parses <c>git push --porcelain</c>: "&lt;flag&gt;\t&lt;from&gt;:&lt;to&gt;\t&lt;summary&gt;" lines.</summary>
    internal static class PushPorcelainParser
    {
        private const string RemotePrefix = "remote:";

        public static List<PushRefUpdate> Parse(string output)
        {
            var updates = new List<PushRefUpdate>();
            foreach (var line in RefParser.SplitLines(output))
            {
                if (line.Length < 3 || line[1] != '\t')
                    continue;

                PushRefStatus status;
                switch (line[0])
                {
                    case ' ': status = PushRefStatus.FastForward; break;
                    case '+': status = PushRefStatus.Forced; break;
                    case '-': status = PushRefStatus.Deleted; break;
                    case '*': status = PushRefStatus.New; break;
                    case '!': status = PushRefStatus.Rejected; break;
                    case '=': status = PushRefStatus.UpToDate; break;
                    default: continue;
                }

                var parts = line.Substring(2).Split('\t');
                var refs = parts[0];
                var colon = refs.IndexOf(':');
                var source = colon >= 0 ? refs.Substring(0, colon) : string.Empty;
                var destination = colon >= 0 ? refs.Substring(colon + 1) : refs;
                var summary = parts.Length > 1 ? parts[1] : string.Empty;

                var rejectReason = PushRejectReason.None;
                var reason = string.Empty;
                if (status == PushRefStatus.Rejected)
                    (rejectReason, reason) = ParseRejection(summary);
                updates.Add(new PushRefUpdate(status, source, destination, summary, rejectReason, reason));
            }
            return updates;
        }

        /// <summary>
        /// Maps a rejection summary ("[rejected] (stale info)", "[remote rejected] (hook declined)", ...) to its reason.
        /// The bracketed status and git's own reasons are fixed porcelain text; a remote's reason is passed through.
        /// </summary>
        private static (PushRejectReason Reason, string Text) ParseRejection(string summary)
        {
            var text = string.Empty;
            var open = summary.IndexOf(" (", StringComparison.Ordinal);
            if (open >= 0 && summary.EndsWith(")", StringComparison.Ordinal))
                text = summary.Substring(open + 2, summary.Length - open - 3);

            if (summary.StartsWith("[remote rejected]", StringComparison.Ordinal))
                return (PushRejectReason.RemoteRejected, text);
            if (!summary.StartsWith("[rejected]", StringComparison.Ordinal))
                return (PushRejectReason.Other, text);

            switch (text)
            {
                case "stale info": return (PushRejectReason.Stale, text);
                case "remote ref updated since checkout": return (PushRejectReason.NotIntegrated, text);
                case "non-fast-forward":
                case "fetch first": return (PushRejectReason.NonFastForward, text);
                case "already exists": return (PushRejectReason.AlreadyExists, text);
                default: return (PushRejectReason.Other, text);
            }
        }

        /// <summary>
        /// The remote's messages from push's standard error: "remote:" lines with the prefix (and one space) and the
        /// trailing padding removed, without progress lines and empty lines.
        /// </summary>
        public static List<string> ParseRemoteMessages(string standardError)
        {
            var messages = new List<string>();
            if (string.IsNullOrEmpty(standardError))
                return messages;

            foreach (var raw in standardError.Split('\n', '\r'))
            {
                if (!raw.StartsWith(RemotePrefix, StringComparison.Ordinal))
                    continue;
                var text = raw.Substring(RemotePrefix.Length).TrimEnd();
                if (text.StartsWith(" ", StringComparison.Ordinal))
                    text = text.Substring(1);
                if (text.Trim().Length == 0 || ProgressParser.TryParse(raw, out _))
                    continue;
                messages.Add(text);
            }
            return messages;
        }
    }
}
