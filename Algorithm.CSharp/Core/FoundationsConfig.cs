using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Orders;
using System;
using System.Collections.Generic;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Shape of the delta-hedge trigger band, selected per underlying through the
    /// <c>HedgeBandMode</c> map (JSON: "intercept" / "gamma"). The band is only the WHEN;
    /// the hedge always sizes straight back to delta 0.
    /// </summary>
    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum HedgeBandShape
    {
        /// <summary>Band = intercept + |gammaFactor × Γ|.</summary>
        Intercept,
        /// <summary>Band = |SΓ|·σ·√(h/390min): the expected delta drift over HedgeBandHorizonMinutes.</summary>
        Gamma
    }

    public class FoundationsConfig : AlgoConfig
    {
        public DateTime StartDate { get; set; }
        public DateTime EndDate { get; set; }
        public HashSet<string> Ticker { get; set; }
        public HashSet<string> LiquidateTicker { get; set; }
        public Dictionary<string, bool> SkipRunSignals { get; set; }

        /// <summary>
        /// Force the off-thread signal runner in a backtest. Off by default: a backtest applies the
        /// batch on a later slice, so order timing shifts and the run is no longer deterministic.
        /// Live always runs async regardless of this flag.
        /// </summary>
        public bool SignalsAsync { get; set; } = false;
        public bool ExecuteManualOrderInstructions { get; set; }
        public Dictionary<string, decimal> BacktestingHoldings { get; set; }
        public int VolatilityPeriodDays { get; set; }

        /// <summary>
        /// How many target portfolios per underlying are asked for (sent as the proto
        /// <c>NPortfolios</c> field) and kept after a response: the best by objective
        /// (maxObjective), the rest dropped. Live-tunable over the config channel.
        /// </summary>
        public int MaxTargetPortfolios { get; set; } = 10;
        /// <summary>
        /// Objective floor for a received target portfolio: a book is kept only when
        /// <c>Objective &gt; MinTargetPortfolioObjective</c> (strictly). Applied on both response
        /// paths — theta-capture near-optimal alternatives and the earnings/vega candidate stream.
        /// 0 keeps the historical behaviour: only strictly positive-objective books are kept.
        /// Live-tunable over the config channel.
        /// </summary>
        public double MinTargetPortfolioObjective { get; set; } = 0.0;
        /// <summary>
        /// Minimum days to expiration for CLOSING a position on the target-holdings path (post-release
        /// buy-backs and sells). -1 disables the gate entirely. Per underlying, "_" is the default:
        /// { "_": 7, "AMAT": -1 }. Was hardcoded to 7 in UtilityOrderEarnings.GetUtilityTargetHoldings.
        /// </summary>
        /// <summary>
        /// Initial-margin budget for the theta-capture profile, USD. Per underlying, "_" is the default. 
        /// </summary>
        public Dictionary<string, double> ThetaMarginBudget { get; set; } = new Dictionary<string, double> { { "_", 2000.0 } };
        /// <summary>
        /// Gross option-lot budget sent to the theta-capture solver. Theta is a post-earnings book
        /// and does not use the earnings RequestContracts schedule (whose windows are anchored to
        /// the next release); this is its own size lever. Per-underlying overrides can be added
        /// later if needed.
        /// </summary>
        public int ThetaTargetContracts { get; set; } = 10;
        /// <summary>
        /// Theta profile: Mind returns every near-optimal portfolio whose objective is at least
        /// this fraction of the best portfolio objective (sent as
        /// <c>RequestTargetPortfoliosPb.PortfolioObjectiveFrac</c>). 0 keeps the old
        /// single-best-book behaviour on old servers; 0.99 keeps the near-optimal pool.
        /// </summary>
        public double ThetaPortfolioObjectiveFrac { get; set; } = 0.99;
        /// <summary>
        /// Theta profile: the daily rebalance time, "HH:MM" on the ET clock, sent as
        /// <c>RequestTargetPortfoliosPb.ThetaRebalanceTime</c>. One time sets both t_sod and t_eod
        /// (one rebalance per day; the hold is one full session). Empty = the server's config
        /// default (THETA_T_SOD / THETA_T_EOD).
        /// </summary>
        public string ThetaRebalanceTime { get; set; } = "";
        public Dictionary<string, int> MinDteClosePosition { get; set; }
        public Dictionary<string, DiscountParams> DiscountParams { get; set; }
        public decimal RiskLimitEODDelta100BpUSDTotalLong { get; set; }
        public decimal RiskLimitEODDelta100BpUSDTotalShort { get; set; }
        public Dictionary<string, decimal> TotalDeltaHedgeThresholdIntercept { get; set; }
        public Dictionary<string, decimal> TotalDeltaHedgeThresholdGammaFactor { get; set; }
        public bool LogOrderUpdates { get; set; }
        public Dictionary<string, bool> GammaScalpingEnabled { get; set; }
        public Dictionary<string, decimal> TrailingHedgePct { get; set; }
        public Dictionary<string, decimal> MaxOptionOrderQuantity { get; set; }
        public Dictionary<string, decimal> TargetMaxEquityPositionUSD { get; set; }
        public int MinSubmitRequestsUnprocessedBlockingSubmit { get; set; }
        public int MinCancelRequestsUnprocessedBlockingSubmit { get; set; }
        // Pegged Orders not in use because IB limits number of simultaneous pegged orders.
        //public decimal PeggedToStockDeltaRangeOffsetFactor { get => 0.05; set; } -> 0.05
        //public decimal MinimumIVOffsetBeforeUpdatingPeggedOptionOrder { get; set; }  -> 0.003
        public Dictionary<string, int> HedgingMode { get; set; }
        public decimal EquityShortingRate { get; set; }
        public decimal DiscountRateMarket { get; set; }
        public Dictionary<string, double> MinUtility { get; set; }
        public Dictionary<string, Dictionary<string, List<double>>> DeltaAdjustmentParameters { get; set; }
        public int LimitOrderUpdateBeforeMarketOrderConversion { get; set; }
        public decimal MaxSpreadForMarketOrderHedging { get; set; }
        public Dictionary<string, List<SweepScheduleCfg>> SweepSchedules { get; set; }
        public Dictionary<string, List<HedgeScheduleCfg>> HedgeSchedules { get; set; }
        public Dictionary<string, int> PrepareEarningsPeriodDays { get; set; }
        public bool BacktestNearRealtimePacingEnabled { get; set; }
        public Dictionary<string, double> MaxDelta100BpUSDSignalQuantity { get; set; }
        public Dictionary<string, bool> PricerOverridePricesWithPresumedIvFillDefensively { get; set; }
        public Dictionary<string, Dictionary<string, string>> TimeRangeReduceAbsDeltaPosition { get; set; }
        public Dictionary<string, string> EarningsUtilityTargetHoldingsAfterReleaseStartTimeBuy { get; set; }
        public Dictionary<string, string> EarningsUtilityTargetHoldingsAfterReleaseStartTimeSell { get; set; }
        public double BufferIntraSpreadRatioSpreadThreshold {  get; set; }
        public int BufferIntraSpreadWaitingPeriodSeconds {  get; set; }
        public bool BufferIntraSpreadQuotes {  get; set; }
        public int RequestContractsSchedulesBacktestNMaximum { get; set; }
        public Dictionary<string, List<RequestContractsScheduleCfg>> RequestContractsSchedules { get; set; }
        public int MinutesBeforeMarketCloseHedgeDeltaFlat { get; set; }

        public int MinutesAfterOpenMMWindowStarts { get; set; }
        public int MinutesBeforeCloseMMWindowEnds { get; set; }
        public int MinutesBeforeCloseHedgeToAcrossDs { get; set; }
        public int MinutesBeforeCloseIsPreEarningsReleaseEOD { get; set; }
        /// <summary>
        /// DELTA BASIS for equity hedging: 0-FwdRealizedVolatility, 1-HistoricalVolatility,
        /// 2-ImpliedVolatility, 3-ImpliedVolatilitySSVI, 4-MvDelta (sticky + skew, what the hedge
        /// targets). Per underlying, "_" is the default. This key used to be read as the PRICING mode
        /// as well (Passive/Mid/Aggressive), so the two meanings collided on the same numbers - pricing
        /// now lives in <see cref="EquityHedgePricingMode"/>.
        /// </summary>
        public Dictionary<string, int> EquityHedgeMode { get; set; }

        /// <summary>
        /// PRICING for equity hedges: 0-Agressive (touch, pay the spread), 1-MidPrice, 2-Passive (one
        /// tick inside, earn the spread), 3-MicroPrice (size-weighted mid; starts there and only ever
        /// ratchets toward the touch as the quote updates, never more passive), 4-FillRace (GBT model
        /// scores each passive spread level; crosses the touch only if no passive level beats it).
        /// Per underlying, "_" is the default.
        /// </summary>
        public Dictionary<string, int> EquityHedgePricingMode { get; set; }

        /// <summary>
        /// Directory holding the exported FillRace model artifact (artifact.json + *_trees.json +
        /// *_meta.json). Used only by EquityHedgePricingMode 4; when empty the algorithm falls back
        /// to the FILL_RACE_MODEL_DIR environment variable and then to MicroPrice.
        /// </summary>
        public string EquityHedgeFillRaceModelDir { get; set; } = "";

        /// <summary>
        /// Theta-capture fill cap, as a FRACTION OF THE QUOTED SPREAD: how far past the solver's
        /// presumed fill price a theta quote may walk. 0 = hard limit at the solver IV; 0.5 = the
        /// presumed fill (e.g. mid) may be relaxed to the touch. The sweep curve, its target and
        /// its ratio are unchanged — they are clamped by this. Only applied when the side being
        /// filled is the side of the target holding (the response IV is the solver's target side).
        /// </summary>
        public double ThetaFillIvTolerance { get; set; } = 0.5;

        /// <summary>
        /// Sweep utility frontier floor, USD per contract. The shared frontier F(t) starts at the
        /// highest anchor utility in the batch and declines at the scheduled USD pace, but never
        /// below this floor. Orders whose Mind marginal utility is below the floor never sweep; a
        /// target-required order still rests at its anchor. Negative or zero disables sweeps for
        /// negative-utility legs.
        /// </summary>
        public double SweepMinUtilityUsd { get; set; } = 0.0;

        /// <summary>
        /// Proportional catch-up time constant for the sweep USD frontier, in seconds. An order
        /// whose remaining marginal utility is above F(t) — a late entrant or a contract that fell
        /// behind — consumes extra utility at rate (remaining − F) / tau. Default 10 s: a USD 1
        /// gap starts at USD 1 per 10 s = 1 cent/share per 10 s per contract.
        /// </summary>
        public double SweepCatchUpTauSeconds { get; set; } = 10.0;

        /// <summary>
        /// Sweep frontier profile: "linear" (constant USD pace — range / Duration — the historical
        /// walk) or "exp" (exponential front: speed starts near ln(1/rho) x the linear pace and
        /// relaxes with tau = Duration / ln(1/rho), covering (1-rho) of the walk range by the
        /// schedule Duration, over a small linear tail so the frontier never freezes). Per
        /// underlying, "_" is the default.
        /// </summary>
        public Dictionary<string, string> SweepProfile { get; set; }

        /// <summary>
        /// Fraction rho for SweepProfile="exp": tau = Duration / ln(1/rho). 0.05 walks 95% of the
        /// reference range by the scheduled Duration. Clamped to [0.001, 0.5]; ignored by linear.
        /// </summary>
        public double SweepProfileRho { get; set; } = 0.05;

        /// <summary>
        /// Tail speed for SweepProfile="exp", as a fraction of the linear pace. The frontier keeps
        /// drifting at this pace after the exponential front relaxes, so late batch legs still
        /// complete. Clamped to [0.005, 1.0].
        /// </summary>
        public double SweepProfileTailRate { get; set; } = 0.1;

        /// <summary>Band shape for equity delta hedging: "intercept" (intercept + |Gamma| factor, the
        /// historical rule) or "gamma" (width = expected delta drift over the rehedge horizon). Per
        /// underlying, "_" is the default; the gamma mode needs the three knobs below.
        /// </summary>
        /// <summary>Per-slice price-update dedupe: an equity quote tick reprices every option ticket of
        /// that underlying, and several ticks share one slice. One repricing per contract per slice is
        /// enough (quotes do not change within a slice) and removes most of the backtest's cost.</summary>
        public bool PriceUpdateOncePerSlice { get; set; } = true;

        /// <summary>Subscribe the equity at Tick while option contracts stay on the second. The
        /// equity's quote ticks are filtered to BBO changes (EquityQuoteChangeFilter) and only the
        /// equity hedge ticket is repriced on that path; option repricing stays on option quote
        /// bars. Requires tick tables in the cheap feed for the backtest sessions.</summary>
        public bool EquityTickResolution { get; set; }

        /// <summary>Equity on Tick: minimum relative mid move (fraction of spot; 0.0005 = 5 bps) before
        /// an accepted quote tick reruns the hedge delta pass (delta-band check + equity hedge
        /// repricing). Smaller BBO bounces are ignored for hedging; 0 restores every-tick evaluation.
        /// </summary>
        public double EquityTickHedgeMinSpotMove { get; set; } = 0.0005;

        /// <summary>Emit PERF lines with section timings and call counters. Diagnostic only.</summary>
        public bool PerfProfile { get; set; }

        /// <summary>
        /// Bracket the IV bisection around the surface vol instead of [1e-4, 5.0]. OFF by default: a
        /// bracket that does not contain the root used to return its edge silently (a 0.25-vol price
        /// solved in [0.05, 0.10] came back as 0.10). The solver now detects that and re-solves wide, so
        /// enabling this is safe — but it is a speed knob, not a correctness one, and it stays opt-in.
        /// </summary>
        public bool IvBracketFromSurface { get; set; }

        /// <summary>Half-width of that bracket, as a fraction of the surface vol (0.5 = [0.5σ, 1.5σ]).</summary>
        public double IvBracketFraction { get; set; } = 0.5;

        /// <summary>
        /// How bid/ask IVs are resolved: "invert" (price -> IV, the attribution-grade exact path) or
        /// "vega" (σ_surface ∓ halfspread/vega, one greek instead of a solve). Intended for backtests.
        /// </summary>
        public Dictionary<string, string> BidAskIvMode { get; set; }

        /// <summary>Only slices at or above this body time are logged when PerfProfile is on. A line per
        /// slice is itself expensive (73k lines on one AMAT backtest, and the OTel log queue saturated).</summary>
        public double PerfProfileMinMs { get; set; } = 25.0;

        /// <summary>
        /// Greeks a GREEKS batch request asks for: "delta,gamma,theta,vega" (default) or "all". Every
        /// entry is a separate finite-difference solve on the pricer, so this is the main lever on pricer
        /// CPU. Greeks left out return NaN and fall back to the single-greek call where a caller needs them.
        /// </summary>
        public string PricerGreekMask { get; set; } = "delta,gamma,theta,vega";

        /// <summary>
        /// Sweep pricing: "npv" (exact, two FD solves per curve) or "vega" (vega-linear walk, one
        /// frozen greek per curve, no confirmation). Per underlying, "_" is the default.
        /// </summary>
        public Dictionary<string, string> SweepPriceMode { get; set; }

        /// <summary>
        /// Order placement strategy per underlying: "sweep" (production price pipeline) or "test"
        /// (fixed fraction of the spread, no surface/sweep/buffer/IV). Forked once in GetQuote.
        /// </summary>
        public Dictionary<string, string> OrderPlacement { get; set; }

        /// <summary>Test placement: buy price = bid + this fraction of the spread (0.6 = mid + 0.1·spread).</summary>
        public double TestPlacementBuySpreadFraction { get; set; } = 0.5;

        /// <summary>Test placement: sell price = bid + this fraction of the spread (0.4 = mid − 0.1·spread).</summary>
        public double TestPlacementSellSpreadFraction { get; set; } = 0.5;

        /// <summary>Fill model for options in backtests: "theta-test", or "probabilistic".</summary>
        public string FillModelMode { get; set; } = "theta-test";

        /// <summary>Mean fill delay in seconds for the "theta-test" fill model (memoryless, per quote).</summary>
        public double FillDelaySeconds { get; set; } = 30.0;

        /// <summary>Exponent on the crossed-spread fraction in the theta-test fill hazard (1 = linear).</summary>
        public double FillSpreadExponent { get; set; } = 1.0;

        /// <summary>
        /// Snapshot the full greek set for PnL attribution. False (default) keeps GreekPlus.Snap to the
        /// batch mask (delta/gamma/theta/vega) and the higher-order attribution terms read zero.
        /// </summary>
        public bool PnLExplainGreeks { get; set; }

        /// <summary>
        /// Backtest only: request a target portfolio from Mind only while the underlying's book is EMPTY,
        /// and only from the schedule. The fill path (_OnOptionFill_) and the 0.5%-move path stop
        /// requesting, which removes one round trip per fill without changing what the book says.
        /// </summary>
        public bool BacktestRequestPortfolioOnEmptyTargetPortfolioAndScheduleOnly { get; set; }

        /// <summary>
        /// Backtest request rule, schedule-driven: ask Mind on every scheduled fetch (SOD and
        /// pre-close) regardless of whether a book already exists. That is the recalibration the
        /// theta profile is built around — the older flag stops requesting as soon as a book exists,
        /// which leaves one solve for the whole run and lets the Lean-side loop drift the book.
        /// Non-scheduled requests stay suppressed in backtest.
        /// </summary>
        public bool BacktestRequestPortfolioOnScheduleOnly { get; set; }

        /// <summary>
        /// Theta-capture profile only: keep the per-fill target-portfolio request — the
        /// <c>RequestTargetPortfolios(underlying)</c> line in <c>OnOrderEventDelayed</c>'s
        /// <c>OnOptionFill</c> task. False (default) leaves the theta book to
        /// <see cref="RequestTargetPortfolioOnMinAfterOpen"/> and the configured
        /// <see cref="UnderlyingMovedX2RequestTargetPortfolio"/> jumps only: a fill already re-derives
        /// the book from the cached response, and re-solving at the new spot returns a different strike
        /// set, so every fill re-strikes the body and cancels the batch that fill just left working
        /// (measured live on CRWD: 7 requests, 63 tickets, 34 OCA groups in five minutes). Only that
        /// call site reads this flag — scheduled fetches, the UnderlyingMovedX jump, algorithm start,
        /// restart recovery and the external command all request unconditionally. The EarningsRelease
        /// path is unaffected in either state: there the fill is the event that re-solves the book
        /// around the release.
        /// Env: <c>ThetaRequestPortfolioOnFill=true</c>.
        /// </summary>
        public bool ThetaRequestPortfolioOnFill { get; set; } = false;

        /// <summary>
        /// Corner and wing width as quantiles of the underlying's gap distribution, plus the lookback
        /// used to measure it. Sent on both the target-portfolio and the stress-test request so the
        /// book's constraints and the EOD hedge are described at the same shock distance. No per-name
        /// percentages: the barriers move as the market's gap distribution moves.
        /// </summary>
        public double ThetaCornerSigma { get; set; } = 2.0;
        public double ThetaWingSigma { get; set; } = 3.0;
        public int ThetaGapWindowDays { get; set; } = 90;

        /// <summary>
        /// Reconcile the local moneyness replica against the RPC on first use per (ticker, day). Backtest
        /// only (forced off live). A mismatch commits the day to one path and is logged once.
        /// </summary>
        public bool MoneynessForwardReconcile { get; set; } = true;

        /// <summary>On a moneyness mismatch, commit the day to the RPC (true) or to the local replica (false).</summary>
        public bool MoneynessForwardUseRpcOnMismatch { get; set; }

        /// <summary>Log every universe membership change (added/removed securities). Diagnostic.</summary>
        public bool LogUniverseChanges { get; set; }

        /// <summary>Master switch for the sweep. False = price always comes from the model/placement strategy.</summary>
        public bool SweepEnabled { get; set; } = true;

        /// <summary>Reuse the last sweep curve while it is this fresh (ms). 0 = recompute every quote.</summary>
        public double SweepMemoMs { get; set; }

        /// <summary>Reuse is only valid while both IVs stay within this absolute band (default 2 vol pts).</summary>
        public double SweepMemoIvTolerance { get; set; } = 0.02;

        public Dictionary<string, HedgeBandShape> HedgeBandMode { get; set; }

        /// <summary>Rehedge horizon in minutes for HedgeBandMode=gamma: how long you expect to hold a hedge
        /// before the drift term earns another trade. Longer = fewer, larger hedges.</summary>
        public Dictionary<string, double> HedgeBandHorizonMinutes { get; set; }

        public HedgeBandShape HedgeBandModeFor(string ticker) =>
            HedgeBandMode != null && HedgeBandMode.TryGetValue(ticker, out HedgeBandShape mode) ? mode
            : HedgeBandMode != null && HedgeBandMode.TryGetValue(CfgDefault, out mode) ? mode
            : HedgeBandShape.Intercept;

        public double HedgeBandHorizonMinutesFor(string ticker) =>
            HedgeBandHorizonMinutes != null && HedgeBandHorizonMinutes.TryGetValue(ticker, out double h) ? h
            : HedgeBandHorizonMinutes != null && HedgeBandHorizonMinutes.TryGetValue(CfgDefault, out h) ? h
            : 30.0;

        /// <summary>
        /// Trigger band for the first-surface-of-day hedge, in SHARES of underlying delta (not USD):
        /// the hedge runs once per underlying, right after the first SSVI risk surface whose snapshot
        /// falls inside the regular session, and fires only when |delta| in shares exceeds this value.
        /// It then sizes straight back to delta 0. Per underlying, "_" is the default (3 shares).
        /// </summary>
        public Dictionary<string, decimal> FirstSurfaceHedgeDeltaBandShares { get; set; } =
            new Dictionary<string, decimal> { { CfgDefault, 3m } };

        public decimal FirstSurfaceHedgeDeltaBandSharesFor(string ticker) =>
            FirstSurfaceHedgeDeltaBandShares != null
                ? (FirstSurfaceHedgeDeltaBandShares.TryGetValue(ticker, out decimal band) ? band
                   : FirstSurfaceHedgeDeltaBandShares.TryGetValue(CfgDefault, out band) ? band : 3m)
                : 3m;

        /// <summary>
        /// Emit every utility component as an OTLP gauge. Replaces the per-underlying
        /// UtilityOrder.csv dump; switch off if the metric volume is too high.
        /// </summary>
        public bool OtelUtilityMetrics { get; set; } = true;
        /// <summary>
        /// One pricer round trip for ALL greeks of a node (Command.Greeks) instead of one per greek.
        /// Off falls back to the historical per-greek calls (useful against an old pricer image).
        /// </summary>
        public bool PricerBatchGreeks { get; set; } = true;

        /// <summary>
        /// Smile term in the hedge delta: "surface" adds vega × dσ/dS from the RISK surface to the
        /// sticky-strike delta; "none" keeps the historical sticky-strike-only hedge.
        /// </summary>
        public string DeltaHedgeSkewTerm { get; set; } = "surface";

        /// <summary>
        /// Multiplier on the smile term. 0 = the surface's own dσ/dS. The fitted surface is parameterised
        /// 0
        /// • assumption: sticky moneyness
        /// • meaning: BS delta + full smile term
        /// 
        /// 1
        /// • assumption: sticky strike
        /// • meaning: BS delta, no correction
        /// 
        /// >1
        /// • assumption: leverage beyond translation
        /// • meaning: correction flips sign
        /// </summary>
        public decimal DeltaHedgeSkewLambda { get; set; } = 0.0m;

        /// <summary>Utility orders are reused per (contract, quantity, spot bucket, iv bucket, portfolio version).</summary>
        public bool UtilityCacheEnabled { get; set; } = true;

        /// <summary>Spot grid width for the utility cache, in basis points (5 = 0.05%).</summary>
        public double UtilityCacheSpotBucketBps { get; set; } = 5.0;

        /// <summary>IV grid width for the utility cache in vol points (0.01 = 1 vol point).</summary>
        public double UtilityCacheIvBucket { get; set; } = 0.01;

        /// <summary>Entries kept before the oldest half is dropped.</summary>
        public int UtilityCacheMaxKeys { get; set; } = 20000;

        public int MaxDesiredOrders { get; set; }

        /// <summary>
        /// Maximum age of a computed signal batch at apply time. LIVE measures wall time (a stall
        /// of N ms is N ms of market, even if the data frontier never advanced); BACKTEST measures
        /// simulation time, so a slow or paced machine does not silently drop signals. A batch past
        /// this age is dropped, never applied.
        /// </summary>
        public int MaxSignalBatchAgeMs { get; set; } = 120_000;

        /// <summary>
        /// Submission watchdog warn threshold, seconds. A request that is merely queued reads
        /// Status=New with SubmitRequest.Status=Error (<see cref="Orders.OrderRequest.SetResponse"/>
        /// defaults its status to Error) until the brokerage handler's processing thread picks it up,
        /// so age - not that status - is what tells a slow queue from a broken order.
        /// </summary>
        public int OrderSubmissionWarnSeconds { get; set; } = 10;

        /// <summary>
        /// Age in seconds at which a submit request the brokerage handler never picked up is
        /// cancelled so the algorithm can resubmit. 0 or negative disables the cancel (warn only).
        /// Must stay above the handler's observed queue latency (median ~14s, max ~32s measured) and
        /// well below Lean's own 15-minute unprocessed-request runtime error.
        /// </summary>
        public int OrderSubmissionCancelSeconds { get; set; } = 120;
        /// <summary>
        /// Enable the post-earnings THETA-CAPTURE target-portfolio profile. When true, names that
        /// are past their release (and before the next release's prep window) request
        /// <c>ProfilePb.ThetaCapture</c> and apply the returned book instead of flattening.
        /// The pre-earnings vega-capture profile is unaffected.
        /// </summary>
        public bool ThetaProfileEnabled { get; set; }

        /// <summary>
        /// Underlyings forced onto the theta-capture profile even when the post-release window says
        /// otherwise (e.g. the earnings calendar has no usable row for the name). Explicit per-name
        /// lever for SIT/paper runs of the theta path; the profile sent on the wire is still
        /// <c>ProfilePb.ThetaCapture</c>, so Mind runs <c>ThetaCondorMILP</c>.
        /// Env: <c>ThetaProfileForce=CRWD,AMAT</c>.
        /// </summary>
        public HashSet<string> ThetaProfileForce { get; set; } = new();

        public Dictionary<string, List<int>> RequestTargetPortfolioOnMinAfterOpen { get; set; }

        /// <summary>
        /// Theta-capture profile only: daily target-portfolio rebalance schedule, HH:MM ET clock
        /// times. Sent to Mind on the request (`scheduled_rebalances`) and also scheduled locally so
        /// Lean requests a target at each cut. Default 10:05 matches THETA_SCHEDULED_REBALANCES.
        /// Env: <c>ScheduledRebalances=10:05,14:30</c>.
        /// </summary>
        public List<string> ScheduledRebalances { get; set; } = new List<string>();

        /// <summary>
        /// Theta-capture quoting blackout windows, ET time-of-day, applied to the theta profile only.
        /// Shape matches RequestTargetPortfolioOnMinAfterOpen: per-underlying override with a "_" default;
        /// values are lists of [start, end] clock strings, e.g. { "_": [["00:00", "10:05"]] }.
        /// The window is [start, end): quoting and theta target requests resume at end.
        /// </summary>
        public Dictionary<string, List<List<string>>> NoThetaQuotingPeriods { get; set; } = new();

        /// <summary>
        /// Deterministic OFI/price-jump burst alerter (C#, tick-driven): after an equity mid jump
        /// of at least OfiBurstJumpBps over OfiBurstLookbackMs, cancel open option quotes and
        /// block new option quotes for OfiBurstOfflineSeconds (extended by new triggers). Unlike
        /// NoThetaQuotingPeriods, it does NOT block TargetPortfolio requests.
        /// </summary>
        public bool OfiBurstAlerterEnabled { get; set; } = false;
        /// <summary>Offline duration after a burst trigger; any new trigger extends it (rolling).</summary>
        public double OfiBurstOfflineSeconds { get; set; } = 30.0;
        /// <summary>Lookback window for the mid-price jump, milliseconds.</summary>
        public int OfiBurstLookbackMs { get; set; } = 500;
        /// <summary>Per-underlying jump threshold in bps (absolute mid return over lookback); "_" default.</summary>
        public Dictionary<string, double> OfiBurstJumpBps { get; set; } = new() { { AlgoConfig.CfgDefault, 20.0 } };
        /// <summary>Quote ring-buffer retention, seconds (must exceed lookback with margin).</summary>
        public double OfiBurstBufferSeconds { get; set; } = 5.0;
        /// <summary>Heartbeat log interval while offline, seconds.</summary>
        public double OfiBurstHeartbeatSeconds { get; set; } = 5.0;
        /// <summary>ALIVE log interval while online (<=0 disables), seconds.</summary>
        public double OfiBurstAliveLogSeconds { get; set; } = 300.0;
        /// <summary>Minimum interval between blocked-gate log lines per (underlying, gate), seconds.</summary>
        public double OfiBurstBlockedLogThrottleSeconds { get; set; } = 1.0;
        /// <summary>Minimum interval between timer-extension log lines per underlying, seconds.</summary>
        public double OfiBurstLogExtendThrottleSeconds { get; set; } = 1.0;
        /// <summary>Cancel open option tickets when entering the offline state.</summary>
        public bool OfiBurstCancelQuotesOnTrigger { get; set; } = true;
        /// <summary>While offline, how often to sweep and cancel newly-live option tickets (seconds).</summary>
        public double OfiBurstCancelSweepSeconds { get; set; } = 0.5;

        public Dictionary<string, decimal> UnderlyingMovedX2RequestTargetPortfolio { get; set; }
        public Dictionary<string, decimal> UnderlyingMovedX2CheckDeltaRiskExceedingBand { get; set; }

        /// <summary>
        /// IBKR conditional-cancel protection for resting option Limit orders. When &gt; 0, each option
        /// Limit order is submitted with two OR-linked IB PriceConditions on the underlying stock
        /// (conditionsCancelOrder=true): cancel when spot moves below or above spot +/- halfRange,
        /// where halfRange = max(OptionCancelBandMinHalfRange,
        /// max(|delta|, OptionCancelBandDeltaFloor) * spot * bps / 10000).
        /// Value is in basis points of spot per unit of delta (10 = 0.10%); per underlying,
        /// "_" is the default. 0 (default) disables. Condition thresholds are attached when the
        /// order is submitted (IB does not support changing conditions on a working order).
        /// </summary>
        public Dictionary<string, double> OptionCancelBandHalfRangeBps { get; set; } =
            new Dictionary<string, double> { { AlgoConfig.CfgDefault, 0.0 } };

        /// <summary>Floor applied to |option delta| when scaling the cancel band (default 0.5).</summary>
        public double OptionCancelBandDeltaFloor { get; set; } = 1.0;

        /// <summary>Floor for the cancel-band half range, in price units of the underlying.</summary>
        public decimal OptionCancelBandMinHalfRange { get; set; } = 0m;

        /// <summary>IB price trigger method for the cancel band (BidAsk by default; Last is IB's stock default).</summary>
        public InteractiveBrokersTriggerMethod OptionCancelBandTriggerMethod { get; set; } = InteractiveBrokersTriggerMethod.BidAsk;

        /// <summary>
        /// How long an option contract stays off the market after its resting limit order is cancelled
        /// by the IB conditional cancel band. The sweep clock and spread buffer are preserved across
        /// the gap; after this wait the contract resumes quoting with the same sweep anchors. 0
        /// disables the explicit wait (resumes on the next signal pass). Seconds.
        /// </summary>
        public double OptionCancelBandWaitSeconds { get; set; } = 30.0;

        /// <summary>
        /// Condition-only refresh threshold as a fraction of the cancel band half-range. As spot
        /// moves, the band is re-anchored around the current mid even when the limit price has not
        /// changed, once the spot has drifted this fraction of the half-range from the band centre.
        /// 0 disables condition-only refreshes (band refreshed only on limit price updates).
        /// </summary>
        public double OptionCancelBandReanchorFraction { get; set; } = 0.5;

        public double OptionCancelBandHalfRangeBpsFor(string ticker)
        {
            if (OptionCancelBandHalfRangeBps == null)
            {
                return 0.0;
            }
            if (OptionCancelBandHalfRangeBps.TryGetValue(ticker, out double bps))
            {
                return bps;
            }
            return OptionCancelBandHalfRangeBps.TryGetValue(AlgoConfig.CfgDefault, out bps) ? bps : 0.0;
        }

        /// <summary>
        /// Enable 2-leg COB combo limit orders constructed from opposite-delta-sign single-leg
        /// option limit orders. Applies to live/paper and backtests; set false to disable.
        /// </summary>
        public bool ComboQuotingEnabled { get; set; } = true;

        /// <summary>
        /// Flat price improvement for COB combo limits, in USD per share PER LEG PER SIDE.
        /// 0.05 = 5 cents per leg, so a 2-leg combo is improved by 10 cents per side
        /// (10 cents per share = $10 per combo contract). This is an absolute price offset,
        /// not a fraction or basis points.
        /// </summary>
        public decimal ComboQuoteDiscountPerLeg { get; set; } = 0.05m;

        /// <summary>
        /// On live startup, cancel pre-existing open broker orders for the underlyings this job is
        /// configured to trade before the first strategy cycle. Leftover BAG/option orders from a
        /// previous container otherwise occupy contracts and cause IB error 201 / stale combos.
        /// </summary>
        public bool CancelExistingOpenOrdersOnStartup { get; set; } = true;
    }
}
