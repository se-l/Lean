using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    /// <summary>
    /// Writes the canonical observation spine (`obs.*`) for a Lean backtest.
    ///
    /// This is the Lean counterpart of `Fino.Observation.write_theta_series`. It deliberately
    /// writes beside <see cref="SnapWriter"/>, not through it: the legacy `research.backtest_snaps`
    /// and `research.pnl_attribution` tables remain the dashboard's fallback until the observation
    /// read path is switched over.
    ///
    /// One call = one observation. `ordinal` is dense per `(run, underlying)` and is the navigation
    /// key. `obs.attribution` is **interval** attribution: the difference between the cumulative
    /// <see cref="PnLExplain"/> state at this observation and the previous one for that position.
    /// </summary>
    public sealed class ObservationWriter : IDisposable
    {
        private const string SeriesTable = "obs.series";
        private const string ObservationTable = "obs.observation";
        private const string RiskTable = "obs.risk_observation";
        private const string AttributionTable = "obs.attribution";

        // Keep in sync with Fino.Observation.CAP_*.
        private const uint CapPositions = 1;
        private const uint CapStress = 2;
        private const uint CapVegaProfile = 4;
        private const uint CapConfig = 8;
        private const uint CapAttribution = 32;
        // v2 attribution schema: pnl_vanna is the TAYLOR greek vanna, pnl_cross is the repriced
        // factor cross; pnl_var/pnl_var2 are implied-variance Taylor terms; pnl_trade is a
        // diagnostic (dq*(mid-fill)) and never additive.
        private const uint CapAttrV2 = 128;

        private static readonly double[] Shocks =
            Enumerable.Range(-20, 41).Select(i => i / 100.0).ToArray();

        private readonly Foundations _algo;
        private readonly Dictionary<Symbol, RiskProfile> _profiles = new();
        private readonly Dictionary<string, uint> _ordinals = new();
        private readonly Dictionary<string, decimal> _lastPnl = new();
        // Previous observation's book per series, keyed by Symbol.Value. Attribution is computed
        // from the book held INTO the interval (Fino's previous-step convention), plus the trades
        // that changed it, so closed/replaced legs and trade P&L are included instead of dropped.
        private readonly Dictionary<string, Dictionary<string, LegSnapshot>> _prevLegs = new();
        private readonly Dictionary<string, DateTime> _prevTs = new();

        /// <summary>One leg as observed at an instant — the state a Taylor expansion starts from.</summary>
        private sealed class LegSnapshot
        {
            public Symbol Symbol;
            public bool IsOption;
            public decimal Quantity;
            public double Multiplier;
            public double Spot;       // underlying mid
            public double Mid;        // option/equity mid
            public double Iv;         // decimal implied volatility (0 when absent/equity)
            public DateTime Ts;
            public DateTime Expiry;
            public double Strike;
            public bool IsCall;
            public bool HasGreeks;
            public double Delta, Gamma, Theta, ThetaDecay, Vega, Volga, Vanna, VegaDecay, Charm,
                Speed, Color, Zomma, Rho, DeltaIvds;
        }

        /// <summary>Running sums for one symbol row of one interval.</summary>
        private sealed class AttrAccum
        {
            public double Delta, Gamma, Theta, ThetaDecay, Var, Var2, Vanna, VegaDecay, Charm,
                Speed, Color, Zomma, Rho, DeltaIvds;
            public double Time, Clock, SpotF, VolF, CrossF, Basis, FactorExplain;
            public double ActualMid, TradeDiag, Spread, Fee;
        }

        private static double NormCdf(double x)
        {
            // Abramowitz & Stegun 7.1.26 (|err| < 7.5e-8).
            double t = 1.0 / (1.0 + 0.2316419 * Math.Abs(x));
            double d = 0.3989422804014327 * Math.Exp(-0.5 * x * x);
            double p = d * t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
            return x >= 0 ? 1.0 - p : p;
        }

        /// <summary>Black-Scholes price in TOTAL implied variance w = sigma^2 * T (per share).</summary>
        private static double BsTotalVariancePrice(double S, double K, double T, double variance, bool call)
        {
            if (!(S > 0) || !(K > 0)) return 0.0;
            double w = variance * T;
            if (!(w > 1e-14)) return Math.Max(call ? S - K : K - S, 0.0);
            double sqrtW = Math.Sqrt(w);
            double d1 = (Math.Log(S / K) + 0.5 * w) / sqrtW;
            double d2 = d1 - sqrtW;
            return call ? S * NormCdf(d1) - K * NormCdf(d2) : K * NormCdf(-d2) - S * NormCdf(-d1);
        }

        private static double Finite(double x) => double.IsFinite(x) ? x : 0.0;

        private static double PositiveOr(double x, double fallback) =>
            double.IsFinite(x) && x > 1e-9 ? x : fallback;
        private readonly HashSet<string> _seriesWritten = new();
        private readonly HttpClient _http;
        private readonly string _url;
        private readonly string _user;
        private readonly string _password;
        private readonly string _database;
        private readonly string _runId;
        private readonly string _engineVersion;
        private bool _disabled;
        private long _written;
        private long _failed;

        private static string Setting(string key, string envKey, string fallback)
        {
            string value = Config.Get(key, string.Empty);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            value = Environment.GetEnvironmentVariable(envKey);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Setting("clickhouse-url", "CLICKHOUSE_URL", string.Empty));

        public ObservationWriter(Foundations algo)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
            _url = Setting("clickhouse-url", "CLICKHOUSE_URL", string.Empty).TrimEnd('/');
            _user = Setting("clickhouse-user", "CLICKHOUSE_USER", "user");
            _password = Setting("clickhouse-password", "CLICKHOUSE_PASSWORD", string.Empty);
            _database = Setting("clickhouse-database", "CLICKHOUSE_DATABASE", "research");
            _runId = ResolveRunId();
            _engineVersion = typeof(Foundations).Assembly.GetName().Version?.ToString() ?? "lean";
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        }

        private static string ResolveRunId()
        {
            string id = OpenTelemetryLogHandler.RunId;
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            id = Environment.GetEnvironmentVariable("LEAN_RUN_ID");
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            id = Environment.GetEnvironmentVariable("CONTAINER_NAME");
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            return $"{Environment.MachineName}:{Environment.ProcessId}";
        }

        /// <summary>Write one observation for <paramref name="underlying"/>. Never throws.</summary>
        public void Write(Symbol underlying)
        {
            if (_disabled || !IsConfigured) return;
            try
            {
                WriteCore(underlying);
            }
            catch (Exception error)
            {
                if (++_failed % 20 == 1)
                {
                    _algo.Error($"{_algo.Time} ObservationWriter: {error.Message}");
                }
            }
        }

        private void WriteCore(Symbol underlying)
        {
            DateTime ts = _algo.Time;
            DateTime tsUtc = ts.ConvertToUtc(_algo.TimeZone);
            string seriesId = $"bt:{_runId}:{underlying.Value}";
            uint ordinal = _ordinals.TryGetValue(seriesId, out uint next) ? next : 0;
            _ordinals[seriesId] = ordinal + 1;

            List<Position> positions;
            lock (_algo.Positions)
            {
                positions = _algo.Positions.Values
                    .Where(p => p.UnderlyingSymbol == underlying && p.Quantity != 0)
                    .ToList();
            }
            List<Position> options = positions.Where(p => p.SecurityType == SecurityType.Option).ToList();

            decimal spot = _algo.MidPrice(underlying);
            decimal cash = _algo.Portfolio.Cash;
            decimal nlv = _algo.Portfolio.TotalPortfolioValue;
            decimal optionsValue = options.Sum(p => p.ValueMid);
            decimal equityQty = _algo.Portfolio[underlying].Quantity;
            decimal margin = _algo.Portfolio.TotalMarginUsed;
            decimal startValue = _algo.TotalPortfolioValueSinceStart;
            decimal recomputedNlv = cash + optionsValue + equityQty * spot;
            decimal recomputedPnl = recomputedNlv - startValue;
            // `Portfolio.TotalPortfolioValue` at a fill-triggered observation can still be marked
            // from the fill/last-trade price (before the next quote updates Security.Price): the
            // reported NLV then misses the full bid/ask cost for one snapshot and catches it back
            // at the next one. Attribution is built from MID marks (`ValueMid`, `MidPrice`), so the
            // step baseline must be the same mid-marked value or the mismatch lands in the plug.
            decimal pnl = recomputedPnl;
            decimal pnlStep = _lastPnl.TryGetValue(seriesId, out decimal previousPnl) ? pnl - previousPnl : pnl;
            _lastPnl[seriesId] = pnl;

            // Interval attribution from the book held into this interval plus the trades that
            // changed it. Costs are part of the rows' actual P&L, so observation costs are read
            // back from the same rows (single source of truth).
            Dictionary<string, LegSnapshot> currentBook = CaptureBook(positions, (double)spot, ts);
            List<AttributionRow> attribution = BuildAttribution(seriesId, ordinal, underlying, currentBook, ts, pnlStep);
            decimal costSpread = SafeDecimal(-attribution.Sum(a => a.PnLSpread));
            // Cost split: option commissions/fees vs the equity HEDGE's own fees (its spread cost is
            // zero — the equity tape has no mid to measure against). The hedge row is the row named
            // for the underlying; every option row is an OCC symbol.
            decimal costFee = SafeDecimal(-attribution
                .Where(a => a.Symbol != underlying.Value && !a.Symbol.StartsWith("__", StringComparison.Ordinal))
                .Sum(a => a.PnLFee));
            decimal costHedge = SafeDecimal(-attribution
                .Where(a => a.Symbol == underlying.Value)
                .Sum(a => a.PnLFee));

            var vegaProfile = options
                .Where(p => p.Expiry.HasValue)
                .GroupBy(p => p.Expiry.Value.Date)
                .OrderBy(g => g.Key)
                .Select(g => (Date: g.Key, Vega: g.Sum(p => p.VegaTotal())))
                .ToList();

            string riskId = $"{seriesId}:r:{ordinal:D6}";
            string timestamp = tsUtc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
            string session = ts.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string surfaceTimestamp = "1970-01-01 00:00:00.000";
            uint caps = CapPositions | CapStress | CapVegaProfile | CapConfig | CapAttribution | CapAttrV2;
            long version = ToUnixMs(DateTime.UtcNow);

            if (_seriesWritten.Add(seriesId))
            {
                Post(SeriesTable, BuildSeries(seriesId, underlying, version, caps));
            }

            Post(RiskTable, BuildRisk(seriesId, riskId, timestamp, session, underlying, positions, vegaProfile, margin, version));
            if (attribution.Count > 0)
            {
                Post(AttributionTable, BuildAttributionBody(seriesId, ordinal, attribution, version));
            }
            Post(ObservationTable, BuildObservation(
                seriesId, ordinal, timestamp, session, underlying, spot, cash, nlv, optionsValue,
                pnl, pnlStep, margin, options, equityQty, costSpread, costFee, costHedge,
                vegaProfile, riskId, surfaceTimestamp, caps, recomputedNlv, recomputedPnl, version));
        }

        private string BuildSeries(string seriesId, Symbol underlying, long version, uint caps)
        {
            string config;
            try
            {
                config = JsonConvert.SerializeObject(_algo.Cfg, Formatting.None);
            }
            catch
            {
                config = string.Empty;
            }

            var sb = new StringBuilder(4096);
            sb.Append('{');
            AppendString(sb, "series_id", seriesId); sb.Append(',');
            AppendString(sb, "mode", "backtest"); sb.Append(',');
            AppendString(sb, "underlying", underlying.Value); sb.Append(',');
            AppendString(sb, "run_id", _runId); sb.Append(',');
            AppendString(sb, "ts_created", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)); sb.Append(',');
            AppendString(sb, "date_from", _algo.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); sb.Append(',');
            AppendString(sb, "date_to", _algo.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)); sb.Append(',');
            AppendString(sb, "config_json", config); sb.Append(',');
            AppendString(sb, "engine_version", _engineVersion); sb.Append(',');
            AppendString(sb, "surface_id", string.Empty); sb.Append(',');
            AppendNumber(sb, "caps", caps); sb.Append(',');
            AppendNumber(sb, "version", version);
            sb.Append('}');
            return sb.ToString();
        }

        private string BuildRisk(
            string seriesId, string riskId, string timestamp, string session, Symbol underlying,
            List<Position> positions, List<(DateTime Date, decimal Vega)> vegaProfile,
            decimal margin, long version)
        {
            var sb = new StringBuilder(4096);
            sb.Append('{');
            AppendString(sb, "series_id", seriesId); sb.Append(',');
            AppendString(sb, "risk_id", riskId); sb.Append(',');
            AppendString(sb, "mode", "backtest"); sb.Append(',');
            AppendString(sb, "risk_ts", timestamp); sb.Append(',');
            AppendString(sb, "session", session); sb.Append(',');
            AppendNumber(sb, "margin", margin); sb.Append(',');
            AppendNumber(sb, "delta_opt", Risk(underlying, Metric.DeltaTotal, optionsOnly: true)); sb.Append(',');
            AppendNumber(sb, "delta_total", Risk(underlying, Metric.DeltaTotal)); sb.Append(',');
            AppendNumber(sb, "gamma", Risk(underlying, Metric.GammaTotal)); sb.Append(',');
            AppendNumber(sb, "vega", Risk(underlying, Metric.VegaTotal)); sb.Append(',');
            AppendNumber(sb, "theta", Risk(underlying, Metric.ThetaTotal)); sb.Append(',');
            AppendString(sb, "config_json", string.Empty); sb.Append(',');
            AppendString(sb, "engine_version", _engineVersion); sb.Append(',');

            sb.Append("\"stress\":[");
            for (int i = 0; i < Shocks.Length; i++)
            {
                if (i > 0) sb.Append(',');
                decimal dpnl;
                try
                {
                    dpnl = Profile(underlying).StressedPnlPositions(positions, Shocks[i] * 100.0);
                }
                catch
                {
                    dpnl = 0m;
                }
                sb.Append('[').Append(Shocks[i].ToString("0.####", CultureInfo.InvariantCulture))
                  .Append(',').Append(dpnl.ToString("0.####", CultureInfo.InvariantCulture))
                  .Append(",0]");
            }
            sb.Append("],");

            AppendVegaProfile(sb, vegaProfile); sb.Append(',');
            AppendNumber(sb, "version", version);
            sb.Append('}');
            return sb.ToString();
        }

        private string BuildObservation(
            string seriesId, uint ordinal, string timestamp, string session, Symbol underlying,
            decimal spot, decimal cash, decimal nlv, decimal optionsValue, decimal pnl, decimal pnlStep,
            decimal margin, List<Position> options, decimal equityQty, decimal costSpread, decimal costFee,
            decimal costHedge,
            List<(DateTime Date, decimal Vega)> vegaProfile, string riskId, string surfaceTimestamp,
            uint caps, decimal recomputedNlv, decimal recomputedPnl, long version)
        {
            var sb = new StringBuilder(8192);
            sb.Append('{');
            AppendString(sb, "series_id", seriesId); sb.Append(',');
            AppendNumber(sb, "ordinal", ordinal); sb.Append(',');
            AppendString(sb, "mode", "backtest"); sb.Append(',');
            AppendString(sb, "ts", timestamp); sb.Append(',');
            AppendString(sb, "session", session); sb.Append(',');
            AppendString(sb, "event", "SNAP"); sb.Append(',');
            AppendString(sb, "phase", string.Empty); sb.Append(',');
            AppendString(sb, "underlying", underlying.Value); sb.Append(',');
            AppendNumber(sb, "spot", spot); sb.Append(',');
            AppendNumber(sb, "cash", cash); sb.Append(',');
            AppendNumber(sb, "nlv", nlv); sb.Append(',');
            AppendNumber(sb, "options_value", optionsValue); sb.Append(',');
            AppendNumber(sb, "pnl", pnl); sb.Append(',');
            AppendNumber(sb, "pnl_step", pnlStep); sb.Append(',');
            AppendNumber(sb, "margin", margin); sb.Append(',');
            AppendNumber(sb, "delta_opt", Risk(underlying, Metric.DeltaTotal, optionsOnly: true)); sb.Append(',');
            AppendNumber(sb, "delta_total", Risk(underlying, Metric.DeltaTotal)); sb.Append(',');
            AppendNumber(sb, "gamma", Risk(underlying, Metric.GammaTotal)); sb.Append(',');
            AppendNumber(sb, "vega", Risk(underlying, Metric.VegaTotal)); sb.Append(',');
            AppendNumber(sb, "theta", Risk(underlying, Metric.ThetaTotal)); sb.Append(',');
            AppendNumber(sb, "equity_qty", equityQty); sb.Append(',');
            AppendNumber(sb, "cost_spread", costSpread); sb.Append(',');
            AppendNumber(sb, "cost_fee", costFee); sb.Append(',');
            AppendNumber(sb, "cost_hedge", costHedge); sb.Append(',');
            // The solver's utility decomposition of the current target book (vrp / turn / stick /
            // margin / gamma / vega / churn) — the Lean counterpart of `fino.theta_step.util*`.
            double utility = 0.0;
            string utilityJson = string.Empty;
            if (_algo.PortfolioTotalUtility.TryGetValue(underlying, out double u0)) utility = u0;
            if (_algo.PortfolioUtilityTerms.TryGetValue(underlying, out var terms) && terms != null && terms.Count > 0)
            {
                utilityJson = JsonConvert.SerializeObject(terms);
            }
            AppendNumber(sb, "utility", utility); sb.Append(',');
            AppendString(sb, "utility_json", utilityJson); sb.Append(',');
            // Fill-latency analytics: option-fill → hedge-fill lag (mean ms), the spot P&L of that
            // lag (qty × Δspot), and the adverse markout on option fills since the last observation.
            var lat = _algo.Latency.Snapshot(s =>
            {
                var sec = _algo.Securities[s];
                decimal m = (sec.BidPrice + sec.AskPrice) / 2m;
                return m > 0 ? (double)m : (double)sec.Price;
            });
            AppendNumber(sb, "latency_hedge_ms", lat.HedgeMs); sb.Append(',');
            AppendNumber(sb, "latency_hedge_usd", lat.HedgeUsd); sb.Append(',');
            AppendNumber(sb, "latency_snipe_usd", lat.SnipeUsd); sb.Append(',');
            AppendString(sb, "config_json", string.Empty); sb.Append(',');
            AppendString(sb, "risk_id", riskId); sb.Append(',');
            AppendString(sb, "risk_ts", timestamp); sb.Append(',');
            AppendString(sb, "surface_id", string.Empty); sb.Append(',');
            AppendString(sb, "surface_ts", surfaceTimestamp); sb.Append(',');
            AppendNumber(sb, "caps", caps); sb.Append(',');
            AppendNumber(sb, "reported_nlv", nlv); sb.Append(',');
            AppendNumber(sb, "reported_pnl", pnl); sb.Append(',');
            AppendNumber(sb, "recomputed_nlv", recomputedNlv); sb.Append(',');
            AppendNumber(sb, "recomputed_pnl", recomputedPnl); sb.Append(',');

            sb.Append("\"positions\":[");
            for (int i = 0; i < options.Count; i++)
            {
                Position p = options[i];
                if (i > 0) sb.Append(',');
                sb.Append('[');
                AppendRawString(sb, p.Symbol.Value); sb.Append(',');
                AppendRawString(sb, p.Expiry?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "1970-01-01"); sb.Append(',');
                sb.Append((p.StrikePrice ?? 0m).ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.Right == OptionRight.Call ? "true" : "false").Append(',');
                sb.Append(((int)p.Quantity).ToString(CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.Trade0.P0.ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.DeltaTotal().ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.GammaTotal().ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.ThetaTotal().ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append(p.VegaTotal().ToString("0.####", CultureInfo.InvariantCulture)).Append(',');
                sb.Append("0]");
            }
            sb.Append("],");

            AppendVegaProfile(sb, vegaProfile); sb.Append(',');
            AppendNumber(sb, "version", version);
            sb.Append('}');
            return sb.ToString();
        }

        private string BuildAttributionBody(string seriesId, uint ordinal, List<AttributionRow> rows, long version)
        {
            var sb = new StringBuilder(rows.Count * 640);
            for (int i = 0; i < rows.Count; i++)
            {
                AttributionRow r = rows[i];
                if (i > 0) sb.Append('\n');
                sb.Append('{');
                AppendString(sb, "series_id", seriesId); sb.Append(',');
                AppendNumber(sb, "ordinal", ordinal); sb.Append(',');
                AppendString(sb, "symbol", r.Symbol); sb.Append(',');
                // Synthetic/equity rows have no expiry; ClickHouse Date rejects "" (the JSONEachRow
                // parse aborts the whole attribution batch), so use the schema's epoch sentinel.
                AppendString(sb, "expiry", string.IsNullOrEmpty(r.Expiry) ? "1970-01-01" : r.Expiry); sb.Append(',');
                AppendNumber(sb, "tenor", r.Tenor); sb.Append(',');
                AppendString(sb, "contract", r.Contract); sb.Append(',');
                AppendString(sb, "iv_source", r.IvSource); sb.Append(',');
                AppendNumber(sb, "quantity", r.Quantity); sb.Append(',');
                AppendNumber(sb, "pnl_delta", r.PnLDelta); sb.Append(',');
                AppendNumber(sb, "pnl_theta", r.PnLTheta); sb.Append(',');
                AppendNumber(sb, "pnl_vega", r.PnLVega); sb.Append(',');
                AppendNumber(sb, "pnl_gamma", r.PnLGamma); sb.Append(',');
                AppendNumber(sb, "pnl_vanna", r.PnLVanna); sb.Append(',');
                AppendNumber(sb, "pnl_cross", r.PnLCross); sb.Append(',');
                AppendNumber(sb, "pnl_volga", r.PnLVolga); sb.Append(',');
                AppendNumber(sb, "pnl_var", r.PnLVar); sb.Append(',');
                AppendNumber(sb, "pnl_var2", r.PnLVar2); sb.Append(',');
                AppendNumber(sb, "pnl_vega_decay", r.PnLVegaDecay); sb.Append(',');
                AppendNumber(sb, "pnl_charm", r.PnLCharm); sb.Append(',');
                AppendNumber(sb, "pnl_theta_decay", r.PnLThetaDecay); sb.Append(',');
                AppendNumber(sb, "pnl_speed", r.PnLSpeed); sb.Append(',');
                AppendNumber(sb, "pnl_color", r.PnLColor); sb.Append(',');
                AppendNumber(sb, "pnl_zomma", r.PnLZomma); sb.Append(',');
                AppendNumber(sb, "pnl_delta_ivds", r.PnLDeltaIvds); sb.Append(',');
                AppendNumber(sb, "pnl_rho", r.PnLRho); sb.Append(',');
                AppendNumber(sb, "pnl_spread", r.PnLSpread); sb.Append(',');
                AppendNumber(sb, "pnl_fee", r.PnLFee); sb.Append(',');
                AppendNumber(sb, "pnl_model", r.PnLModel); sb.Append(',');
                AppendNumber(sb, "pnl_actual", r.PnLActual); sb.Append(',');
                AppendNumber(sb, "pnl_residual", r.PnLResidual); sb.Append(',');
                AppendNumber(sb, "pnl_time", r.PnLTime); sb.Append(',');
                AppendNumber(sb, "pnl_clock", r.PnLClock); sb.Append(',');
                AppendNumber(sb, "pnl_spot", r.PnLSpot); sb.Append(',');
                AppendNumber(sb, "pnl_vol", r.PnLVol); sb.Append(',');
                AppendNumber(sb, "pnl_basis", r.PnLBasis); sb.Append(',');
                AppendNumber(sb, "pnl_explain", r.PnLExplain); sb.Append(',');
                AppendNumber(sb, "pnl_trade", r.PnLTrade); sb.Append(',');
                AppendNumber(sb, "version", version);
                sb.Append('}');
            }
            return sb.ToString();
        }

        /// <summary>Snapshot of the book held at one observation, keyed by Symbol.Value.</summary>
        private Dictionary<string, LegSnapshot> CaptureBook(List<Position> positions, double spot, DateTime ts)
        {
            var book = new Dictionary<string, LegSnapshot>();
            foreach (Position p in positions)
            {
                LegSnapshot s;
                try
                {
                    s = new LegSnapshot
                    {
                        Symbol = p.Symbol,
                        IsOption = p.SecurityType == SecurityType.Option,
                        Quantity = p.Quantity,
                        Multiplier = (double)p.Multiplier,
                        Ts = ts,
                        Spot = spot,
                        Mid = Finite((double)p.Mid1),
                        Expiry = p.Expiry ?? DateTime.MinValue,
                        Strike = p.StrikePrice.HasValue ? (double)p.StrikePrice.Value : 0.0,
                        IsCall = p.OptionRight == OptionRight.Call,
                    };
                    if (s.IsOption)
                    {
                        s.Iv = Finite((double)p.IVMid1);
                    }
                }
                catch
                {
                    // Unreadable mark: leave the leg out; the interval's residual plug exposes it.
                    continue;
                }
                if (s.IsOption && s.Iv > 1e-6)
                {
                    // A greek failure must not drop the leg's marks from attribution: keep the
                    // snapshot and let the Taylor residual show the missing expansion.
                    try
                    {
                        GreeksPlus g = p.GetGreeks1();
                        s.Delta = Finite(g.Delta);
                        s.Gamma = Finite(g.Gamma);
                        s.Theta = Finite(g.Theta);
                        s.ThetaDecay = Finite(g.ThetaDecay);
                        s.Vega = Finite(g.Vega);
                        s.Volga = Finite(g.DIV2);
                        s.Vanna = Finite(g.DDeltadIV);
                        s.VegaDecay = Finite(g.VegaDecay);
                        s.Charm = Finite(g.DeltaDecay);
                        s.Speed = Finite(g.DS3);
                        s.Color = Finite(g.GammaDecay);
                        s.Zomma = Finite(g.DS2dIV);
                        s.Rho = Finite(g.Rho);
                        s.HasGreeks = true;
                    }
                    catch
                    {
                        s.HasGreeks = false;
                    }
                }
                book[p.Symbol.Value] = s;
            }
            return book;
        }

        /// <summary>Snapshot of a fill as the start state of a trade segment.</summary>
        private static LegSnapshot SnapshotFromTrade(Trade t, double fallbackSpot, LegSnapshot fallback)
        {
            var s = new LegSnapshot
            {
                Symbol = t.Symbol,
                IsOption = t.SecurityType == SecurityType.Option,
                Quantity = t.Quantity,
                Multiplier = (double)t.Multiplier,
                Ts = t.Ts0,
                Expiry = t.Expiry ?? (fallback?.Expiry ?? DateTime.MinValue),
                Strike = t.StrikePrice.HasValue ? (double)t.StrikePrice.Value : (fallback?.Strike ?? 0.0),
                IsCall = t.OptionRight == OptionRight.Call,
            };
            double mid = Finite((double)t.Mid0);
            if (!(mid > 0)) mid = Finite((double)t.P0);
            if (!(mid > 0)) mid = fallback?.Mid ?? 0.0;
            double spot = Finite((double)t.Mid0Underlying);
            if (!(spot > 0)) spot = fallbackSpot > 0 ? fallbackSpot : (fallback?.Spot ?? 0.0);
            double iv = Finite(t.IVMid0);
            if (!(iv > 0)) iv = fallback?.Iv ?? 0.0;
            s.Mid = mid;
            s.Spot = spot;
            s.Iv = iv;
            if (s.IsOption && iv > 1e-6)
            {
                try
                {
                    GreeksPlus g = t.Greeks;
                    s.Delta = Finite(g.Delta);
                    s.Gamma = Finite(g.Gamma);
                    s.Theta = Finite(g.Theta);
                    s.ThetaDecay = Finite(g.ThetaDecay);
                    s.Vega = Finite(g.Vega);
                    s.Volga = Finite(g.DIV2);
                    s.Vanna = Finite(g.DDeltadIV);
                    s.VegaDecay = Finite(g.VegaDecay);
                    s.Charm = Finite(g.DeltaDecay);
                    s.Speed = Finite(g.DS3);
                    s.Color = Finite(g.GammaDecay);
                    s.Zomma = Finite(g.DS2dIV);
                    s.Rho = Finite(g.Rho);
                    s.HasGreeks = true;
                }
                catch
                {
                    s.HasGreeks = false;
                }
            }
            return s;
        }

        /// <summary>
        /// Reprice one contract from a start state to an end state in TOTAL IMPLIED VARIANCE
        /// w = sigma^2 * T (the same parameterisation as the variance-time surface). Returns
        /// per-share price differences; the caller multiplies by qty * multiplier.
        /// </summary>
        private static bool TryFactor(
            LegSnapshot a, double S1, double M1, double iv1, DateTime ts1,
            out double time, out double clock, out double spot, out double vol, out double cross, out double basis)
        {
            time = clock = spot = vol = cross = basis = 0.0;
            if (a == null || !a.IsOption) return false;
            if (!(a.Spot > 0) || !(a.Strike > 0) || !(a.Iv > 1e-6)) return false;
            double iv0 = a.Iv;
            double ivEnd = PositiveOr(iv1, iv0);
            double S0 = a.Spot, M0 = a.Mid;
            double days0 = (a.Expiry - a.Ts).TotalDays;
            double days1 = (a.Expiry - ts1).TotalDays;
            double T0 = Math.Max(days0, 0.5) / 365.0;
            double T1 = Math.Max(days1, 0.5) / 365.0;
            double v0 = iv0 * iv0;
            double v1 = ivEnd * ivEnd;
            double P0 = BsTotalVariancePrice(S0, a.Strike, T0, v0, a.IsCall);
            double PA0 = BsTotalVariancePrice(S0, a.Strike, T1, v0, a.IsCall);
            double PA1 = BsTotalVariancePrice(S1, a.Strike, T1, v0, a.IsCall);
            double PB0 = BsTotalVariancePrice(S0, a.Strike, T1, v1, a.IsCall);
            double PB1 = BsTotalVariancePrice(S1, a.Strike, T1, v1, a.IsCall);
            double tauD = VarianceClock.TauBetweenOrNaN(a.Symbol.ID.Symbol, a.Ts, ts1);
            if (double.IsNaN(tauD))
            {
                time = PA0 - P0;
                clock = 0.0;
            }
            else
            {
                double Ttau = Math.Max(days0 - tauD, 0.5) / 365.0;
                double Ptau = BsTotalVariancePrice(S0, a.Strike, Ttau, v0, a.IsCall);
                time = Ptau - P0;
                clock = PA0 - Ptau;
            }
            spot = 0.5 * ((PA1 - PA0) + (PB1 - PB0));
            vol = 0.5 * ((PB0 - PA0) + (PB1 - PA1));
            cross = (PA1 - PA0) - (PB1 - PB0);
            basis = (M1 - M0) - (PB1 - P0);
            return true;
        }

        private static void AddOptionSegment(
            AttrAccum acc, LegSnapshot start, double endSpot, double endMid, double endIv, DateTime endTs, double weight)
        {
            if (start == null || weight == 0.0) return;
            double S0 = Finite(start.Spot), M0 = Finite(start.Mid);
            double S1 = Finite(endSpot), M1 = Finite(endMid);
            double dS = S1 - S0;
            double dT = (endTs - start.Ts).TotalDays;
            double iv0 = PositiveOr(start.Iv, 0.0);
            double iv1 = PositiveOr(endIv, iv0);

            acc.ActualMid += weight * (M1 - M0);
            if (!start.HasGreeks) return;

            // Spot/time Taylor terms (calendar days, as GreeksPlus quotes theta per day).
            acc.Delta += weight * start.Delta * dS;
            acc.Gamma += weight * 0.5 * start.Gamma * dS * dS;
            acc.Theta += weight * start.Theta * dT;
            acc.ThetaDecay += weight * 0.5 * start.ThetaDecay * dT * dT;
            acc.Charm += weight * start.Charm * dS * dT;
            acc.Speed += weight * (1.0 / 6.0) * start.Speed * dS * dS * dS;
            acc.Color += weight * 0.5 * start.Color * dT * dS * dS;

            // Vol dimension in IMPLIED VARIANCE v = sigma^2 (not vol points):
            //   P_v      = P_sigma / (2 sigma)
            //   P_vv     = P_ss/(4v) - P_s/(4 v^(3/2))
            // and equivalently for the mixed terms. This is the clean state variable the surface
            // is calibrated in (total variance), and it removes the 1/sigma blow-up at low vol.
            if (iv0 > 1e-6 && iv0 <= 5.0)
            {
                double v0 = iv0 * iv0;
                double v1 = iv1 * iv1;
                double dv = v1 - v0;
                double vegaV = start.Vega / (2.0 * iv0);
                double volgaV = start.Volga / (4.0 * v0) - start.Vega / (4.0 * v0 * iv0);
                double vannaV = start.Vanna / (2.0 * iv0);
                double vegaDecayV = start.VegaDecay / (2.0 * iv0);
                double zommaV = start.Zomma / (2.0 * iv0);
                acc.Var += weight * vegaV * dv;
                acc.Var2 += weight * 0.5 * volgaV * dv * dv;
                acc.Vanna += weight * vannaV * dS * dv;
                acc.VegaDecay += weight * vegaDecayV * dv * dT;
                acc.Zomma += weight * 0.5 * zommaV * dv * dS * dS;
            }
            acc.Rho += 0.0; // no rate input on this path

            if (TryFactor(start, S1, M1, iv1, endTs, out double tm, out double ck, out double sp, out double vo,
                    out double cr, out double bs))
            {
                acc.Time += weight * tm;
                acc.Clock += weight * ck;
                acc.SpotF += weight * sp;
                acc.VolF += weight * vo;
                acc.CrossF += weight * cr;
                acc.Basis += weight * bs;
                acc.FactorExplain += weight * ((M1 - M0) - (tm + ck + sp + vo + bs));
            }
        }

        private List<AttributionRow> BuildAttribution(
            string seriesId, uint ordinal, Symbol underlying,
            Dictionary<string, LegSnapshot> currentBook, DateTime ts, decimal pnlStep)
        {
            var rows = new List<AttributionRow>();
            Dictionary<string, LegSnapshot> prevBook =
                _prevLegs.TryGetValue(seriesId, out var pb) ? pb : new Dictionary<string, LegSnapshot>();
            DateTime? prevTs = _prevTs.TryGetValue(seriesId, out var pt) ? pt : (DateTime?)null;
            double spotNow = Finite((double)_algo.MidPrice(underlying));

            // Trades executed in (prevTs, ts] for this underlying. Trade.Ts0 is local algo time.
            var tradesBySymbol = new Dictionary<string, List<Trade>>();
            if (prevTs.HasValue && _algo.Trades != null)
            {
                foreach (var kv in _algo.Trades.ToArray())
                {
                    if (!string.Equals(kv.Key.ID.Symbol, underlying.Value, StringComparison.Ordinal)) continue;
                    List<Trade> list = kv.Value;
                    if (list == null) continue;
                    foreach (Trade t in list)
                    {
                        if (t.Ts0 > prevTs.Value && t.Ts0 <= ts)
                        {
                            if (!tradesBySymbol.TryGetValue(kv.Key.Value, out var tl))
                            {
                                tl = new List<Trade>();
                                tradesBySymbol[kv.Key.Value] = tl;
                            }
                            tl.Add(t);
                        }
                    }
                }
                foreach (var tl in tradesBySymbol.Values) tl.Sort((x, y) => x.Ts0.CompareTo(y.Ts0));
            }

            var keys = new HashSet<string>();
            foreach (var k in prevBook.Keys) keys.Add(k);
            foreach (var k in currentBook.Keys) keys.Add(k);
            foreach (var k in tradesBySymbol.Keys) keys.Add(k);

            double sumActual = 0.0;
            foreach (string key in keys)
            {
                prevBook.TryGetValue(key, out LegSnapshot prev);
                currentBook.TryGetValue(key, out LegSnapshot curr);
                tradesBySymbol.TryGetValue(key, out List<Trade> trades);
                trades ??= new List<Trade>();
                if (prev == null && curr == null && trades.Count == 0) continue;

                LegSnapshot lastTradeSnap = trades.Count > 0
                    ? SnapshotFromTrade(trades[trades.Count - 1], spotNow, curr ?? prev)
                    : null;
                LegSnapshot endLeg = curr ?? lastTradeSnap ?? prev;
                if (endLeg == null) continue;
                bool isOption = (prev?.IsOption ?? curr?.IsOption ?? trades[0].Symbol.SecurityType == SecurityType.Option);
                Symbol sym = prev?.Symbol ?? curr?.Symbol ?? trades[0].Symbol;
                var acc = new AttrAccum();

                if (isOption)
                {
                    if (prev != null && prev.Quantity != 0)
                    {
                        AddOptionSegment(acc, prev, endLeg.Spot, endLeg.Mid, endLeg.Iv, endLeg.Ts,
                            (double)prev.Quantity * prev.Multiplier);
                    }
                    foreach (Trade t in trades)
                    {
                        LegSnapshot tSnap = SnapshotFromTrade(t, spotNow, endLeg);
                        double w = (double)t.Quantity * t.Multiplier;
                        AddOptionSegment(acc, tSnap, endLeg.Spot, endLeg.Mid, endLeg.Iv, endLeg.Ts, w);

                        // Cost is booked on the fill itself: q*(mid - fill) is the P&L impact
                        // (negative when crossing the spread). A missing two-sided quote has no
                        // measurable mid, so no spread is invented for it.
                        double bid = Finite((double)t.Bid0);
                        double ask = Finite((double)t.Ask0);
                        double midAtFill = Finite((double)t.Mid0);
                        double fill = Finite((double)t.P0);
                        if (bid > 0 && ask > 0 && midAtFill > 0)
                        {
                            acc.Spread += w * (midAtFill - fill);
                        }
                        acc.Fee += Finite((double)t.Fee);
                        acc.TradeDiag += w * (endLeg.Mid - fill);
                    }
                }
                else
                {
                    // Equity hedge: delta 1; its P&L is the spot move on the previous shares plus
                    // the post-fill move on shares traded in the interval.
                    if (prev != null && prev.Quantity != 0)
                    {
                        double dS = endLeg.Spot - prev.Spot;
                        double w = (double)prev.Quantity * prev.Multiplier;
                        acc.ActualMid += w * dS;
                        acc.Delta += w * dS;
                    }
                    foreach (Trade t in trades)
                    {
                        LegSnapshot tSnap = SnapshotFromTrade(t, spotNow, endLeg);
                        double w = (double)t.Quantity * t.Multiplier;
                        double dS = endLeg.Spot - tSnap.Spot;
                        acc.ActualMid += w * dS;
                        acc.Delta += w * dS;
                        acc.Fee += Finite((double)t.Fee);
                        acc.TradeDiag += w * (endLeg.Spot - Finite((double)t.P0));
                    }
                }

                double spread = Finite(acc.Spread);
                double fee = Finite(acc.Fee);
                double pnlActual = Finite(acc.ActualMid + spread + fee);
                double model;
                if (isOption)
                {
                    model = Finite(acc.Delta + acc.Gamma + acc.Theta + acc.ThetaDecay + acc.Var + acc.Var2
                                   + acc.Vanna + acc.VegaDecay + acc.Charm + acc.Speed + acc.Color
                                   + acc.Zomma + acc.Rho + spread + fee);
                }
                else
                {
                    model = Finite(acc.Delta + spread + fee);
                }
                double residual = pnlActual - model;
                double explain = isOption
                    ? Finite(pnlActual - (acc.Time + acc.Clock + acc.SpotF + acc.VolF + acc.Basis + spread + fee))
                    : 0.0;

                double rowQty = prev != null
                    ? (double)prev.Quantity
                    : curr != null ? (double)curr.Quantity : trades.Sum(t => (double)t.Quantity);

                var row = new AttributionRow
                {
                    Symbol = isOption ? OccSymbol(sym) : underlying.Value,
                    Quantity = rowQty,
                    PnLDelta = Finite(acc.Delta),
                    PnLTheta = Finite(acc.Theta),
                    PnLVega = 0.0,   // legacy vol-space column: superseded by pnl_var/pnl_var2
                    PnLGamma = Finite(acc.Gamma),
                    PnLVanna = Finite(acc.Vanna),   // greek vanna in implied-variance space
                    PnLCross = Finite(acc.CrossF),  // factor (repriced) discrete cross
                    PnLVolga = 0.0,
                    PnLVar = Finite(acc.Var),
                    PnLVar2 = Finite(acc.Var2),
                    PnLVegaDecay = Finite(acc.VegaDecay),
                    PnLCharm = Finite(acc.Charm),
                    PnLThetaDecay = Finite(acc.ThetaDecay),
                    PnLSpeed = Finite(acc.Speed),
                    PnLColor = Finite(acc.Color),
                    PnLZomma = Finite(acc.Zomma),
                    PnLDeltaIvds = 0.0, // diagnostic only; never part of the greek model
                    PnLRho = Finite(acc.Rho),
                    PnLSpread = spread,
                    PnLFee = fee,
                    PnLModel = model,
                    PnLActual = pnlActual,
                    PnLResidual = residual,
                    PnLTime = Finite(acc.Time),
                    PnLClock = Finite(acc.Clock),
                    PnLSpot = Finite(acc.SpotF),
                    PnLVol = Finite(acc.VolF),
                    PnLBasis = Finite(acc.Basis),
                    PnLExplain = explain,
                    PnLTrade = Finite(acc.TradeDiag),
                };
                if (isOption)
                {
                    row.Contract = OccSymbol(sym);
                    row.Expiry = endLeg.Expiry == DateTime.MinValue ? "1970-01-01" : endLeg.Expiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                    row.Tenor = (int)Math.Round((endLeg.Expiry - ts).TotalDays);
                    row.IvSource = endLeg.Iv > 0 ? "mid_iv_to_variance" : string.Empty;
                }
                rows.Add(row);
                sumActual += pnlActual;
            }

            // The portfolio's own pnl_step is authoritative. Any part the book/trade walk did not
            // allocate (cash interest, settlement, a leg we could not price) is shown explicitly
            // on the same residual symbol Fino uses rather than silently disappearing.
            double plug = Finite((double)pnlStep - sumActual);
            rows.Add(new AttributionRow
            {
                Symbol = "__unexplained__",
                Quantity = 0.0,
                PnLActual = plug,
                PnLModel = 0.0,
                PnLResidual = plug,
                PnLExplain = plug,
            });

            _prevLegs[seriesId] = currentBook;
            _prevTs[seriesId] = ts;
            return rows;
        }

        private static decimal SafeDecimal(double x)
        {
            if (!double.IsFinite(x)) return 0m;
            if (x > (double)decimal.MaxValue) return decimal.MaxValue;
            if (x < (double)decimal.MinValue) return decimal.MinValue;
            return (decimal)x;
        }

        /// <summary>OCC contract key ("O:CRWD261218P00240000") — the Fino `contract_key` format.</summary>
        private static string OccSymbol(Symbol symbol)
        {
            if (symbol.SecurityType != SecurityType.Option) return symbol.Value;
            var id = symbol.ID;
            string right = id.OptionRight == OptionRight.Call ? "C" : "P";
            long strike = (long)Math.Round(id.StrikePrice * 1000m, MidpointRounding.AwayFromZero);
            return $"O:{id.Symbol}{id.Date:yyMMdd}{right}{strike:D8}";
        }

        private static void AppendVegaProfile(StringBuilder sb, List<(DateTime Date, decimal Vega)> profile)
        {
            sb.Append("\"vega_profile\":[");
            for (int i = 0; i < profile.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[');
                AppendRawString(sb, profile[i].Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                sb.Append(',').Append(profile[i].Vega.ToString("0.####", CultureInfo.InvariantCulture)).Append(']');
            }
            sb.Append(']');
        }

        private RiskProfile Profile(Symbol underlying)
        {
            if (!_profiles.TryGetValue(underlying, out RiskProfile profile))
            {
                profile = new RiskProfile(_algo, (Equity)_algo.Securities[underlying]);
                _profiles[underlying] = profile;
            }
            return profile;
        }

        private decimal Risk(Symbol underlying, Metric metric, bool optionsOnly = false)
        {
            try
            {
                return _algo.PfRisk.RiskByUnderlying(underlying, metric,
                    filter: optionsOnly
                        ? (Func<IEnumerable<Position>, IEnumerable<Position>>)(ps => ps.Where(p => p.SecurityType == SecurityType.Option))
                        : null);
            }
            catch
            {
                return 0m;
            }
        }

        private bool Post(string table, string body)
        {
            string url = $"{_url}/?database={Uri.EscapeDataString(_database)}" +
                         $"&user={Uri.EscapeDataString(_user)}" +
                         $"&password={Uri.EscapeDataString(_password)}" +
                         "&query=" + Uri.EscapeDataString($"INSERT INTO {table} FORMAT JSONEachRow");
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            HttpResponseMessage resp = _http.PostAsync(url, content).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode)
            {
                if (++_written % 50 == 1)
                {
                    _algo.Log($"{_algo.Time} ObservationWriter: {_written} row(s) written");
                }
                return true;
            }
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _disabled = true;
                _algo.Error($"{_algo.Time} ObservationWriter: disabled — ClickHouse rejected user '{_user}' on {_url}.");
                return false;
            }
            string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (++_failed % 20 == 1)
            {
                _algo.Error($"{_algo.Time} ObservationWriter: {table} HTTP {(int)resp.StatusCode} — {Trim(text)}");
            }
            return false;
        }

        private static string Trim(string text) =>
            string.IsNullOrEmpty(text) ? "" : (text.Length > 300 ? text.Substring(0, 300) : text);

        private static long ToUnixMs(DateTime value) =>
            (long)(value - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;

        private static void AppendString(StringBuilder sb, string key, string value)
        {
            sb.Append('"').Append(key).Append("\":");
            AppendRawString(sb, value);
        }

        private static void AppendRawString(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (char c in value ?? "")
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default: sb.Append(c); break;
                }
            }
            sb.Append('"');
        }

        private static void AppendNumber(StringBuilder sb, string key, decimal value) =>
            sb.Append('"').Append(key).Append("\":")
              .Append(value.ToString("0.####", CultureInfo.InvariantCulture));

        private static void AppendNumber(StringBuilder sb, string key, double value) =>
            sb.Append('"').Append(key).Append("\":")
              .Append(value.ToString("0.######", CultureInfo.InvariantCulture));

        private static void AppendNumber(StringBuilder sb, string key, long value) =>
            sb.Append('"').Append(key).Append("\":").Append(value.ToString(CultureInfo.InvariantCulture));

        private static void AppendNumber(StringBuilder sb, string key, uint value) =>
            sb.Append('"').Append(key).Append("\":").Append(value.ToString(CultureInfo.InvariantCulture));

        public void Dispose() => _http.Dispose();
    }

    /// <summary>One interval attribution row. All fields are interval P&L in USD.</summary>
    internal sealed class AttributionRow
    {
        public string Symbol = string.Empty;
        public string Expiry = string.Empty;
        public int Tenor;
        public string Contract = string.Empty;
        public string IvSource = string.Empty;
        public double Quantity;
        // Taylor / greek model (P&L contributions, additive in pnl_model).
        public double PnLDelta;
        public double PnLTheta;
        public double PnLVega;     // legacy vol-space vega (0 on v2 rows)
        public double PnLGamma;
        public double PnLVanna;    // GREEK vanna, implied-variance space
        public double PnLVolga;    // legacy vol-space volga (0 on v2 rows)
        public double PnLVar;      // first-order implied-variance term dP/dv * dv
        public double PnLVar2;     // second-order implied-variance term 0.5 d2P/dv2 * dv^2
        public double PnLVegaDecay;
        public double PnLCharm;
        public double PnLThetaDecay;
        public double PnLSpeed;
        public double PnLColor;
        public double PnLZomma;
        public double PnLDeltaIvds; // diagnostic skew term; NEVER part of pnl_model
        public double PnLRho;
        public double PnLSpread;
        public double PnLFee;
        public double PnLModel;
        public double PnLActual;
        public double PnLResidual;
        // Repriced factor decomposition (exact differences; not part of pnl_model).
        public double PnLTime;
        public double PnLClock;
        public double PnLSpot;     // 1/2-averaged spot response (contains half the cross)
        public double PnLVol;      // 1/2-averaged implied-variance response
        public double PnLCross;    // discrete cross = (spot at old vol) - (spot at new vol); diagnostic
        public double PnLBasis;    // market mid move - model reprice = mark vs model
        public double PnLExplain;  // factor residual: actual - (time+clock+spot+vol+basis+costs)
        public double PnLTrade;    // diagnostic dq*(mid-fill); NEVER additive (overlaps cost)
    }
}
