#nullable enable
using System;
using System.Collections.Generic;

namespace FlexGit
{
    /// <summary>
    /// Maps a remote ref to its remote-tracking ref through the remote's fetch refspecs, the way git does for
    /// <c>--force-with-lease</c> (<c>query_refspecs</c>): a matching negative refspec means no tracking ref, refspecs without a
    /// destination are skipped, and the first match wins. A pattern has one <c>*</c> on each side.
    /// </summary>
    internal static class RefSpecMapper
    {
        public static string? MapToTracking(IEnumerable<string> fetchRefSpecs, string remoteRef)
        {
            var specs = new List<(string Source, string? Destination, bool Negative)>();
            foreach (var raw in fetchRefSpecs)
            {
                var spec = raw.Trim();
                if (spec.Length == 0)
                    continue;
                if (spec[0] == '^')
                {
                    specs.Add((spec.Substring(1), null, true));
                    continue;
                }
                if (spec[0] == '+')
                    spec = spec.Substring(1);
                var colon = spec.IndexOf(':');
                specs.Add(colon < 0 ? (spec, null, false) : (spec.Substring(0, colon), spec.Substring(colon + 1), false));
            }

            foreach (var (source, _, negative) in specs)
            {
                if (negative && Match(source, remoteRef, out _))
                    return null;
            }

            foreach (var (source, destination, negative) in specs)
            {
                if (negative || string.IsNullOrEmpty(destination))
                    continue;
                if (!Match(source, remoteRef, out var matched))
                    continue;
                if (matched == null)
                    return destination;
                var star = destination!.IndexOf('*');
                return star < 0 ? destination : destination.Substring(0, star) + matched + destination.Substring(star + 1);
            }
            return null;
        }

        /// <summary>Exact match (<paramref name="matched"/> null) or a one-star pattern match (<paramref name="matched"/> = the star's part).</summary>
        private static bool Match(string pattern, string name, out string? matched)
        {
            matched = null;
            var star = pattern.IndexOf('*');
            if (star < 0)
                return string.Equals(pattern, name, StringComparison.Ordinal);

            var prefix = pattern.Substring(0, star);
            var suffix = pattern.Substring(star + 1);
            if (name.Length < prefix.Length + suffix.Length ||
                !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            matched = name.Substring(prefix.Length, name.Length - prefix.Length - suffix.Length);
            return true;
        }
    }
}
