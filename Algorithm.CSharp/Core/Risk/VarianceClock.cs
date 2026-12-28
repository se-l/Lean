using System;
using System.Collections.Generic;
using System.IO;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Configuration;
using QuantConnect.Logging;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    /// <summary>
    /// Diurnal variance clock: `tau` in variance-days between two instants — the Lean reader of
    /// Fino's `DiurnalClock.shape_integral` / `SessionClock.tau_between`, computed by the Rust
    /// crate (`finorust_tau_between`) so both sides share one implementation.
    ///
    /// The profile JSON is Fino's `diurnal_shape_&lt;sym&gt;.json`, synced through the rclone data
    /// plane at `&lt;data&gt;/equity/usa/variance-clock/&lt;sym lowercase&gt;.json` (same tree as the
    /// other `data/equity/usa/...` files). Times are ET wall clock (the algorithm's own clock).
    /// </summary>
    public static class VarianceClock
    {
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, byte[]> Cache =
            new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        private static bool _warned;

        private static string[] Roots()
        {
            var list = new List<string>();
            string env = Environment.GetEnvironmentVariable("VARIANCE_CLOCK_DIR");
            if (!string.IsNullOrWhiteSpace(env)) list.Add(env);
            string folder = Config.Get("data-folder", string.Empty);
            if (!string.IsNullOrWhiteSpace(folder)) list.Add(Path.Combine(folder, "equity", "usa", "variance-clock"));
            list.Add("/home/seb/rclone/s3-trade/data/equity/usa/variance-clock");
            list.Add("/trade/data/equity/usa/variance-clock");
            return list.ToArray();
        }

        /// <summary>The profile JSON bytes for <paramref name="symbol"/>, or null when absent.</summary>
        public static byte[] Profile(string symbol)
        {
            if (string.IsNullOrEmpty(symbol)) return null;
            lock (Gate)
            {
                if (Cache.TryGetValue(symbol, out byte[] cached)) return cached;
                string file = symbol.ToLowerInvariant() + ".json";
                foreach (string root in Roots())
                {
                    try
                    {
                        string path = Path.Combine(root, file);
                        if (File.Exists(path))
                        {
                            byte[] bytes = File.ReadAllBytes(path);
                            Cache[symbol] = bytes;
                            Log.Trace($"VarianceClock: {symbol} profile {path} ({bytes.Length} bytes)");
                            return bytes;
                        }
                    }
                    catch (Exception error)
                    {
                        Log.Trace($"VarianceClock: {root} skipped — {error.Message}");
                    }
                }
                if (!_warned)
                {
                    _warned = true;
                    Log.Trace($"VarianceClock: no profile for {symbol} (looked in {string.Join(", ", Roots())}) — calendar time stays");
                }
                return null;
            }
        }

        /// <summary>ET wall clock encoded as epoch seconds — the Rust crate's input convention.</summary>
        public static double EtSeconds(DateTime etWallClock) =>
            (etWallClock - new DateTime(1970, 1, 1, 0, 0, 0)).TotalSeconds;

        /// <summary>
        /// tau between two ET wall-clock instants in variance-days; NaN when the profile is
        /// missing (callers fall back to calendar time).
        /// </summary>
        public static double TauBetweenOrNaN(string symbol, DateTime t0, DateTime t1)
        {
            byte[] json = Profile(symbol);
            if (json == null) return double.NaN;
            try
            {
                return RustPricingClient.TauBetween(json, EtSeconds(t0), EtSeconds(t1));
            }
            catch (Exception error)
            {
                if (!_warned)
                {
                    _warned = true;
                    Log.Trace($"VarianceClock: tau failed for {symbol} — {error.Message}");
                }
                return double.NaN;
            }
        }

        /// <summary>tau in variance-days; 0 when the profile is missing.</summary>
        public static double TauBetween(string symbol, DateTime t0, DateTime t1)
        {
            double v = TauBetweenOrNaN(symbol, t0, t1);
            return double.IsNaN(v) ? 0.0 : v;
        }
    }
}
