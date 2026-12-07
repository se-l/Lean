using System;
using System.Collections.Generic;
using System.Linq;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Who asked for the price.
    ///
    /// The pricer round-trip stats say WHAT was calculated (Delta:#…, IV:#…) and the cache stats
    /// say whether the book served it, but neither says which algorithm path drove the call. With
    /// ~8k IV solves per bar the difference matters: the utility loop builds two utilities per
    /// scoped option, the quote indicator solves one IV per contract per quote bar, and risk /
    /// order logging add more. This thread-static tag lets <see cref="OptionContractWrap"/> count
    /// every IV/greek solve by caller; <see cref="StatsSinceLast"/> prints the interval delta with
    /// the run total in brackets, next to the other two lines.
    ///
    /// Cost: one lock + dictionary bump per solve (~10k/bar), negligible against the solve itself.
    /// </summary>
    public static class PricingCallSite
    {
        [ThreadStatic] private static string _phase;

        private static readonly object Gate = new();
        private static readonly Dictionary<string, Dictionary<string, long>> Counts = new();
        private static readonly Dictionary<string, Dictionary<string, long>> Last = new();
        // Wall time per caller x kind, so the log answers "who spends the pricer budget", not just
        // "who calls it". One bump per ROUND TRIP (recorded in the pricing pool), so cache hits are
        // not counted as pricer work.
        private static readonly Dictionary<string, Dictionary<string, double>> Millis = new();
        private static readonly Dictionary<string, Dictionary<string, double>> MillisLast = new();

        /// <summary>Current caller tag; untagged work reports as <c>Other</c>.</summary>
        public static string Phase => _phase ?? "Other";

        /// <summary>Tags every solve on this thread until the returned scope is disposed.</summary>
        public static IDisposable Scope(string phase)
        {
            var previous = _phase;
            _phase = phase;
            return new Restore(previous);
        }

        /// <summary>Records one completed pricer round trip: count plus wall time, by caller.</summary>
        public static void Record(string kind, double milliseconds)
        {
            var phase = Phase;
            lock (Gate)
            {
                if (!Counts.TryGetValue(phase, out var map))
                {
                    Counts[phase] = map = new Dictionary<string, long>();
                }
                map.TryGetValue(kind, out var n);
                map[kind] = n + 1;

                if (!Millis.TryGetValue(phase, out var times))
                {
                    Millis[phase] = times = new Dictionary<string, double>();
                }
                times.TryGetValue(kind, out var ms);
                times[kind] = ms + milliseconds;
            }
        }

        /// <summary>Counts one accessor call for the current caller tag (includes cache hits).</summary>
        public static void Count(string kind)
        {
            var phase = Phase;
            lock (Gate)
            {
                if (!Counts.TryGetValue(phase, out var map))
                {
                    Counts[phase] = map = new Dictionary<string, long>();
                }
                map.TryGetValue(kind, out var n);
                map[kind] = n + 1;
            }
        }

        /// <summary>
        /// <c>UtilityLoop IV:#123(8195) Delta:#40(1639) | Other …</c> —
        /// interval delta first, run total in brackets, per caller and per kind.
        /// </summary>
        public static string StatsSinceLast()
        {
            lock (Gate)
            {
                var parts = new List<(double Ms, string Text)>();
                foreach (var phaseEntry in Counts.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!Last.TryGetValue(phaseEntry.Key, out var previous))
                    {
                        Last[phaseEntry.Key] = previous = new Dictionary<string, long>();
                    }
                    if (!MillisLast.TryGetValue(phaseEntry.Key, out var previousMs))
                    {
                        MillisLast[phaseEntry.Key] = previousMs = new Dictionary<string, double>();
                    }
                    Millis.TryGetValue(phaseEntry.Key, out var totalMs);

                    var bits = new List<string>();
                    double phaseMs = 0;
                    foreach (var kindEntry in phaseEntry.Value.OrderBy(k => k.Key, StringComparer.Ordinal))
                    {
                        previous.TryGetValue(kindEntry.Key, out var before);
                        long delta = kindEntry.Value - before;
                        double kindTotal = 0;
                        totalMs?.TryGetValue(kindEntry.Key, out kindTotal);
                        previousMs.TryGetValue(kindEntry.Key, out double kindBefore);
                        double deltaMs = kindTotal - kindBefore;
                        phaseMs += deltaMs;
                        if (delta != 0 || kindEntry.Value != 0)
                        {
                            bits.Add($"{kindEntry.Key}:#{delta}({kindEntry.Value}) avg={(delta > 0 ? deltaMs / delta : 0):0.0}ms");
                        }
                        previous[kindEntry.Key] = kindEntry.Value;
                        previousMs[kindEntry.Key] = kindTotal;
                    }
                    if (bits.Count > 0)
                    {
                        parts.Add((phaseMs, $"{phaseEntry.Key} tot={phaseMs:0}ms {string.Join(" ", bits)}"));
                    }
                }

                // Biggest spender first: that is the answer to "who is using the pricer".
                parts.Sort((a, b) => b.Ms.CompareTo(a.Ms));
                return parts.Count > 0
                    ? string.Join(" | ", parts.Select(p => p.Text))
                    : "no pricing calls in this interval";
            }
        }

        /// <summary>Restores the previous tag when the scope ends (nesting-safe).</summary>
        private sealed class Restore : IDisposable
        {
            private readonly string _previous;

            public Restore(string previous) => _previous = previous;

            public void Dispose() => _phase = _previous;
        }
    }
}
