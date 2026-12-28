using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

using QuantConnect.Algorithm.CSharp.Core;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Drop-in replacement for the old ZMQ pricing client, backed by the Rust
    /// scalar PricingEngine via the <c>finorust</c> C ABI.
    ///
    /// The old Julia ZMQ path was the scalar CPU pricer (PricerZMQ.dispatch), so this
    /// client calls the scalar Rust functions.  There is no CUDA context, no NVRTC
    /// and no socket: the native library is a portable ~500 KB cdylib.
    ///
    /// Market data comes from <see cref="PricerEnvProvider.GetEnv"/>, the same
    /// cached curve/dividend bundle the Julia server resolved, so both sides price
    /// the identical environment.
    /// </summary>
    public sealed class RustPricingClient : IDisposable
    {
        private const string Dll = "finorust";
        private static readonly Action<string> _log = Console.WriteLine;

        public static Action<string> Logger;
        public static double SlowCallThresholdMs = 50;

        /// <summary>Kept for API compatibility; the native path is stateless.</summary>
        public PricerBudget Budget { get; }
        private readonly bool _ownsBudget;

        private static readonly object _statsLock = new object();
        private static long _calls;
        private static double _totalMs;
        private static double _maxMs;
        private static long _lastCalls;
        private static double _lastTotalMs;
        private static long _lastSnapshotTicks = Stopwatch.GetTimestamp();
        private static readonly long[] _cmdCalls = new long[16];
        private static readonly double[] _cmdTotalMs = new double[16];
        private static readonly double[] _cmdMaxMs = new double[16];

        private static class Native
        {
            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_price(
                byte isCall, double s, double k, double t, double sigma,
                [In] float[] ratesTimes, [In] float[] ratesCurve, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                int timeSteps, int spaceSteps, out float result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_iv(
                byte isCall, double s, double k, double t, double price,
                [In] float[] ratesTimes, [In] float[] ratesCurve, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                int timeSteps, int spaceSteps,
                double vMin, double vMax, double tol, out float result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_greek(
                int greekId, byte isCall, double s, double k, double t, double sigma,
                [In] float[] ratesTimes, [In] float[] ratesCurve, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                double dSpot, double dSigma, double dTime,
                int timeSteps, int spaceSteps, out float result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_greeks(
                byte isCall, double s, double k, double t, double sigma,
                [In] float[] ratesTimes, [In] float[] ratesCurve, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                double dSpot, double dSigma, double dTime,
                int timeSteps, int spaceSteps, ushort mask, [Out] float[] outGreeks);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_mny_fwd(
                double s, double k, double t,
                [In] float[] ratesTimes, [In] float[] ratesCurve, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                out float result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_tau_between(
                [In] byte[] json, UIntPtr jsonLen,
                double t0EtSecs, double t1EtSecs, out double result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_price_w(
                [In] byte[] json, UIntPtr jsonLen, double tsEtSecs, double tExpiryEtSecs, double w,
                byte isCall, double s, double k,
                [In] float[] ratesCurve, [In] float[] ratesTimes, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                int timeSteps, int spaceSteps, out float result);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern int finorust_greeks_w(
                [In] byte[] json, UIntPtr jsonLen, double tsEtSecs, double tExpiryEtSecs, double w,
                byte isCall, double s, double k,
                [In] float[] ratesCurve, [In] float[] ratesTimes, int nRates,
                [In] float[] divAmounts, [In] float[] divTimes, int nDivs,
                int timeSteps, int spaceSteps, [In, Out] float[] result5);

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr finorust_last_error();

            [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
            internal static extern IntPtr finorust_version();
        }

        /// <summary>
        /// Signature-compatible with the old pricing client so a call site can
        /// swap the concrete type without touching construction.  <paramref name="endpoint"/>
        /// and the budget are unused by the stateless native path.
        /// </summary>
        public RustPricingClient(string endpoint = null, int maxInFlight = 0, PricerBudget budget = null)
        {
            _ = endpoint;
            Budget = budget ?? new PricerBudget(maxInFlight > 0 ? maxInFlight : PricerBudget.DefaultCapacity);
            _ownsBudget = budget == null;
            _ = Version;   // force the native load here, not on the first price
        }

        /// <summary>Native library version (forces the DllImport resolution).</summary>
        public static string Version
        {
            get
            {
                IntPtr ptr = Native.finorust_version();
                return ptr == IntPtr.Zero ? "?" : Marshal.PtrToStringAnsi(ptr);
            }
        }

        /// <summary>
        /// Variance-time tau between two ET wall-clock instants (epoch seconds, naive ET), in
        /// variance-days — the Rust twin of Fino's `DiurnalClock.shape_integral`. `json` is the
        /// diurnal profile file.
        /// </summary>
        public static double TauBetween(byte[] json, double t0EtSecs, double t1EtSecs)
        {
            int rc = Native.finorust_tau_between(json, (UIntPtr)json.Length, t0EtSecs, t1EtSecs, out double value);
            Check(rc);
            return value;
        }

        // ── Variance-time (w = σ²T, diurnal-clock grid) ────────────────────────

        /// <summary>
        /// Variance-time price: state is total implied variance <paramref name="w"/>; expiry and
        /// the evaluation instant are ET wall-clock DateTimes. NaN when the ticker has no clock
        /// profile. Twin of Fino's `VarianceTimePricing.get_v_price_w`.
        /// </summary>
        public double PriceW(bool isCall, double s, double k, double w, DateTime tsEt, DateTime expiryEt,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            int timeSteps = 0, int spaceSteps = 0)
        {
            byte[] json = Core.Risk.VarianceClock.Profile(ticker);
            if (json == null) return double.NaN;
            var env = Env(ticker, calcTimeUtc);
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_price_w(json, (UIntPtr)json.Length,
                Core.Risk.VarianceClock.EtSeconds(tsEt), Core.Risk.VarianceClock.EtSeconds(expiryEt), w,
                isCall ? (byte)1 : (byte)0, s, k,
                env.Rates, env.Times, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                timeSteps, spaceSteps, out float result));
            Record(PricingCommand.Price, sw.Elapsed.TotalMilliseconds);
            return result;
        }

        /// <summary>
        /// Variance-time greeks: (price, delta, gamma, vega_w = ∂V/∂w, theta_w = −v(t)·∂V/∂w).
        /// NaN tuple when the ticker has no clock profile. Twin of Fino's
        /// `VarianceTimePricing.get_v_greeks_w`.
        /// </summary>
        public (double price, double delta, double gamma, double vegaW, double thetaW) GreeksW(
            bool isCall, double s, double k, double w, DateTime tsEt, DateTime expiryEt,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            int timeSteps = 0, int spaceSteps = 0)
        {
            byte[] json = Core.Risk.VarianceClock.Profile(ticker);
            if (json == null) return (double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
            var env = Env(ticker, calcTimeUtc);
            var out5 = new float[5];
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_greeks_w(json, (UIntPtr)json.Length,
                Core.Risk.VarianceClock.EtSeconds(tsEt), Core.Risk.VarianceClock.EtSeconds(expiryEt), w,
                isCall ? (byte)1 : (byte)0, s, k,
                env.Rates, env.Times, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                timeSteps, spaceSteps, out5));
            Record(PricingCommand.Delta, sw.Elapsed.TotalMilliseconds);
            return (out5[0], out5[1], out5[2], out5[3], out5[4]);
        }

        private static void Check(int rc)
        {
            if (rc == 0) return;
            IntPtr ptr = Native.finorust_last_error();
            string message = ptr == IntPtr.Zero ? "unknown error" : Marshal.PtrToStringAnsi(ptr);
            throw new InvalidOperationException("Rust pricing: " + message);
        }

        private static PricerEnvProvider.EnvData Env(string ticker, long calcTimeUtc)
        {
            var calcDate = DateTimeOffset.FromUnixTimeSeconds(calcTimeUtc).UtcDateTime.Date;
            return PricerEnvProvider.GetEnv(ticker, calcDate);
        }

        private static void Record(PricingCommand command, double elapsedMs)
        {
            int idx = (int)command;
            lock (_statsLock)
            {
                _calls++;
                _totalMs += elapsedMs;
                if (elapsedMs > _maxMs) _maxMs = elapsedMs;
                if (idx >= 0 && idx < _cmdCalls.Length)
                {
                    _cmdCalls[idx]++;
                    _cmdTotalMs[idx] += elapsedMs;
                    if (elapsedMs > _cmdMaxMs[idx]) _cmdMaxMs[idx] = elapsedMs;
                }
            }
            if (elapsedMs >= SlowCallThresholdMs)
            {
                var logger = Logger;
                if (logger != null) logger($"RustPricing: cmd={command}, ms={elapsedMs:0.0}");
            }
        }

        // ── Core greeks ──────────────────────────────────────────────────────

        public double Price(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
        {
            if (double.IsNaN(sigma)) return double.NaN;
            var env = Env(ticker, calcTimeUtc);
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_price(isCall ? (byte)1 : (byte)0, s, k, t, sigma,
                env.Times, env.Rates, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                timeSteps, spaceSteps, out float result));
            Record(PricingCommand.Price, sw.Elapsed.TotalMilliseconds);
            return result;
        }

        public double IV(bool isCall, double s, double k, double t, double price,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0,
            float volMin = 0f, float volMax = 0f, float tol = 0f)
        {
            if (double.IsNaN(price)) return double.NaN;
            var env = Env(ticker, calcTimeUtc);
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_iv(isCall ? (byte)1 : (byte)0, s, k, t, price,
                env.Times, env.Rates, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                timeSteps, spaceSteps, volMin, volMax, tol, out float result));
            Record(PricingCommand.IV, sw.Elapsed.TotalMilliseconds);
            return result;
        }

        private double Greek(PricingCommand command, int greekId,
            bool isCall, double s, double k, double t, double sigma,
            long calcTimeUtc, string ticker, string yieldCurve,
            double dSpot, double dSigma, double dTime, int timeSteps, int spaceSteps)
        {
            if (double.IsNaN(sigma)) return double.NaN;
            var env = Env(ticker, calcTimeUtc);
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_greek(greekId, isCall ? (byte)1 : (byte)0, s, k, t, sigma,
                env.Times, env.Rates, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                dSpot, dSigma, dTime, timeSteps, spaceSteps, out float result));
            Record(command, sw.Elapsed.TotalMilliseconds);
            return result;
        }

        public double Delta(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Delta, 0, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Gamma(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Gamma, 1, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Theta(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Theta, 2, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Vega(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Vega, 3, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Speed(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Speed, 4, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double GammaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.GammaDecay, 5, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double GammaVol(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.GammaVol, 6, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double ThetaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.ThetaDecay, 7, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double VegaDecay(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.VegaDecay, 8, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Vanna(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Vanna, 9, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        public double Volga(bool isCall, double s, double k, double t, double sigma,
            double price, long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0)
            => Greek(PricingCommand.Volga, 10, isCall, s, k, t, sigma,
                calcTimeUtc, ticker, yieldCurve, dSpot, dSigma, dTime, timeSteps, spaceSteps);

        /// <summary>All requested greeks in the server order; masked entries are NaN.</summary>
        public double[] Greeks(bool isCall, double s, double k, double t, double sigma, double price,
            long calcTimeUtc, string ticker, string yieldCurve = "YC",
            double dSpot = 0.0, double dSigma = 0.0, double dTime = 0.0,
            int timeSteps = 0, int spaceSteps = 0, ushort greekMask = GreekMask.All)
        {
            if (double.IsNaN(sigma)) return null;
            var env = Env(ticker, calcTimeUtc);
            var values = new float[11];
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_greeks(isCall ? (byte)1 : (byte)0, s, k, t, sigma,
                env.Times, env.Rates, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                dSpot, dSigma, dTime, timeSteps, spaceSteps, greekMask, values));
            Record(PricingCommand.Greeks, sw.Elapsed.TotalMilliseconds);

            var result = new double[11];
            for (int i = 0; i < result.Length; i++) result[i] = values[i];
            return result;
        }

        public double MnyFwd(double s, double k, double t, long calcTimeUtc, string ticker,
            string yieldCurve = "YC")
        {
            var env = Env(ticker, calcTimeUtc);
            var sw = Stopwatch.StartNew();
            Check(Native.finorust_mny_fwd(s, k, t,
                env.Times, env.Rates, env.Times.Length, env.Amounts, env.DivTimes, env.Amounts.Length,
                out float result));
            Record(PricingCommand.MnyFwd, sw.Elapsed.TotalMilliseconds);
            return result;
        }

        // ── Stats / lifecycle ────────────────────────────────────────────────

        public (long lateReplies, long timeouts, long malformed) TransportSnapshot() => (0, 0, 0);

        public static (long calls, double totalMs) Snapshot()
        {
            lock (_statsLock) return (_calls, _totalMs);
        }

        public static (long calls, double totalMs) Delta(long callsBefore, double totalMsBefore)
        {
            var now = Snapshot();
            return (now.calls - callsBefore, now.totalMs - totalMsBefore);
        }

        public static void ResetStats()
        {
            lock (_statsLock)
            {
                _calls = 0;
                _totalMs = 0;
                _maxMs = 0;
                Array.Clear(_cmdCalls, 0, _cmdCalls.Length);
                Array.Clear(_cmdTotalMs, 0, _cmdTotalMs.Length);
                Array.Clear(_cmdMaxMs, 0, _cmdMaxMs.Length);
                _lastCalls = 0;
                _lastTotalMs = 0;
                _lastSnapshotTicks = Stopwatch.GetTimestamp();
            }
        }

        public static string StatsSnapshot()
        {
            lock (_statsLock)
            {
                var parts = new List<string>();
                for (int i = 0; i < _cmdCalls.Length; i++)
                {
                    if (_cmdCalls[i] == 0) continue;
                    parts.Add($"{(PricingCommand)i}:n={_cmdCalls[i]},tot={_cmdTotalMs[i]:0.0}ms,max={_cmdMaxMs[i]:0.0}ms");
                }
                return $"[RustPricing] calls={_calls} total={_totalMs / 1000d:0.00}s max={_maxMs:0.0}ms " +
                       (parts.Count > 0 ? string.Join("; ", parts) : "no calls");
            }
        }

        public static string StatsSinceLast()
        {
            var now = Stopwatch.GetTimestamp();
            lock (_statsLock)
            {
                double since = (now - _lastSnapshotTicks) / (double)Stopwatch.Frequency;
                long calls = _calls - _lastCalls;
                double total = _totalMs - _lastTotalMs;
                _lastSnapshotTicks = now;
                _lastCalls = _calls;
                _lastTotalMs = _totalMs;
                return $"[RustPricing {since:0.0}s since last] calls={calls} total={total / 1000d:0.00}s " +
                       $"avg={(calls > 0 ? total / calls : 0):0.00}ms";
            }
        }

        public void Dispose()
        {
            if (_ownsBudget) Budget.Dispose();
        }
    }
}
