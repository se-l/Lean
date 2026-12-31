using Google.Protobuf.Collections;
using NodaTime;
using QuantConnect.Algorithm.CSharp.Core.IO;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;
using QuantConnect.Util;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Need to log this well. What do I wanna know.
    /// Key is the IV or price being returned by this class and whether the utility of the respective option aligns with what is quoted. Given all option quotes depend on 
    /// how much the cheapest option is swept, best to log that too in each order. Simpler later...
    /// Therefore, need to log each time: 
    /// 
    /// Time | Option | IV | Price | PriceUnderlying | Utility | Vega | BestOption | BestOptionIV | BestOptionUtility
    /// All this will be difficult to test for correctness. But the limit order files should have a reference of IV, so could plot the quoted IV per option. Still tricky to test. Would need to check that the quoted util is equal
    /// 
    /// A handler like this will be also implemented for sweeping TargetPortfolioOptions... Highest utility first.
    /// 
    /// How to sweep and keep track of it.
    /// Best scenario is the benchmark. Its utility is slowly reduced by the sweep speed. The sweep speed is the difference between the scenario and the minimum IV divided by time.
    /// So how keep track of it? Send every orderEvent into this. Once best scenario has been received, can start sweeping all scenarios...
    /// </summary>
    public class RiskScenarioHandler
    {
        /// <summary>Cap on scored scenarios carried into the order loop (see SetScenarios).</summary>
        private const int MaxScenarios = 100;

        private Dictionary<Equity, IEnumerable<PfRiskScenarioPb>> PfRiskScenarios { get; set; }
        public Dictionary<Equity, Option[]> TradableOptions { get; internal set; }
        private readonly Foundations _algo;
        private Dictionary<Tuple<Option, OrderDirection>, double> ScenarioUtilities { get; set; }
        private Dictionary<Tuple<Option, OrderDirection>, double> ScenarioEntryIVs { get; set; }
        private Dictionary<Equity, Tuple<Option, OrderDirection>> BestOrder { get; set; }
        private Dictionary<Equity, PfRiskScenarioPb> BestScenario { get; set; }        
        private Dictionary<Equity, TimeSpan> SweepDuration { get; set; }
        private ConcurrentDictionary<Equity, List<SweepSchedule>> _schedules = new();

        /// <summary>
        /// One sweep clock per ORDER TICKET, i.e. per (contract, direction); removed when that ticket
        /// reaches a terminal state. The anchors are FROZEN at the first quote: a live bid/ask as the
        /// anchor means the walk collapses onto our own quote when other participants tighten the
        /// spread around it (observed: spread 10 -> 1, then the sweep covered the whole original range
        /// in one step). Targets stay dynamic but are capped by our own surface.
        /// </summary>
        private sealed class SweepState
        {
            public Symbol Symbol;
            public OrderDirection Direction;
            public DateTime StartTime;
            public TimeSpan Duration;
            /// <summary>
            /// Set when the resting order is cancelled by the IB conditional cancel band. The sweep
            /// state (anchors, StartTime, frontier membership) is kept through the off-market wait so
            /// the next quote resumes the walk instead of re-anchoring at the touch (ratio 0).
            /// </summary>
            public DateTime ConditionCanceledAt;
            public double IvStart;       // frozen: IV(favourable(near touch, surface price)) at start
            public decimal PriceStart;   // NPV(IvStart), the price at ratio 0
            public double UtilityStart;  // USD utility of trading at PriceStart
            // True only while UtilityStart is being priced. Pricing it means evaluating a full utility,
            // whose risk-scenario term comes straight back into this sweep; the re-entrant call has to
            // see the state and return it, not treat it as stale and build another one.
            public bool IsPricing;

            // Last SweepRatio diagnostic snapshot, written on every quote for the SweepIV log line.
            public double LastRatio;
            public double LastRangeUsd;
            public double LastDepthUsd;
            public double LastRemainingUsd;
            public double LastFrontierUsd;
            public double LastCatchUpUsdPerSec;
            public string LastMode = "";
            public string LastLoggedMode = "";
            public long LastFrontierId;
            public DateTime LastFrontierStart;
            public double LastF0Usd;
            public double LastPaceUsdPerSec;
            public double LastFrontierTauSeconds;   // "exp" profile: frontier time constant (0 = linear)
            public double LastRefUtilityUsd;
            public double LastFloorUsd;
            public double LastFrontierAtEntryUsd;
            public double LastGapUsd;
            public double LastGap0Usd;
            public double LastTauSeconds;
            public double LastActivationSec;
            public long FrontierId;

            // Curve memo: price/target are functions of (ivNow, ivTarget) and the frozen anchor vega.
            // Recomputing them every second for a multi-minute sweep walk is pure waste; the ratio that
            // actually drives the quote is time-based and stays live. 0 disables the memo.
            public DateTime LastCurveTime;
            public decimal LastCurvePrice;
            public decimal LastCurveTargetPrice;
            public double LastCurveIvNow;
            public double LastCurveIvTarget;
        }

        /// <summary>
        /// Shared USD sweep frontier for one (underlying, direction). F(t) starts at the highest
        /// anchor utility of the initial batch and declines along the configured sweep profile:
        /// "linear" = the scheduled USD pace of a reference contract; "exp" = an exponential front
        /// (speed starts near ln(1/rho) x the linear pace and relaxes with tau = Duration/ln(1/rho))
        /// over a small linear tail, so (1-rho) of the walk range is covered by the Duration and the
        /// frontier never freezes. Existing orders track F(t); a late entrant with a higher remaining utility uses
        /// proportional catch-up (time constant <see cref="FoundationsConfig.SweepCatchUpTauSeconds"/>)
        /// instead of resetting the frontier or jumping the spread. Removed when no live option
        /// tickets remain for the underlying/direction so a fresh batch starts a fresh frontier.
        /// </summary>
        private sealed class SweepFrontierState
        {
            public long Id;
            public Symbol Underlying;
            public OrderDirection Direction;
            public DateTime StartTime;
            public double F0Usd;
            public double FloorUsd;
            public double PaceUsdPerSec;
            public double TauSeconds;            // "exp": F relaxes as e^(-t/tau)
            public double ExpFrontUsd;           // "exp": USD decline the exponential front carries
            public double TailPaceUsdPerSec;     // "exp": linear tail pace (USD/s) after the front
            public bool PaceSet;
            public double ReferenceUtilityUsd;
            public DateTime LastAccessTime;
            public bool FloorLogged;
        }

        private long _nextFrontierId;

        // Concurrent: the pricing path quotes contracts in parallel and ClearSweep runs on order events.
        private readonly ConcurrentDictionary<(Symbol Symbol, OrderDirection Direction), SweepState> _sweeps = new();
        private readonly ConcurrentDictionary<(Symbol Underlying, OrderDirection Direction), SweepFrontierState> _sweepFrontiers = new();
        private readonly ConcurrentDictionary<(Symbol, DateTime), double> _vegaByBar = new();

        // Two throttles for the sweep's diagnostics: one line per contract per minute saying WHY a
        // sweep IV is missing, and one reprice pass per equity per minute (the gate runs on every
        // slice; a pass only pays one GetQuote per lagging ticket instead of a full RunSignals pass).
        private readonly Dictionary<(Symbol, OrderDirection), DateTime> _lastSweepNullReasonLog = new();
        private readonly Dictionary<Equity, DateTime> _lastSweepRefresh = new();
        private static readonly TimeSpan SweepLogThrottle = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan SweepRefreshPeriod = TimeSpan.FromMinutes(1);
        public RiskScenarioHandler(Foundations algo)
        {
            PfRiskScenarios = new();
            TradableOptions = new();
            ScenarioUtilities = new();
            ScenarioEntryIVs = new();
            BestOrder = new();
            BestScenario = new();
            SweepDuration = new();
            _algo = algo;
        }
        private bool IsSweepScheduled(Equity equity, OrderDirection direction)
        {
            if (!_schedules.ContainsKey(equity))
            {
                // The schedule is CONFIG, not a scenario response: populate it on demand so a sweep can
                // start before the first SetScenarios round trip (and after a fill cleared the state).
                SetSweepSchedules(equity, direction);
            }

            if (!_schedules.ContainsKey(equity) || _schedules[equity].Count == 0)
            {
                _algo.Error($"{_algo.Time} RiskScenarioHandler.IsSweepScheduled(): No schedules found for equity: {equity.Symbol.Value}");
                return false;
            }
            
            return _schedules[equity].Any(s => 
            _algo.ActiveRegimes[equity].Contains(s.MarketRegime)
            && _algo.Time.Date + s.Start <= _algo.Time 
            && _algo.Time <= _algo.Time.Date + s.End
            && s.Direction == direction
            );
        }
        internal void SetScenarios(PfRiskScenarioPb[] scenarios)
        {
            if (scenarios.Length == 0)
            {
                return;
            }
            Equity equity = _algo.ToEquity(scenarios.First().Underlying);
            if (equity == null)
            {
                _algo.Error($"{_algo.Time} RiskScenarioHandler.SetScenarios(): No equity found for scenarios: {scenarios.First().Underlying}");
                return;
            }

            PfRiskScenarios[equity] = scenarios
                // Rank, do not threshold on Score. A score is mind's marginal for the last lot in
                // the direction of its solved position; a funding wing is legitimately negative (it
                // pays for the body), so `Score > 0` silently deleted every wing from the candidate
                // set and the structure could only be completed from leftovers. The economic gate
                // is the composite utility (MinUtility) at quote time, not the candidate score.
                .Where(s => SubscribedOption(equity, GetOptionHolding(equity, s.HoldingsHedge)?.Symbol) != null)
                // Only the best scenarios are actionable, and every survivor costs a full utility
                // evaluation in GetDesiredOrders (two utilities, each with a greek vector across DS
                // buckets: 736 scenarios measured ~94 s of compute per pass). Keeping the top 100 by
                // score bounds the loop without changing which hedge wins.
                .OrderByDescending(s => s.Score)
                .Take(MaxScenarios)
                .ToArray();

            if (!PfRiskScenarios[equity].Any())
            {
                _algo.Error($"{_algo.Time} RiskScenarioHandler.SetScenarios(): No valid scenarios found for equity: {equity.Symbol.Value}");
                return;
            }

            TradableOptions[equity] = PfRiskScenarios[equity]
                .Select(s => GetOptionHolding(equity, s.HoldingsHedge))
                .Select(h => SubscribedOption(equity, h?.Symbol))
                // Several scenarios commonly share one hedge contract; the utility loop is keyed by
                // contract, so duplicates would only re-evaluate the same option with different DS
                // weights. Contracts that are not carried yet are dropped until the next rebuild.
                .Where(option => option != null)
                .Distinct()
                .ToArray();

            _algo.Log($"{_algo.Time} SetScenarios(): # ${PfRiskScenarios[equity].Count()} / ${scenarios.Length} scenarios.");

            SetScenarioFillIVs(equity);
            SetBestScenario(equity);
            SetSweepSchedules(equity, OrderDirection.Buy);
            SetSweepSchedules(equity, OrderDirection.Sell);
            SetSweepDuration(equity);
        }

        /// <summary>
        /// The sweep curve for a contract, in PRICE terms: the live touch at ratio 0, walking towards the
        /// branch's target price as the active schedule's Duration elapses.
        ///
        /// Anchored on the touch PRICE, not on an entry IV. An entry IV from any source (feed, solver,
        /// scenario) that does not price back to the touch moves the whole walk, and the pricer turns that
        /// IV straight into a limit price: with a stale ask IV of 0.92 against a 9.55 ask that prices near
        /// 0.66, the second quote crossed 80% of the spread on the first tick. Anchoring on the price makes
        /// ratio 0 exactly the touch, by construction.
        /// </summary>
        internal (decimal Price, decimal EntryPrice, decimal TargetPrice, double Ratio, double TargetIv)? SweepCurve(Option option, OrderDirection direction)
        {
            _algo.PerfSweeps++;
            using var _pcs = PricingCallSite.Scope("Sweep");
            var sw = Stopwatch.StartNew();
            var curve = ComputeSweepCurve(option, direction);
            string clock = "clock=none";
            string frontier = "";
            if (_sweeps.TryGetValue((option.Symbol, direction), out SweepState state))
            {
                clock = $"clock={(_algo.Time - state.StartTime).ToString(@"hh\:mm\:ss")}/{state.Duration} start={state.StartTime:HH:mm:ss} live={LiveTicket(option.Symbol) != null}";
                frontier = $" uUsd={state.UtilityStart:0.00} rangeUsd={state.LastRangeUsd:0.00} depthUsd={state.LastDepthUsd:0.00} " +
                           $"remainingUsd={state.LastRemainingUsd:0.00} frontierUsd={state.LastFrontierUsd:0.00} " +
                           $"sweepTauSec={state.LastFrontierTauSeconds:0.0} catchUpUsdPerSec={state.LastCatchUpUsdPerSec:0.000} mode={state.LastMode} " +
                           $"frontierId={state.LastFrontierId} frontierStart={state.LastFrontierStart:HH:mm:ss} " +
                           $"frontierAgeSec={(state.LastFrontierStart == default ? 0 : (_algo.Time - state.LastFrontierStart).TotalSeconds):0.0} " +
                           $"f0Usd={state.LastF0Usd:0.00} paceUsdPerSec={state.LastPaceUsdPerSec:0.000000} " +
                           $"refUsd={state.LastRefUtilityUsd:0.00} floorUsd={state.LastFloorUsd:0.00} " +
                           $"entryFUsd={state.LastFrontierAtEntryUsd:0.00} gapUsd={state.LastGapUsd:0.00} " +
                           $"gap0Usd={state.LastGap0Usd:0.00} tauSec={state.LastTauSeconds:0.0} activationSec={state.LastActivationSec:0.0}";
            }
            _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepIV(): Sweeping {option.Symbol.Value}, direction={direction}, " +
                      (curve.HasValue
                          ? $"targetIv={curve.Value.TargetIv:0.000}, entry={curve.Value.EntryPrice:0.0000}, target={curve.Value.TargetPrice:0.0000}, ratio={curve.Value.Ratio:0.000}, price={curve.Value.Price:0.0000}, {clock}{frontier}"
                          : $"no sweep (see the sweep source line for the reason), {clock}{frontier}"));
            _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepIvTiming: {option.Symbol.Value}, {direction}, total={sw.ElapsedMilliseconds}ms");
            return curve;
        }

        /// <summary>Current sweep price only, for callers that must not log on every slice.</summary>
        internal decimal? SweepPriceNow(Option option, OrderDirection direction) => ComputeSweepCurve(option, direction)?.Price;

        /// <summary>
        /// The sweep curve for one contract: its FROZEN start anchor (IV) walking towards a
        /// surface-capped target over the active schedule's duration.
        ///
        /// He asked for exactly this: the anchor cannot be a live bid/ask, because other participants
        /// tighten the spread around our own quote and the whole walk then collapses onto the new,
        /// much smaller spread (spread 10 -> 1, and the sweep covered the original range in one step).
        /// Start = favourable(near touch, surface price) captured once; target =
        /// favourable(far touch, surface price) derived per evaluation, so our own surface - not the
        /// book - is the ceiling.
        ///
        /// The ratio is not time-only: see SweepRatio, which applies the equi-utility frontier.
        /// </summary>
        /// <summary>Configured sweep price mode for this underlying ("npv" when unset).</summary>
        private string SweepPriceModeFor(Symbol underlying)
        {
            Dictionary<string, string> modes = _algo.Cfg.SweepPriceMode;
            if (modes == null) return "npv";
            if (modes.TryGetValue(Underlying(underlying).Value, out string mode)) return mode;
            return modes.TryGetValue(CfgDefault, out mode) ? mode : "npv";
        }

        /// <summary>Configured sweep frontier profile for this underlying ("linear" when unset).</summary>
        private string SweepProfileFor(Symbol symbol)
        {
            Dictionary<string, string> profiles = _algo.Cfg.SweepProfile;
            if (profiles == null) return "linear";
            if (profiles.TryGetValue(Underlying(symbol).Value, out string profile)) return profile;
            return profiles.TryGetValue(CfgDefault, out profile) ? profile : "linear";
        }

        private bool SweepProfileIsExp(Symbol symbol) =>
            string.Equals(SweepProfileFor(symbol), "exp", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Exponential-profile constants for a reference contract's walk range: tau = Duration / ln(1/rho);
        /// the exp phase carries (1 - rho - tail) / (1 - rho) of the range and the linear tail settles at
        /// tail x the historical pace. The tail is load-bearing: a pure exp-to-floor decay freezes
        /// completion when the floor sits far below the utility scale (live SweepMinUtilityUsd is -1e9,
        /// so a floor-anchored decay would consume the whole range almost instantly), and late batch
        /// legs only finish if the frontier keeps drifting. F(t) = F0 - front*(1 - e^(-t/tau)) - tailPace*t
        /// covers (1-rho) of the walk range in Duration and never stalls.
        /// </summary>
        private (double TauSeconds, double FrontUsd, double TailUsdPerSec) SweepExpConstants(TimeSpan duration, double rangeUsd)
        {
            if (duration <= TimeSpan.Zero || !(rangeUsd > 0)) return (0.0, 0.0, 0.0);
            double rho = Math.Clamp(_algo.Cfg.SweepProfileRho, 0.001, 0.5);
            double tail = Math.Clamp(_algo.Cfg.SweepProfileTailRate, 0.005, 1.0);
            double seconds = duration.TotalSeconds;
            double tauSeconds = seconds / Math.Log(1.0 / rho);
            double frontUsd = Math.Max(0.0, rangeUsd * (1.0 - rho - tail) / (1.0 - rho));
            double tailUsdPerSec = rangeUsd * tail / seconds;
            return (tauSeconds, frontUsd, tailUsdPerSec);
        }

        private void SetSweepExpConstants(SweepFrontierState group, TimeSpan duration, double rangeUsd)
        {
            (double tauSeconds, double frontUsd, double tailUsdPerSec) = SweepExpConstants(duration, rangeUsd);
            group.TauSeconds = tauSeconds;
            group.ExpFrontUsd = frontUsd;
            group.TailPaceUsdPerSec = tailUsdPerSec;
        }

        /// <summary>
        /// Frontier value at an elapsed time. Linear: F0 - pace*elapsed. Exponential: the exp front plus
        /// the linear tail, both in USD of decline, clamped at the floor. Falls back to the linear form
        /// when the exp profile is not configured or has no constants (missing Duration/range).
        /// </summary>
        private double FrontierUsdAt(Symbol symbol, SweepFrontierState group, double elapsed)
        {
            if (SweepProfileIsExp(symbol) && group.TauSeconds > 1e-9)
            {
                double declineUsd = group.ExpFrontUsd * (1.0 - Math.Exp(-elapsed / group.TauSeconds))
                                    + group.TailPaceUsdPerSec * elapsed;
                return Math.Max(group.FloorUsd, group.F0Usd - declineUsd);
            }
            return Math.Max(group.FloorUsd, group.F0Usd - group.PaceUsdPerSec * elapsed);
        }

        /// <summary>
        /// Time (seconds since the frontier started) at which the exp-fronted frontier crosses marginal
        /// utility u. The decline is strictly increasing in t and the linear tail alone brackets the root
        /// at (F0 - u) / tailPace, so a bounded bisection converges.
        /// </summary>
        private static double ExpActivationElapsed(SweepFrontierState group, double u)
        {
            double sigmaUsd = group.F0Usd - u;
            if (sigmaUsd <= 0.0) return 0.0;
            if (!(group.TailPaceUsdPerSec > 0.0) || !(group.TauSeconds > 0.0))
            {
                return double.PositiveInfinity;   // no decline at all: never activates
            }
            double lo = 0.0;
            double hi = Math.Min(sigmaUsd / group.TailPaceUsdPerSec, 1e9);
            for (int i = 0; i < 64; i++)
            {
                double mid = 0.5 * (lo + hi);
                double declineUsd = group.ExpFrontUsd * (1.0 - Math.Exp(-mid / group.TauSeconds))
                                    + group.TailPaceUsdPerSec * mid;
                if (declineUsd >= sigmaUsd) hi = mid; else lo = mid;
            }
            return hi;
        }

        private (decimal Price, decimal EntryPrice, decimal TargetPrice, double Ratio, double TargetIv)? ComputeSweepCurve(Option option, OrderDirection direction)
        {
            // Master switch. With sweeping off the price always comes from the model/placement strategy,
            // which removes the curve computation, its NPV/greek calls and the sweep logs in one go.
            if (!_algo.Cfg.SweepEnabled) return null;

            Equity equity = _algo.ToEquity(Underlying(option.Symbol));
            if (equity == null)
            {
                LogSweepNullReason(option, direction, $"no equity security for underlying {Underlying(option.Symbol)}");
                return null;
            }

            if (!IsSweepScheduled(equity, direction))
            {
                LogSweepNullReason(option, direction, "no sweep schedule matches the active regime/direction at this time");
                return null;
            }

            decimal nearTouch = NearTouch(option, direction);
            decimal farTouch = FarTouch(option, direction);
            decimal? surfacePrice = SurfacePrice(option);
            if (nearTouch <= 0 || farTouch <= 0 || surfacePrice == null)
            {
                LogSweepNullReason(option, direction, $"one-sided book or uncalibrated surface (near={nearTouch:0.0000}, far={farTouch:0.0000}, surface={(surfacePrice.HasValue ? surfacePrice.Value.ToString("0.0000") : "none")})");
                return null;
            }

            SweepState state = GetOrCreateSweep(option, direction, nearTouch, surfacePrice.Value);
            if (state == null)
            {
                return null;   // GetOrCreateSweep logged the reason
            }

            // Target: dynamic, capped by our own surface (never better than fair value on our side).
            double ivTarget = Iv(Favourable(direction, farTouch, surfacePrice.Value), option);
            if (!double.IsFinite(ivTarget) || ivTarget <= 0)
            {
                LogSweepNullReason(option, direction, "the surface-capped target does not invert to an IV");
                return null;
            }

            // Monotone inwards. A target on the passive side of the start means our fair value sits
            // outside the touch on our own side: do not sweep at all, rest on the anchor, and say so.
            bool degenerate = direction == OrderDirection.Buy ? ivTarget <= state.IvStart : ivTarget >= state.IvStart;
            if (degenerate)
            {
                LogSweepNullReason(option, direction, $"fair value sits outside the touch (startIv={state.IvStart:0.000}, targetIv={ivTarget:0.000}) - not swept, resting at the anchor");
                ivTarget = state.IvStart;
                SweepFrontierState degenerateFrontier = GetOrRegisterFrontier(Underlying(option.Symbol), state.Direction, state);
                lock (degenerateFrontier)
                {
                    double degenerateElapsed = Math.Max(0.0, (_algo.Time - degenerateFrontier.StartTime).TotalSeconds);
                    state.LastMode = "degenerate";
                    state.LastRangeUsd = 0;
                    state.LastDepthUsd = 0;
                    state.LastRemainingUsd = state.UtilityStart;
                    state.LastFrontierId = degenerateFrontier.Id;
                    state.LastFrontierStart = degenerateFrontier.StartTime;
                    state.LastF0Usd = degenerateFrontier.F0Usd;
                    state.LastPaceUsdPerSec = degenerateFrontier.PaceUsdPerSec;
                    state.LastFrontierTauSeconds = degenerateFrontier.TauSeconds;
                    state.LastRefUtilityUsd = degenerateFrontier.ReferenceUtilityUsd;
                    state.LastFloorUsd = degenerateFrontier.FloorUsd;
                    state.LastFrontierUsd = FrontierUsdAt(option.Symbol, degenerateFrontier, degenerateElapsed);
                    state.LastCatchUpUsdPerSec = 0;
                    state.LastFrontierAtEntryUsd = state.LastFrontierUsd;
                    state.LastGapUsd = 0;
                    state.LastGap0Usd = 0;
                    state.LastTauSeconds = _algo.Cfg.SweepCatchUpTauSeconds;
                    state.LastActivationSec = 0;
                }
                if (state.LastLoggedMode != "degenerate")
                {
                    state.LastLoggedMode = "degenerate";
                    _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepMode(): {option.Symbol.Value} {state.Direction} mode=degenerate " +
                              $"start={state.StartTime:HH:mm:ss} frontierId={state.LastFrontierId} frontierStart={state.LastFrontierStart:HH:mm:ss} " +
                              $"uUsd={state.UtilityStart:0.00} ratio=0.000 frontierUsd={state.LastFrontierUsd:0.00} f0Usd={state.LastF0Usd:0.00} " +
                              $"paceUsdPerSec={state.LastPaceUsdPerSec:0.000000} sweepTauSec={state.LastFrontierTauSeconds:0.0} refUsd={state.LastRefUtilityUsd:0.00} floorUsd={state.LastFloorUsd:0.00}");
                }
            }

            double ratio = degenerate ? 0 : SweepRatio(state, option, ivTarget);
            double ivNow = state.IvStart + ratio * (ivTarget - state.IvStart);

            decimal price;
            decimal targetPrice;
            string sweepPriceMode = SweepPriceModeFor(option.Symbol);

            // Curve memo. The sweep is a 30-minute walk: within a couple of seconds the target IV and the
            // ratio barely move, yet every quote rebuilt both NPVs (56k curves in the AMAT run). Reuse the
            // last curve when it is fresh AND the IVs have not moved more than SweepMemoIvTolerance.
            double memoMs = _algo.Cfg.SweepMemoMs;
            if (memoMs > 0 && state.LastCurveTime != default)
            {
                double ageMs = (_algo.Time - state.LastCurveTime).TotalMilliseconds;
                double ivDrift = Math.Max(Math.Abs(ivNow - state.LastCurveIvNow), Math.Abs(ivTarget - state.LastCurveIvTarget));
                if (ageMs >= 0 && ageMs < memoMs && ivDrift < _algo.Cfg.SweepMemoIvTolerance)
                {
                    return (state.LastCurvePrice, state.PriceStart, state.LastCurveTargetPrice, ratio, ivTarget);
                }
            }

            if (string.Equals(sweepPriceMode, "npv", StringComparison.OrdinalIgnoreCase))
            {
                price = Npv(ivNow, option);
                targetPrice = degenerate ? state.PriceStart : Npv(ivTarget, option);
            }
            else
            {
                // Vega-linear walk: the sweep moves IV, and price moves ~vega per vol point. The anchor
                // vega is frozen with the anchor, so a whole curve costs ONE greek instead of two NPVs.
                double vegaAnchor = OptionContractWrap.E(_algo, option, _algo.Time.Date).Vega(state.IvStart);
                if (!double.IsFinite(vegaAnchor) || vegaAnchor <= 0)
                {
                    price = Npv(ivNow, option);
                    targetPrice = degenerate ? state.PriceStart : Npv(ivTarget, option);
                }
                else
                {
                    price = state.PriceStart + (decimal)(vegaAnchor * (ivNow - state.IvStart));
                    targetPrice = degenerate ? state.PriceStart : state.PriceStart + (decimal)(vegaAnchor * (ivTarget - state.IvStart));
                }
            }
            if (price <= 0 || targetPrice <= 0)
            {
                LogSweepNullReason(option, direction, $"the sweep IV does not price (ivNow={ivNow:0.000}, ivTarget={ivTarget:0.000})");
                return null;
            }

            state.LastCurveTime = _algo.Time;
            state.LastCurvePrice = price;
            state.LastCurveTargetPrice = targetPrice;
            state.LastCurveIvNow = ivNow;
            state.LastCurveIvTarget = ivTarget;

            return (price, state.PriceStart, targetPrice, ratio, ivTarget);
        }

        /// <summary>
        /// Sweep ratio for this contract at this instant on the shared USD utility frontier.
        ///
        /// Each order has anchor marginal utility u_i (USD per contract) and linear full-range cost
        /// c_i = 100 * vega * |ivTarget - ivStart|. A batch has one frontier F(t) in USD: F(0) is
        /// the highest anchor utility in the initial batch, and F declines along the configured sweep
        /// profile until the configured floor - "linear": a constant USD pace (c_ref / duration_ref);
        /// "exp": an exponential front that covers (1-rho) of the reference walk range in the
        /// schedule Duration (tau = Duration/ln(1/rho)) plus a small linear tail so the frontier
        /// never freezes. An order's remaining utility is R_i = u_i - d_i, where d_i is its USD
        /// sweep depth; its sweep ratio is r_i = d_i / c_i.
        ///
        ///   * waiting order (u_i below the frontier): rests at anchor until F crosses its u_i,
        ///     then follows F exactly (R_i = F, r_i = 0 at activation);
        ///   * caught-up order: follows F at the scheduled USD pace;
        ///   * late entrant / price laggard (u_i above F on entry): catches up proportionally,
        ///     gap(t) = gap(0) * exp(-t / tau), consuming v_F + gap/tau USD per second, so it
        ///     reaches the common remaining utility without resetting the batch or jumping the spread.
        ///
        /// All active and unclamped orders therefore share remaining marginal utility F(t); the
        /// full derivation, including why per-order fraction clocks are replaced by a USD pace,
        /// is in the 2026-12-20 sweep-frontier design notes.
        /// </summary>
        private double SweepRatio(SweepState state, Option option, double ivTarget)
        {
            state.LastRatio = 0;
            state.LastRangeUsd = 0;
            state.LastDepthUsd = 0;
            state.LastRemainingUsd = state.UtilityStart;
            state.LastFrontierUsd = 0;
            state.LastCatchUpUsdPerSec = 0;
            state.LastMode = "init";
            state.LastGapUsd = 0;
            state.LastGap0Usd = 0;
            state.LastActivationSec = 0;
            state.LastTauSeconds = _algo.Cfg.SweepCatchUpTauSeconds;
            state.LastFrontierId = 0;
            state.LastFrontierStart = default;
            state.LastF0Usd = 0;
            state.LastPaceUsdPerSec = 0;
            state.LastFrontierTauSeconds = 0;
            state.LastRefUtilityUsd = 0;
            state.LastFloorUsd = 0;
            state.LastFrontierAtEntryUsd = 0;

            double range = ivTarget - state.IvStart;
            if (Math.Abs(range) < 1e-9)
            {
                state.LastMode = "no-range";
                return 0;   // no room between the anchor and the surface: nothing to sweep
            }

            double vega = VegaForBar(option.Symbol);
            if (!(vega > 0))
            {
                state.LastMode = "no-vega";
                return 0;
            }

            double rangeUsd = 100.0 * vega * Math.Abs(range);
            if (!(rangeUsd > 0))
            {
                state.LastMode = "no-range-usd";
                return 0;
            }

            Symbol underlying = Underlying(option.Symbol);
            bool expProfile = SweepProfileIsExp(option.Symbol);
            SweepFrontierState group = GetOrRegisterFrontier(underlying, state.Direction, state);

            double ratio;
            double depthUsd;
            double remainingUsd;
            double frontierUsd;
            double catchUpRate;
            string mode = "init";
            double gap0 = 0;
            double gap = 0;
            double activationElapsed = 0;
            double frontierAtEntry = 0;
            double u = state.UtilityStart;

            lock (group)
            {
                group.LastAccessTime = _algo.Time;

                // Reference contract for the scheduled USD pace: the highest anchor-utility order in
                // the initial batch. Only same-StartTime members may update it; a later entrant must
                // not reset the on-going frontier.
                bool pacePicked = false;
                bool paceUpdated = false;
                string paceReason = "";
                if (!group.PaceSet && state.Duration > TimeSpan.Zero)
                {
                    group.PaceUsdPerSec = rangeUsd / state.Duration.TotalSeconds;
                    SetSweepExpConstants(group, state.Duration, rangeUsd);
                    group.PaceSet = true;
                    group.ReferenceUtilityUsd = state.UtilityStart;
                    pacePicked = true;
                    paceReason = "first-pace";
                }
                else if (state.StartTime == group.StartTime
                         && state.UtilityStart > group.ReferenceUtilityUsd
                         && state.Duration > TimeSpan.Zero)
                {
                    double oldPace = group.PaceUsdPerSec;
                    double oldRef = group.ReferenceUtilityUsd;
                    group.PaceUsdPerSec = rangeUsd / state.Duration.TotalSeconds;
                    SetSweepExpConstants(group, state.Duration, rangeUsd);
                    group.ReferenceUtilityUsd = state.UtilityStart;
                    paceUpdated = true;
                    paceReason = $"ref-update(oldRefUsd={oldRef:0.0000},oldPaceUsdPerSec={oldPace:0.000000})";
                }

                if (state.StartTime == group.StartTime && state.UtilityStart > group.F0Usd)
                {
                    double oldF0 = group.F0Usd;
                    group.F0Usd = state.UtilityStart;
                    LogFrontier("Update", group,
                        $"oldF0Usd={oldF0:0.0000} newF0Usd={group.F0Usd:0.0000} by={option.Symbol.Value} {state.Direction} start={state.StartTime:HH:mm:ss}");
                }
                if (pacePicked || paceUpdated)
                {
                    LogFrontier("Pace", group,
                        $"reason={paceReason} by={option.Symbol.Value} {state.Direction} stateStart={state.StartTime:HH:mm:ss} rangeUsd={rangeUsd:0.00} durationSec={state.Duration.TotalSeconds:0.0}");
                }

                double elapsed = Math.Max(0.0, (_algo.Time - group.StartTime).TotalSeconds);
                frontierUsd = FrontierUsdAt(option.Symbol, group, elapsed);

                double entryElapsed = Math.Max(0.0, (state.StartTime - group.StartTime).TotalSeconds);
                frontierAtEntry = FrontierUsdAt(option.Symbol, group, entryElapsed);

                double tau = _algo.Cfg.SweepCatchUpTauSeconds;
                double kappa = tau > 1e-9 ? 1.0 / tau : 0.0;

                depthUsd = 0.0;
                remainingUsd = u;
                catchUpRate = 0.0;

                if (u <= frontierAtEntry)
                {
                    // Below the current frontier: wait at anchor until F descends to u, then
                    // follow F exactly (no catch-up needed). Negative/floor-blocked utilities
                    // never activate.
                    bool profileReady = expProfile
                        ? group.TauSeconds > 1e-9 && group.TailPaceUsdPerSec > 0.0
                        : group.PaceUsdPerSec > 1e-12;
                    if (profileReady && u > group.FloorUsd)
                    {
                        activationElapsed = expProfile
                            ? ExpActivationElapsed(group, u)
                            : (group.F0Usd - u) / group.PaceUsdPerSec;
                        if (elapsed >= activationElapsed - 1e-9)
                        {
                            depthUsd = Math.Max(0.0, u - frontierUsd);
                            remainingUsd = u - depthUsd;
                            mode = "active";
                        }
                        else
                        {
                            mode = "waiting";
                        }
                    }
                    else
                    {
                        mode = u <= group.FloorUsd ? "waiting-floor" : "waiting-nopace";
                    }
                }
                else
                {
                    // u above F on entry: either the initial highest-utility order (gap 0) or a
                    // late entrant (gap > 0). The gap decays exponentially: dR/dt = -v_F - gap/tau.
                    double dt = Math.Max(0.0, (_algo.Time - state.StartTime).TotalSeconds);
                    gap0 = u - frontierAtEntry;
                    gap = kappa > 0.0 ? gap0 * Math.Exp(-kappa * dt) : gap0;
                    remainingUsd = frontierUsd + gap;
                    depthUsd = Math.Max(0.0, u - remainingUsd);
                    catchUpRate = kappa * gap;
                    mode = "catch-up";
                }

                double rawDepthUsd = depthUsd;
                depthUsd = Math.Clamp(depthUsd, 0.0, rangeUsd);
                ratio = Math.Clamp(depthUsd / rangeUsd, 0.0, 1.0);
                depthUsd = ratio * rangeUsd;
                remainingUsd = u - depthUsd;
                if (ratio >= 1.0 - 1e-12)
                {
                    catchUpRate = 0.0;
                    if (mode == "catch-up") mode = "catch-up-clamped";
                    else if (mode == "active") mode = "active-clamped";
                }
                if (rawDepthUsd > rangeUsd + 1e-9)
                {
                    mode += "-capped";
                }
                if (!group.FloorLogged && frontierUsd <= group.FloorUsd + 1e-9 && group.PaceSet && state.StartTime == group.StartTime)
                {
                    group.FloorLogged = true;
                    LogFrontier("Floor", group,
                        $"elapsedSec={elapsed:0.0} frontierUsd={frontierUsd:0.00} at={option.Symbol.Value} {state.Direction} start={state.StartTime:HH:mm:ss}");
                }
            }

            state.LastRatio = ratio;
            state.LastRangeUsd = rangeUsd;
            state.LastDepthUsd = depthUsd;
            state.LastRemainingUsd = remainingUsd;
            state.LastFrontierUsd = frontierUsd;
            state.LastCatchUpUsdPerSec = catchUpRate;
            state.LastMode = mode;
            state.LastFrontierId = group.Id;
            state.LastFrontierStart = group.StartTime;
            state.LastF0Usd = group.F0Usd;
            state.LastPaceUsdPerSec = group.PaceUsdPerSec;
            state.LastFrontierTauSeconds = group.TauSeconds;
            state.LastRefUtilityUsd = group.ReferenceUtilityUsd;
            state.LastFloorUsd = group.FloorUsd;
            state.LastFrontierAtEntryUsd = frontierAtEntry;
            state.LastGapUsd = Math.Max(0.0, remainingUsd - frontierUsd);
            state.LastGap0Usd = u <= frontierAtEntry ? 0.0 : gap0;
            state.LastTauSeconds = _algo.Cfg.SweepCatchUpTauSeconds;
            state.LastActivationSec = activationElapsed;

            if (state.LastLoggedMode != mode)
            {
                state.LastLoggedMode = mode;
                _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepMode(): {option.Symbol.Value} {state.Direction} mode={mode} " +
                          $"start={state.StartTime:HH:mm:ss} frontierId={group.Id} frontierStart={group.StartTime:HH:mm:ss} " +
                          $"uUsd={u:0.00} rangeUsd={rangeUsd:0.00} depthUsd={depthUsd:0.00} remainingUsd={remainingUsd:0.00} ratio={ratio:0.000} " +
                          $"frontierUsd={frontierUsd:0.00} entryFUsd={frontierAtEntry:0.00} gapUsd={state.LastGapUsd:0.00} gap0Usd={state.LastGap0Usd:0.00} " +
                          $"catchUpUsdPerSec={catchUpRate:0.000} tauSec={state.LastTauSeconds:0.0} activationSec={activationElapsed:0.0} " +
                          $"f0Usd={group.F0Usd:0.00} paceUsdPerSec={group.PaceUsdPerSec:0.000000} sweepTauSec={group.TauSeconds:0.0} refUsd={group.ReferenceUtilityUsd:0.00} floorUsd={group.FloorUsd:0.00}");
            }
            return ratio;
        }

        /// <summary>
        /// Create or fetch the shared USD sweep frontier for an underlying/direction and register
        /// a newly anchored contract in it. Concurrency is guarded by the caller's lock(group) for
        /// observation; this method only creates/sets the initial same-StartTime batch membership.
        /// </summary>
        private static string FrontierState(SweepFrontierState group) =>
            $"id={group.Id} {group.Underlying.Value} direction={group.Direction} start={group.StartTime:HH:mm:ss} " +
            $"F0Usd={group.F0Usd:0.0000} floorUsd={group.FloorUsd:0.0000} paceUsdPerSec={group.PaceUsdPerSec:0.000000} sweepTauSec={group.TauSeconds:0.0} " +
            $"refUsd={group.ReferenceUtilityUsd:0.0000} paceSet={group.PaceSet}";

        private void LogFrontier(string evt, SweepFrontierState group, string extra = "")
        {
            _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepFrontier{evt}(): {FrontierState(group)}" +
                      (string.IsNullOrEmpty(extra) ? "" : $" {extra}"));
        }

        private static readonly TimeSpan ConditionCancelPreserveGrace = TimeSpan.FromMinutes(10);

        /// <summary>
        /// True while a condition-cancelled contract's sweep state is still valid for resumption.
        /// The state survives the off-market wait plus a grace window covering the next signal pass;
        /// a state from a previous session is never resumed.
        /// </summary>
        private bool IsSweepParked(SweepState state)
        {
            if (state == null || state.ConditionCanceledAt == default) return false;
            if (state.StartTime.Date != _algo.Time.Date) return false;
            double wait = Math.Max(0.0, _algo.Cfg.OptionCancelBandWaitSeconds);
            return (_algo.Time - state.ConditionCanceledAt) <= TimeSpan.FromSeconds(wait) + ConditionCancelPreserveGrace;
        }

        /// <summary>
        /// Marks the contract's sweep state as parked after a condition cancel. The ticket is gone,
        /// but the anchors, clock and frontier membership stay until the contract resumes quoting.
        /// </summary>
        internal void NoteConditionCancel(Symbol symbol, OrderDirection direction)
        {
            if (_sweeps.TryGetValue((symbol, direction), out SweepState state))
            {
                state.ConditionCanceledAt = _algo.Time;
                double elapsedSec = Math.Max(0.0, (_algo.Time - state.StartTime).TotalSeconds);
                _algo.Log($"{_algo.Time} RiskScenarioHandler.NoteConditionCancel(): {symbol.Value} {direction} sweep preserved " +
                          $"(started {state.StartTime:HH:mm:ss}, elapsedSec={elapsedSec:0.0}, frontierId={state.FrontierId}).");
            }
        }

        private SweepFrontierState GetOrRegisterFrontier(Symbol underlying, OrderDirection direction, SweepState state)
        {
            var key = (underlying, direction);
            SweepFrontierState candidate = null;
            SweepFrontierState group = _sweepFrontiers.GetOrAdd(key, _ => candidate = new SweepFrontierState
            {
                Id = Interlocked.Increment(ref _nextFrontierId),
                Underlying = underlying,
                Direction = direction,
                StartTime = state.StartTime,
                F0Usd = state.UtilityStart,
                FloorUsd = _algo.Cfg.SweepMinUtilityUsd,
                LastAccessTime = _algo.Time,
            });
            bool created = candidate != null && ReferenceEquals(group, candidate);
            if (created)
            {
                LogFrontier("Create", group,
                    $"by={state.Symbol.Value} uUsd={state.UtilityStart:0.00} duration={state.Duration} " +
                    $"liveTicket={LiveTicket(state.Symbol) != null}");
            }
            bool f0Raised = false;
            double oldF0 = 0;
            lock (group)
            {
                group.LastAccessTime = _algo.Time;
                // Members created on the same algorithm timestamp are part of the initial batch:
                // F(0) is the highest anchor utility among them. This is not a late entrant.
                if (state.StartTime == group.StartTime && state.UtilityStart > group.F0Usd)
                {
                    oldF0 = group.F0Usd;
                    group.F0Usd = state.UtilityStart;
                    f0Raised = true;
                }
            }
            if (f0Raised)
            {
                LogFrontier("Update", group,
                    $"oldF0Usd={oldF0:0.0000} newF0Usd={group.F0Usd:0.0000} by={state.Symbol.Value} {direction} start={state.StartTime:HH:mm:ss}");
            }
            return group;
        }

        /// <summary>
        /// Drop the shared frontier once no live option ticket remains for its underlying/direction,
        /// so the next batch starts with a fresh F(0) instead of inheriting an old depleted frontier.
        /// </summary>
        private void RemoveFrontierIfNoLiveSweeps(Symbol optionSymbol)
        {
            Symbol underlying = Underlying(optionSymbol);
            foreach (OrderDirection direction in new[] { OrderDirection.Buy, OrderDirection.Sell })
            {
                bool anyLive = _sweeps.Any(kv =>
                    kv.Key.Direction == direction
                    && Underlying(kv.Key.Symbol) == underlying
                    && (LiveTicket(kv.Key.Symbol) != null || IsSweepParked(kv.Value)));
                if (!anyLive)
                {
                    if (_sweepFrontiers.TryRemove((underlying, direction), out SweepFrontierState removed))
                    {
                        LogFrontier("Remove", removed,
                            $"reason=no-live-tickets trigger={optionSymbol.Value} liveOptionStates={_sweeps.Count(kv => kv.Key.Direction == direction && Underlying(kv.Key.Symbol) == underlying)}");
                    }
                }
            }
        }

        /// <summary>
        /// The sweep instance for this contract, created with its FROZEN anchors on first use. Called from
        /// the pricing path (the first price is computed before the ticket exists) and confirmed by
        /// NoteOptionTicket, so the clock starts at the first quote of the order that ends up submitted.
        /// </summary>
        private SweepState? GetOrCreateSweep(Option option, OrderDirection direction, decimal nearTouch, decimal surfacePrice)
        {
            var key = (option.Symbol, direction);
            if (_sweeps.TryGetValue(key, out SweepState existing))
            {
                // Re-entrant pricing pass: we are inside our own UtilityStart computation, so hand back
                // the state being built. Without this the recursion has no base case (NBIS backtest
                // 2026-11-11: "Stack overflow", container exit 139).
                if (existing.IsPricing)
                {
                    return existing;
                }

                // A sweep state is created by the PRICING path, which runs before any ticket exists and
                // also for contracts that never get an order. While this contract has no live order of its
                // own the clock must not run: it was re-used as-is, so a contract first priced an hour
                // before it was finally submitted started its sweep at ratio 1 and crossed the whole
                // spread on the first tick (NOW 270521C00180000, 12:33:24, entry 1.24 -> 1.91). Drop the
                // state instead: the anchors are stale too, so recreate them from the live touch below.
                if (LiveTicket(key.Symbol) != null)
                {
                    return existing;
                }
                if (IsSweepParked(existing))
                {
                    return existing;
                }
                _sweeps.TryRemove(key, out _);
                RemoveFrontierIfNoLiveSweeps(key.Symbol);
            }

            decimal startPrice = Favourable(direction, nearTouch, surfacePrice);
            double ivStart = Iv(startPrice, option);
            if (!double.IsFinite(ivStart) || ivStart <= 0)
            {
                LogSweepNullReason(option, direction, $"the start anchor {startPrice:0.0000} does not invert to an IV");
                return null;
            }

            // Round-trip check: the anchor IV has to price back to the anchor PRICE. Where vega is small
            // the inversion is not identifiable - a deep-ITM bid below intrinsic solved to IV ~ 0 and
            // priced ~0.9 away - and an IV-space walk from such a point is meaningless (the 20-minute
            // sweep moved that quote 4 cents). Skip the sweep and let the pricer quote the model instead.
            decimal roundTrip = Npv(ivStart, option);
            decimal tolerance = Math.Max(2 * _algo.TickSize(option.Symbol), startPrice * 0.01m);
            if (roundTrip <= 0 || Math.Abs(roundTrip - startPrice) > tolerance)
            {
                LogSweepNullReason(option, direction, $"IV not identifiable at the anchor (anchor={startPrice:0.0000}, iv={ivStart:0.000} prices {roundTrip:0.0000}, tolerance={tolerance:0.0000}) - not swept, quoting the model");
                return null;
            }

            Equity equity = _algo.ToEquity(Underlying(option.Symbol));

            // The clock belongs to THIS contract and starts now: it is armed by the first quote that is
            // actually priced for a submitted order. Inheriting the oldest live sibling's clock meant a
            // contract joining a group late started its sweep part-way through - at the extreme, on the
            // schedule's last tick, so its very first quote was the full-cross target.
            DateTime startTime = _algo.Time;

            SweepState state = new()
            {
                Symbol = option.Symbol,
                Direction = direction,
                StartTime = startTime,
                Duration = ResolveSweepDuration(equity, direction),
                IvStart = ivStart,
                PriceStart = startPrice,
            };

            // Publish BEFORE pricing. UtilityStart is a full utility and its risk-scenario term prices
            // this very sweep; computing it inline (before the state existed) meant the nested call
            // found nothing, created another sweep, and recursed until the stack was gone.
            state.IsPricing = true;
            _sweeps[key] = state;
            try
            {
                state.UtilityStart = _algo.UtilityAt(option, direction, startPrice);
            }
            finally
            {
                state.IsPricing = false;
            }
            SweepFrontierState frontier = GetOrRegisterFrontier(Underlying(option.Symbol), direction, state);
            state.FrontierId = frontier.Id;
            string membership;
            double frontierAgeSec;
            bool frontierAtFloor;
            string frontierInfo;
            lock (frontier)
            {
                membership = startTime == frontier.StartTime ? "initial-batch" : "late-entrant";
                frontierAgeSec = Math.Max(0.0, (startTime - frontier.StartTime).TotalSeconds);
                double frontierAtEntry = FrontierUsdAt(option.Symbol, frontier, frontierAgeSec);
                frontierAtFloor = frontierAtEntry <= frontier.FloorUsd + 1e-9;
                frontierInfo = $"frontierId={frontier.Id} frontierStart={frontier.StartTime:HH:mm:ss} frontierAgeSec={frontierAgeSec:0.0} " +
                               $"frontierF0Usd={frontier.F0Usd:0.0000} frontierFloorUsd={frontier.FloorUsd:0.0000} " +
                               $"frontierPaceUsdPerSec={frontier.PaceUsdPerSec:0.000000} frontierTauSec={frontier.TauSeconds:0.0} frontierRefUsd={frontier.ReferenceUtilityUsd:0.0000} " +
                               $"frontierPaceSet={frontier.PaceSet} frontierAtEntryUsd={frontierAtEntry:0.0000} frontierAtFloor={frontierAtFloor} membership={membership}";
            }

            _algo.Log($"{_algo.Time} RiskScenarioHandler.GetOrCreateSweep(): {option.Symbol.Value} {direction} startIv={ivStart:0.000} startPrice={startPrice:0.0000} surface={surfacePrice:0.0000} nearTouch={nearTouch:0.0000} utilityStartUsd={state.UtilityStart:0.00} duration={state.Duration} profile={SweepProfileFor(option.Symbol)} {frontierInfo}.");
            if (membership == "late-entrant" && frontierAtFloor && state.UtilityStart > frontier.FloorUsd)
            {
                _algo.Log($"{_algo.Time} RiskScenarioHandler.SweepFrontierStale(): {option.Symbol.Value} {direction} joins frontierId={frontier.Id} start={frontier.StartTime:HH:mm:ss} atFloor=true " +
                          $"F0Usd={frontier.F0Usd:0.00} floorUsd={frontier.FloorUsd:0.00} uUsd={state.UtilityStart:0.00} tauSec={_algo.Cfg.SweepCatchUpTauSeconds:0.0} — draining a stale frontier will trigger catch-up.");
            }
            return state;
        }

        /// <summary>Ends this contract's sweep clock - called when its ticket reaches a terminal state.</summary>
        internal void ClearSweep(Symbol symbol)
        {
            foreach (var key in _sweeps.Keys.Where(k => k.Symbol == symbol).ToList())
            {
                if (_sweeps.TryRemove(key, out SweepState removed))
                {
                    double ageSec = Math.Max(0.0, (_algo.Time - removed.StartTime).TotalSeconds);
                    _algo.Log($"{_algo.Time} RiskScenarioHandler.ClearSweep(): {key.Symbol.Value} {key.Direction} sweep clock removed (started {removed.StartTime:HH:mm:ss}, ageSec={ageSec:0.0}, frontierId={removed.FrontierId}).");
                }
            }
            foreach (var key in _vegaByBar.Keys.Where(k => k.Item1 == symbol).ToList())
            {
                _vegaByBar.TryRemove(key, out _);
            }
            RemoveFrontierIfNoLiveSweeps(symbol);
        }

        private static decimal Favourable(OrderDirection direction, decimal a, decimal b) =>
            direction == OrderDirection.Buy ? Math.Min(a, b) : Math.Max(a, b);

        private static decimal NearTouch(Option option, OrderDirection direction) =>
            direction == OrderDirection.Buy ? option.BidPrice : option.AskPrice;

        private static decimal FarTouch(Option option, OrderDirection direction) =>
            direction == OrderDirection.Buy ? option.AskPrice : option.BidPrice;

        /// <summary>Price implied by the current SSVI mid surface for this contract.</summary>
        private decimal? SurfacePrice(Option option)
        {
            double modelIv = _algo.MidIVSsviExecution(option.Symbol);
            if (!(modelIv > 0) || !double.IsFinite(modelIv)) return null;
            decimal price = Npv(modelIv, option);
            return price > 0 ? price : (decimal?)null;
        }

        private decimal Npv(double iv, Option option)
        {
            double price = OptionContractWrap.E(_algo, option, _algo.Time.Date).NPV(iv, _algo.MidPrice(Underlying(option.Symbol)));
            if (!double.IsFinite(price) || price <= 0 || price > (double)decimal.MaxValue / 100) return 0;
            return (decimal)price;
        }

        private double Iv(decimal price, Option option) =>
            OptionContractWrap.E(_algo, option, _algo.Time.Date).IV(price, _algo.MidPrice(Underlying(option.Symbol)), OptionContractWrap.Accuracy);

        /// <summary>Vega for this contract on this bar - one pricer call per bar, reused by every quote.</summary>
        private double VegaForBar(Symbol symbol)
        {
            var key = (symbol, _algo.Time.Date.AddHours(_algo.Time.Hour).AddMinutes(_algo.Time.Minute));
            if (_vegaByBar.TryGetValue(key, out double cached)) return cached;

            double vega = 0;
            try
            {
                if (_algo.Securities.TryGetValue(symbol, out var security) && security is Option option)
                {
                    vega = OptionContractWrap.E(_algo, option, _algo.Time.Date).Vega(_algo.MidIVSsviExecution(symbol));
                }
            }
            catch (Exception error)
            {
                _algo.Log($"{_algo.Time} RiskScenarioHandler.VegaForBar(): vega failed for {symbol.Value} ({error.GetType().Name}: {error.Message}) - the sweep ratio falls back to 0.");
            }
            if (!double.IsFinite(vega) || vega < 0) vega = 0;

            if (_vegaByBar.Count > 50_000) _vegaByBar.Clear();
            _vegaByBar[key] = vega;
            return vega;
        }

        private OrderTicket? LiveTicket(Symbol symbol) =>
            _algo.orderTickets.TryGetValue(symbol, out List<OrderTicket> tickets)
                ? tickets.LastOrDefault(t => t != null && !_algo.orderFilledCanceledInvalid.Contains(t.Status))
                : null;

        internal void ClearScenarios(Equity equity)
        {
            if (PfRiskScenarios.Remove(equity))
            {
                BestScenario.Remove(equity);
                BestOrder.Remove(equity);
                TradableOptions.Remove(equity);
                _lastSweepRefresh.Remove(equity);
            }

            // Sweep clocks are NOT scenario state any more: they belong to the order tickets and are
            // removed by ClearSweep when a ticket reaches a terminal state, so an equity hedge fill can
            // no longer wipe an option sweep.
            foreach (var key in ScenarioEntryIVs.Keys.Where(o => o.Item1.Underlying == equity).ToList()) ScenarioEntryIVs.Remove(key);
            foreach (var key in ScenarioUtilities.Keys.Where(o => o.Item1.Underlying == equity).ToList()) ScenarioUtilities.Remove(key);
        }

        /// <summary>
        /// Reprices live option tickets whose limit sits more passively than the current sweep curve
        /// price by more than two ticks. This mutates order tickets: each lagging ticket goes through
        /// UpdateLimitPrice, the same quote-driven reprice path, so it gets the current sweep curve,
        /// BBO/tick handling, quantity update and AlreadyPricedThisSlice guard.
        ///
        /// The old gate only scheduled RunSignals, which could never reprice a live ticket because
        /// HandleDesiredOrders skips symbols that already have one. The scan still looks at every
        /// LiveOptionTicket (not BestOrder, which was often a different contract or direction) and is
        /// throttled to one pass per equity per minute; Materialized so a Cancel inside the reprice
        /// cannot change the enumeration.
        /// </summary>
        public void RepriceLaggingSweepOrders(Equity equity)
        {
            if (equity == null) return;
            if (_lastSweepRefresh.TryGetValue(equity, out DateTime lastRefresh) && _algo.Time - lastRefresh < SweepRefreshPeriod) return;

            foreach ((Option option, OrderTicket ticket) in LiveOptionTickets(equity).ToList())
            {
                OrderDirection direction = Num2Direction(ticket.Quantity);
                decimal? sweepPrice = SweepPriceNow(option, direction);
                if (sweepPrice == null) continue;

                decimal limitPrice = ticket.Get(OrderField.LimitPrice);
                if (limitPrice <= 0) continue;

                // Positive = the ticket sits more passively than the sweep curve says it should right now.
                // Compared in PRICE space against the CURRENT sweep price, not against the end target:
                // the target carries no time component, so comparing to it flagged every fresh quote as
                // "lagging" (lag=0.099 at ratio 0.004 in the run that prompted this).
                decimal lag = direction == OrderDirection.Buy
                    ? (decimal)sweepPrice - limitPrice
                    : limitPrice - (decimal)sweepPrice;
                decimal tolerance = 2 * _algo.TickSize(option.Symbol);
                if (lag <= tolerance) continue;

                _lastSweepRefresh[equity] = _algo.Time;
                double ratio = _sweeps.TryGetValue((option.Symbol, direction), out SweepState state) ? state.LastRatio : 0;
                _algo.Log($"{_algo.Time} RiskScenarioHandler.RepriceLaggingSweepOrders(): lagging. Symbol={option.Symbol.Value}, direction={direction}, ticketLimit={limitPrice}, sweepPrice={(decimal)sweepPrice:0.0000}, lag={lag:0.0000}, tolerance={tolerance}, sweepRatio={ratio:0.000}, bid={option.BidPrice}, ask={option.AskPrice}");
                _algo.UpdateLimitPrice(option);
            }
        }

        /// <summary>
        /// Open (non-terminal) option tickets of the given equity, latest per contract.
        /// </summary>
        private IEnumerable<(Option Option, OrderTicket Ticket)> LiveOptionTickets(Equity equity)
        {
            foreach (var kvp in _algo.orderTickets)
            {
                if (kvp.Key.SecurityType != SecurityType.Option || kvp.Key.Underlying != equity.Symbol) continue;
                if (!_algo.Securities.TryGetValue(kvp.Key, out var security) || security is not Option option) continue;

                OrderTicket ticket = kvp.Value.LastOrDefault(t => t != null && !_algo.orderFilledCanceledInvalid.Contains(t.Status));
                if (ticket == null) continue;

                yield return (option, ticket);
            }
        }
        /// <summary>
        /// Scenario holdings arrive as contract STRINGS. Resolve through the session chain
        /// (<see cref="Foundations.ResolveOptionContract"/>) and require an actual subscription:
        /// indexing Securities with a string goes through Symbol's implicit conversion, which parses
        /// the text as a SecurityIdentifier and both logs an error and can throw for every contract
        /// this run does not carry (the chain is only subscribed on need-to-know).
        /// </summary>
        private Option SubscribedOption(Equity equity, string contract)
        {
            if (string.IsNullOrEmpty(contract))
            {
                return null;
            }
            Symbol symbol = _algo.ResolveOptionContract(equity.Symbol, contract);
            if (symbol == null)
            {
                return null;
            }
            return _algo.Securities.TryGetValue(symbol, out Security security) ? security as Option : null;
        }

        private static IO.HoldingPb GetOptionHolding(Equity underlying, PfRiskScenarioPb pfRiskScenario)
        {
            return pfRiskScenario.HoldingsHedge.FirstOrDefault(h => h.Key != underlying.Symbol.Value).Value;
        }
        private static double GetOptionQuantity(Equity underlying, MapField<string, IO.HoldingPb> holdings)
        {
            // Example logic: Sum all the values in the holdings
            return holdings.FirstOrDefault(h => h.Key == underlying.Symbol.Value).Value.Quantity;
        }

        private static IO.HoldingPb? GetOptionHolding(Equity underlying, MapField<string, IO.HoldingPb> holdings)
        {
            // Example logic: Sum all the values in the holdings
            return holdings.FirstOrDefault(h => h.Key != underlying.Symbol.Value).Value;
        }

        private void SetSweepDuration(Equity equity)
        {
            SweepDuration[equity] = _schedules[equity].Where(s => _algo.Time.Date + s.Start <= _algo.Time && _algo.Time <= _algo.Time.Date + s.End).FirstOrDefault()?.Duration ?? TimeSpan.FromSeconds(1);
        }

        private void SetSweepSchedules(Equity equity, OrderDirection direction)
        {
            Symbol underlying = equity.Symbol;
            _schedules[equity] = new();
            DateTime nextReleaseDate = _algo.NextReleaseDate(underlying).Date;
            DateTime prevReleaseDate = _algo.PreviouReleaseDate(underlying).Date;

            List<SweepScheduleCfg> cfgSchedules = _algo.Cfg.SweepSchedules.TryGetValue(underlying, out cfgSchedules) ? cfgSchedules : _algo.Cfg.SweepSchedules[CfgDefault];
            _schedules[equity] = cfgSchedules.Select((s) => new SweepSchedule(s)).ToList();
        }



        private void SetScenarioFillIVs(Equity equity)
        {
            PfRiskScenarios[equity].DoForEach(x =>
                {
                    var optionHolding = GetOptionHolding(equity, x);
                    var option = SubscribedOption(equity, optionHolding.Symbol);
                    if (option == null)
                    {
                        return;   // not carried yet: filled in by the rebuild that follows the subscription sync
                    }
                    ScenarioEntryIVs[Tuple.Create(option, Num2Direction(optionHolding.Quantity))] = x.IvEnter[optionHolding.Symbol];
                    ScenarioUtilities[Tuple.Create(option, Num2Direction(optionHolding.Quantity))] = x.Score;
                }
            );
        }


        private void SetBestScenario(Equity equity)
        {
            BestScenario[equity] = PfRiskScenarios[equity]
                .OrderByDescending(x => x.Score)
                .FirstOrDefault();
            
            IO.HoldingPb h = GetOptionHolding(equity, BestScenario[equity]);
            Option option = SubscribedOption(equity, h.Symbol);
            if (option == null)
            {
                // No stale best order: the sweep must not keep working a contract the scenario no longer names.
                BestOrder.Remove(equity);
                _algo.Log($"{_algo.Time} SetBestScenario(): {equity.Symbol.Value} best hedge {h.Symbol} is not " +
                          "subscribed yet — no best order until the next rebuild.");
                return;
            }
            OrderDirection direction = Num2Direction(h.Quantity);

            BestOrder[equity] = Tuple.Create(option, direction);
            _algo.Log($"{_algo.Time} RiskScenarioHandler.SetBestScenario(): BestOrder={option.Symbol.Value}, Direction={direction}");
        }


        /// <summary>
        /// Utility of this contract at its CURRENT sweep quote - the offered-quote utility the frontier
        /// logic is defined on. Consumed by UtilityOrderBase.GetUtilityRiskScenario, so utility-based
        /// pricing stays in the path; it is not a linear approximation any more.
        /// </summary>
        public double? GetEquiUtility(Option option, OrderDirection direction)
        {
            decimal? sweepPrice = SweepPriceNow(option, direction);
            if (sweepPrice == null || sweepPrice <= 0) return null;
            return _algo.UtilityAt(option, direction, (decimal)sweepPrice);
        }




        /// <summary>
        /// The active schedule's Duration for this equity AND direction, resolved on demand.
        /// SweepDuration is only filled by SetScenarios (once per refetch, direction-blind), so a sweep
        /// that starts before the first scenario response - or after a fill cleared them - would
        /// otherwise have no duration at all and freeze at the touch.
        /// </summary>
        private TimeSpan ResolveSweepDuration(Equity equity, OrderDirection direction)
        {
            if (equity != null && _schedules.TryGetValue(equity, out List<SweepSchedule> schedules))
            {
                HashSet<MarketRegime> regimes = _algo.ActiveRegimes.TryGetValue(equity, out var activeRegimes) ? activeRegimes : null;
                SweepSchedule active = schedules
                    .Where(s => s.Direction == direction)
                    .Where(s => regimes != null && regimes.Contains(s.MarketRegime))
                    .FirstOrDefault(s => _algo.Time.Date + s.Start <= _algo.Time && _algo.Time <= _algo.Time.Date + s.End);
                if (active != null && active.Duration > TimeSpan.Zero)
                {
                    return active.Duration;
                }
            }

            return SweepDuration.TryGetValue(equity, out TimeSpan configured) ? configured : TimeSpan.Zero;
        }

        /// <summary>
        /// One line per contract per minute naming why no sweep IV could be produced. The old code
        /// logged "iv=" with nothing after it, so "not scheduled", "no scenario entry" and "no quote
        /// to invert" were indistinguishable from the log.
        /// </summary>
        private void LogSweepNullReason(Option option, OrderDirection direction, string reason)
        {
            var key = (option.Symbol, direction);
            if (_lastSweepNullReasonLog.TryGetValue(key, out DateTime last) && _algo.Time - last < SweepLogThrottle)
            {
                return;
            }
            if (_lastSweepNullReasonLog.Count > 5000)
            {
                _lastSweepNullReasonLog.Clear();
            }
            _lastSweepNullReasonLog[key] = _algo.Time;
            _algo.Log($"{_algo.Time} RiskScenarioHandler.GetEquiUtilityIV(): sweep source for {option.Symbol.Value} {direction} — {reason}.");
        }




        /// <summary>
        /// Confirms the sweep instance for a freshly stored ticket. The instance is normally created by
        /// the pricing call that precedes the submit (GetOrCreateSweep), which is what freezes the
        /// anchors; this only creates it if no price was computed first, and never restarts a clock.
        /// </summary>
        internal void NoteOptionTicket(OrderTicket ticket)
        {
            if (ticket?.Symbol.SecurityType != SecurityType.Option) return;

            Option option = _algo.Securities.TryGetValue(ticket.Symbol, out var security) ? security as Option : null;
            if (option == null) return;

            OrderDirection direction = Num2Direction(ticket.Quantity);
            if (_sweeps.TryGetValue((ticket.Symbol, direction), out SweepState existing))
            {
                if (existing.ConditionCanceledAt != default)
                {
                    double elapsedSec = Math.Max(0.0, (_algo.Time - existing.StartTime).TotalSeconds);
                    existing.ConditionCanceledAt = default;
                    _algo.Log($"{_algo.Time} RiskScenarioHandler.NoteOptionTicket(): {ticket.Symbol.Value} {direction} sweep resumed after condition cancel " +
                              $"(started {existing.StartTime:HH:mm:ss}, elapsedSec={elapsedSec:0.0}, frontierId={existing.FrontierId}).");
                }
                return;
            }

            decimal nearTouch = NearTouch(option, direction);
            decimal? surfacePrice = SurfacePrice(option);
            if (nearTouch <= 0 || surfacePrice == null) return;

            GetOrCreateSweep(option, direction, nearTouch, surfacePrice.Value);
        }
    }
}
