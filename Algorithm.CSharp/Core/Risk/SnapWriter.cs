using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using QuantConnect.Configuration;
using QuantConnect.Logging;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    /// <summary>
    /// Writes one portfolio snapshot per call to ClickHouse (`JSONEachRow`).
    ///
    /// OTLP carries the scalars — greeks, PnL, per-position gauges — but a stress curve and a
    /// holdings vector are arrays, and arrays do not fit a metric. This is the research plane:
    /// one row per (run, underlying, backtest timestamp), the row IS the snapshot, so a dashboard
    /// can scrub `ts` and read the whole risk state without joins.
    ///
    /// Settings resolve the same way the rest of the algorithm's do: <c>Config.Get</c> reads
    /// <c>Launcher/config.json</c> and lets an environment variable named after the key override it,
    /// so a local backtest needs no container env at all. The CLICKHOUSE_* spelling stays supported
    /// for the cloud jobs that already set it. With no URL resolved the writer is inert.
    ///   clickhouse-url       e.g. http://vultr1:8123      (env CLICKHOUSE_URL)
    ///   clickhouse-user      default "user"                (env CLICKHOUSE_USER)
    ///   clickhouse-password  "" — supply from the env     (env CLICKHOUSE_PASSWORD)
    ///   clickhouse-database  default "research"           (env CLICKHOUSE_DATABASE)
    ///   LEAN_RUN_ID          optional; falls back to CONTAINER_NAME then host:pid
    /// </summary>
    public sealed class SnapWriter : IDisposable
    {
        private const string Table = "research.backtest_snaps";
        private const string AttributionTable = "research.pnl_attribution";

        /// <summary>Stress grid: -20 % … +20 % in 1 % steps, matching the theta MILP's band.</summary>
        private static readonly double[] Shocks =
            Enumerable.Range(-20, 41).Select(i => i / 100.0).ToArray();

        private readonly Foundations _algo;
        private readonly Dictionary<Symbol, RiskProfile> _profiles = new();
        private readonly HttpClient _http;
        private readonly string _url;
        private readonly string _user;
        private readonly string _password;
        private readonly string _database;
        private readonly string _runId;
        private bool _disabled;
        private long _written;
        private long _failed;

        /// <summary>
        /// One setting. The URL is env-first: a backtest runs on whichever host the scheduler
        /// picks, so the ClickHouse endpoint belongs to the run (CLICKHOUSE_URL from the sweep
        /// defaults), not to the image. The rest stay config-first with an env fallback, which is
        /// how the container has always supplied the credentials.
        /// </summary>
        private static string Setting(string key, string envKey, string fallback, bool envFirst = false)
        {
            if (envFirst)
            {
                string fromEnv = Environment.GetEnvironmentVariable(envKey);
                if (!string.IsNullOrWhiteSpace(fromEnv)) return fromEnv.Trim();
            }
            string value = Config.Get(key, string.Empty);
            if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            value = Environment.GetEnvironmentVariable(envKey);
            return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        }

        public static bool IsConfigured =>
            !string.IsNullOrWhiteSpace(Setting("clickhouse-url", "CLICKHOUSE_URL", string.Empty, envFirst: true));

        public SnapWriter(Foundations algo)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
            _url = Setting("clickhouse-url", "CLICKHOUSE_URL", string.Empty, envFirst: true).TrimEnd('/');
            _user = Setting("clickhouse-user", "CLICKHOUSE_USER", "user");
            _password = Setting("clickhouse-password", "CLICKHOUSE_PASSWORD", string.Empty);
            _database = Setting("clickhouse-database", "CLICKHOUSE_DATABASE", "research");
            _runId = ResolveRunId();
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        }

        private static string ResolveRunId()
        {
            // The algorithm sets the canonical id at Initialize (BuildRunId); reuse it so the snap
            // table and the OTLP resource attribute agree on one string.
            string id = OpenTelemetryLogHandler.RunId;
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            id = Environment.GetEnvironmentVariable("LEAN_RUN_ID");
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            id = Environment.GetEnvironmentVariable("CONTAINER_NAME");
            if (!string.IsNullOrWhiteSpace(id)) return id.Trim();
            return $"{Environment.MachineName}:{Environment.ProcessId}";
        }

        /// <summary>Snapshot one underlying (snap row + attribution rows). Never throws.</summary>
        public void Write(Symbol underlying)
        {
            if (_disabled) return;
            try
            {
                string body = BuildRow(underlying);
                if (!Post(Table, body)) return;
                if (++_written % 50 == 1)
                {
                    _algo.Log($"{_algo.Time} SnapWriter: {_written} snap(s) written for {underlying.Value}");
                }
                // Attribution rides the same clock: one row per open position, with the residual.
                WriteAttribution(underlying);
            }
            catch (Exception error)
            {
                if (++_failed % 20 == 1)
                {
                    _algo.Error($"{_algo.Time} SnapWriter: {error.Message}");
                }
            }
        }


        /// <summary>POST a JSONEachRow body to `table`. Returns false on a non-2xx (logged, rate-limited).</summary>
        private bool Post(string table, string body)
        {
            string url = $"{_url}/?database={Uri.EscapeDataString(_database)}" +
                         $"&user={Uri.EscapeDataString(_user)}" +
                         $"&password={Uri.EscapeDataString(_password)}" +
                         "&query=" + Uri.EscapeDataString($"INSERT INTO {table} FORMAT JSONEachRow");
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            HttpResponseMessage resp = _http.PostAsync(url, content).GetAwaiter().GetResult();
            if (resp.IsSuccessStatusCode) return true;
            // A rejected credential will be rejected on every row, so switch the writer off and say
            // why once. Without this a local backtest that inherits the config.json URL but has no
            // password logs an error per snap for hours.
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized ||
                resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                _disabled = true;
                _algo.Error($"{_algo.Time} SnapWriter: disabled — ClickHouse rejected user '{_user}' " +
                            "on " + _url + ". Set clickhouse-password in config.json or CLICKHOUSE_PASSWORD.");
                return false;
            }
            string text = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (++_failed % 20 == 1)
            {
                _algo.Error($"{_algo.Time} SnapWriter: {table} HTTP {(int)resp.StatusCode} — {Trim(text)}");
            }
            return false;
        }

        /// <summary>
        /// One attribution row per open position: the PnLExplain components plus the reconciliation
        /// (`pnl_actual - pnl_model`). The residual is the whole point — without it you cannot tell
        /// whether the decomposition explains the mark or is merely self-consistent.
        /// </summary>
        public void WriteAttribution(Symbol underlying)
        {
            if (_disabled) return;
            try
            {
                var rows = new List<string>();
                foreach (Position p in _algo.Positions.Values
                             .Where(x => x.UnderlyingSymbol == underlying && x.Quantity != 0))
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

                    var sb = new StringBuilder(640);
                    sb.Append('{');
                    AppendString(sb, "run_id", _runId); sb.Append(',');
                    AppendString(sb, "ts", _algo.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)); sb.Append(',');
                    AppendString(sb, "underlying", underlying.Value); sb.Append(',');
                    AppendString(sb, "symbol", p.Symbol.Value); sb.Append(',');
                    AppendNumber(sb, "quantity", p.Quantity); sb.Append(',');
                    AppendNumber(sb, "pnl_delta", (decimal)e.PnLDelta); sb.Append(',');
                    AppendNumber(sb, "pnl_theta", (decimal)e.PnLTheta); sb.Append(',');
                    AppendNumber(sb, "pnl_vega", (decimal)e.PnLVega); sb.Append(',');
                    AppendNumber(sb, "pnl_gamma", (decimal)e.PnLGamma); sb.Append(',');
                    AppendNumber(sb, "pnl_vanna", (decimal)e.PnLVanna); sb.Append(',');
                    AppendNumber(sb, "pnl_volga", (decimal)e.PnLVolga); sb.Append(',');
                    AppendNumber(sb, "pnl_charm", (decimal)e.PnLDeltaDecay); sb.Append(',');
                    AppendNumber(sb, "pnl_theta_decay", (decimal)e.PnLThetaDecay); sb.Append(',');
                    AppendNumber(sb, "pnl_speed", (decimal)e.PnLdS3); sb.Append(',');
                    AppendNumber(sb, "pnl_color", (decimal)e.PnLGammaDecay); sb.Append(',');
                    AppendNumber(sb, "pnl_zomma", (decimal)e.PnLdGammaDIV); sb.Append(',');
                    AppendNumber(sb, "pnl_delta_ivds", (decimal)e.PnLDeltaIVdS); sb.Append(',');
                    AppendNumber(sb, "pnl_rho", (decimal)e.PnLRho); sb.Append(',');
                    AppendNumber(sb, "pnl_spread", e.PnLDeltaFillMid); sb.Append(',');
                    AppendNumber(sb, "pnl_fee", e.PnLFee); sb.Append(',');
                    AppendNumber(sb, "pnl_model", (decimal)e.PnLTotal); sb.Append(',');
                    AppendNumber(sb, "pnl_actual", p.PnL); sb.Append(',');
                    AppendNumber(sb, "pnl_residual", p.PnL - (decimal)e.PnLTotal);
                    sb.Append('}');
                    rows.Add(sb.ToString());
                }

                if (rows.Count == 0) return;
                Post(AttributionTable, string.Join("\n", rows));
            }
            catch (Exception error)
            {
                if (++_failed % 20 == 1)
                {
                    _algo.Error($"{_algo.Time} SnapWriter.WriteAttribution: {error.Message}");
                }
            }
        }

        private static string Trim(string text) =>
            string.IsNullOrEmpty(text) ? "" : (text.Length > 300 ? text.Substring(0, 300) : text);

        private string BuildRow(Symbol underlying)
        {
            Symbol und = underlying;
            var positions = _algo.Positions.Values
                .Where(p => p.UnderlyingSymbol == und && p.Quantity != 0)
                .ToList();

            decimal spot = _algo.Securities[und].Price;
            decimal nlv = _algo.Portfolio.TotalPortfolioValue;
            decimal pnl = nlv - _algo.TotalPortfolioValueSinceStart;

            var sb = new StringBuilder(1024);
            sb.Append('{');
            AppendString(sb, "run_id", _runId); sb.Append(',');
            // ClickHouse column is DateTime64(3, 'America/New_York'): write the backtest clock as-is.
            AppendString(sb, "ts", _algo.Time.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)); sb.Append(',');
            AppendString(sb, "underlying", und.Value); sb.Append(',');
            AppendNumber(sb, "spot", spot); sb.Append(',');
            AppendNumber(sb, "nlv", nlv); sb.Append(',');
            AppendNumber(sb, "pnl", pnl); sb.Append(',');
            AppendNumber(sb, "delta", Risk(und, Metric.DeltaTotal)); sb.Append(',');
            // Options-only legs next to the total: `delta` includes the equity position (Position.
            // UnderlyingSymbol for an equity is the symbol itself and DeltaTotal is the quantity), so a
            // chart that looked option-only was in fact already carrying the hedge. These two columns
            // make the split explicit instead of inferring it from EquityPosition.
            AppendNumber(sb, "delta_options", Risk(und, Metric.DeltaTotal, optionsOnly: true)); sb.Append(',');
            AppendNumber(sb, "gamma_options", Risk(und, Metric.GammaTotal, optionsOnly: true)); sb.Append(',');
            AppendNumber(sb, "gamma", Risk(und, Metric.GammaTotal)); sb.Append(',');
            // Per vol POINT (VegaTotal's unit since 2026-11-19) — the same number a vega budget uses.
            AppendNumber(sb, "vega", Risk(und, Metric.VegaTotal)); sb.Append(',');
            AppendNumber(sb, "theta", Risk(und, Metric.ThetaTotal)); sb.Append(',');

            // stress curve: one stressed-PnL number per shock
            sb.Append("\"shocks\":[");
            for (int i = 0; i < Shocks.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Shocks[i].ToString("0.####", CultureInfo.InvariantCulture));
            }
            sb.Append("],\"pnl_curve\":[");
            for (int i = 0; i < Shocks.Length; i++)
            {
                if (i > 0) sb.Append(',');
                decimal stressed;
                try
                {
                    stressed = Profile(und).StressedPnlPositions(positions, Shocks[i] * 100.0);
                }
                catch
                {
                    stressed = 0m;
                }
                sb.Append(stressed.ToString("0.####", CultureInfo.InvariantCulture));
            }
            sb.Append("],");

            // Nested column: JSONEachRow wants one array per SUBCOLUMN, dotted. A nested object
            // ({"holdings":{"symbol":[...]}}) is silently dropped unless the server has
            // input_format_json_named_tuples_as_objects=1 — which is how the first demo rows
            // landed with empty holdings.
            sb.Append("\"holdings.symbol\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                AppendRawString(sb, positions[i].Symbol.Value);
            }
            sb.Append("],\"holdings.quantity\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].Quantity.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.mid\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].Mid1.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.iv\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].IVMid1.ToString("0.######", CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.delta\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].DeltaTotal().ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.gamma\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].GammaTotal().ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.vega\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].VegaTotal().ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"holdings.theta\":[");
            for (int i = 0; i < positions.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(positions[i].ThetaTotal().ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("]");
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>One RiskProfile per underlying; it needs the Equity security, not a null.</summary>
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
                    filter: optionsOnly ? (Func<IEnumerable<Position>, IEnumerable<Position>>)(ps => ps.Where(p => p.SecurityType == SecurityType.Option)) : null);
            }
            catch
            {
                return 0m;
            }
        }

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

        public void Dispose() => _http.Dispose();
    }
}
