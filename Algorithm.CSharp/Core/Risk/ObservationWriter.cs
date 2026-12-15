using System;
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

        private static readonly double[] Shocks =
            Enumerable.Range(-20, 41).Select(i => i / 100.0).ToArray();

        private readonly Foundations _algo;
        private readonly Dictionary<Symbol, RiskProfile> _profiles = new();
        private readonly Dictionary<string, uint> _ordinals = new();
        private readonly Dictionary<string, decimal> _lastPnl = new();
        private readonly Dictionary<string, AttrState> _prevAttribution = new();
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

        private sealed class AttrState
        {
            public DateTime Life;
            public double[] Components;
            public double Total;
            public decimal Actual;
        }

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

            // Interval attribution first: its spread/fee components are the observation's costs.
            List<AttributionRow> attribution = BuildAttribution(seriesId, ordinal, positions);
            decimal costSpread = -attribution.Sum(a => a.PnLSpread);
            decimal costFee = -attribution.Sum(a => a.PnLFee);

            decimal spot = _algo.Securities[underlying].Price;
            decimal cash = _algo.Portfolio.Cash;
            decimal nlv = _algo.Portfolio.TotalPortfolioValue;
            decimal optionsValue = options.Sum(p => p.ValueMid);
            decimal equityQty = _algo.Portfolio[underlying].Quantity;
            decimal margin = _algo.Portfolio.TotalMarginUsed;
            decimal startValue = _algo.TotalPortfolioValueSinceStart;
            decimal pnl = nlv - startValue;
            decimal pnlStep = _lastPnl.TryGetValue(seriesId, out decimal previousPnl) ? pnl - previousPnl : pnl;
            _lastPnl[seriesId] = pnl;
            decimal recomputedNlv = cash + optionsValue + equityQty * spot;
            decimal recomputedPnl = recomputedNlv - startValue;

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
            uint caps = CapPositions | CapStress | CapVegaProfile | CapConfig | CapAttribution;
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
                pnl, pnlStep, margin, options, equityQty, costSpread, costFee,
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
            AppendNumber(sb, "cost_hedge", 0m); sb.Append(',');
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
            var sb = new StringBuilder(rows.Count * 512);
            for (int i = 0; i < rows.Count; i++)
            {
                AttributionRow r = rows[i];
                if (i > 0) sb.Append('\n');
                sb.Append('{');
                AppendString(sb, "series_id", seriesId); sb.Append(',');
                AppendNumber(sb, "ordinal", ordinal); sb.Append(',');
                AppendString(sb, "symbol", r.Symbol); sb.Append(',');
                AppendNumber(sb, "quantity", r.Quantity); sb.Append(',');
                AppendNumber(sb, "pnl_delta", r.PnLDelta); sb.Append(',');
                AppendNumber(sb, "pnl_theta", r.PnLTheta); sb.Append(',');
                AppendNumber(sb, "pnl_vega", r.PnLVega); sb.Append(',');
                AppendNumber(sb, "pnl_gamma", r.PnLGamma); sb.Append(',');
                AppendNumber(sb, "pnl_vanna", r.PnLVanna); sb.Append(',');
                AppendNumber(sb, "pnl_volga", r.PnLVolga); sb.Append(',');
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
                AppendNumber(sb, "version", version);
                sb.Append('}');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Interval attribution: cumulative <see cref="PnLExplain"/> at this observation minus the
        /// previous observation for the same position life. `Trade0.Ts0` is the life key; when a
        /// position is replaced by a trade the baseline resets and the new interval is the full
        /// current cumulative (which starts at the trade).
        /// </summary>
        private List<AttributionRow> BuildAttribution(string seriesId, uint ordinal, List<Position> positions)
        {
            var rows = new List<AttributionRow>(positions.Count);
            foreach (Position p in positions)
            {
                PnLExplain e;
                try
                {
                    e = p.PnLExplain;
                }
                catch
                {
                    continue;
                }

                double[] current =
                {
                    e.PnLDelta, e.PnLTheta, e.PnLVega, e.PnLGamma, e.PnLVanna, e.PnLVolga,
                    e.PnLDeltaDecay, e.PnLThetaDecay, e.PnLdS3, e.PnLGammaDecay, e.PnLdGammaDIV,
                    e.PnLDeltaIVdS, e.PnLRho, (double)e.PnLDeltaFillMid, (double)e.PnLFee,
                };
                double currentTotal = e.PnLTotal;
                decimal currentActual = p.PnL;
                string key = seriesId + "|" + p.Symbol.Value;
                bool sameLife = _prevAttribution.TryGetValue(key, out AttrState previous) &&
                                previous.Life == p.Trade0.Ts0;

                double[] interval = new double[current.Length];
                for (int i = 0; i < current.Length; i++)
                {
                    interval[i] = sameLife ? current[i] - previous.Components[i] : current[i];
                }
                double total = sameLife ? currentTotal - previous.Total : currentTotal;
                decimal actual = sameLife ? currentActual - previous.Actual : currentActual;

                rows.Add(new AttributionRow
                {
                    Symbol = p.Symbol.Value,
                    Quantity = p.Quantity,
                    PnLDelta = interval[0],
                    PnLTheta = interval[1],
                    PnLVega = interval[2],
                    PnLGamma = interval[3],
                    PnLVanna = interval[4],
                    PnLVolga = interval[5],
                    PnLCharm = interval[6],
                    PnLThetaDecay = interval[7],
                    PnLSpeed = interval[8],
                    PnLColor = interval[9],
                    PnLZomma = interval[10],
                    PnLDeltaIvds = interval[11],
                    PnLRho = interval[12],
                    PnLSpread = (decimal)interval[13],
                    PnLFee = (decimal)interval[14],
                    PnLModel = total,
                    PnLActual = actual,
                    PnLResidual = actual - (decimal)total,
                });

                _prevAttribution[key] = new AttrState
                {
                    Life = p.Trade0.Ts0,
                    Components = current,
                    Total = currentTotal,
                    Actual = currentActual,
                };
            }
            return rows;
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

    /// <summary>One interval attribution row, already differenced against the prior observation.</summary>
    internal sealed class AttributionRow
    {
        public string Symbol;
        public decimal Quantity;
        public double PnLDelta;
        public double PnLTheta;
        public double PnLVega;
        public double PnLGamma;
        public double PnLVanna;
        public double PnLVolga;
        public double PnLCharm;
        public double PnLThetaDecay;
        public double PnLSpeed;
        public double PnLColor;
        public double PnLZomma;
        public double PnLDeltaIvds;
        public double PnLRho;
        public decimal PnLSpread;
        public decimal PnLFee;
        public double PnLModel;
        public decimal PnLActual;
        public decimal PnLResidual;
    }
}
