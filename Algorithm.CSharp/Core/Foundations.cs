using Newtonsoft.Json;
using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Algorithm.CSharp.Core.Indicators;
using QuantConnect.Algorithm.CSharp.Core.IO;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Algorithm.CSharp.Core.Utils;
using QuantConnect.Algorithm.Framework.Selection;
using QuantConnect.Brokerages;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Data.Consolidators;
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
using System.Globalization;
using System.IO;
using System.Linq;
using NodaTime;
using static QuantConnect.Algorithm.CSharp.Core.Statics;
using Trade = QuantConnect.Algorithm.CSharp.Core.Risk.Trade;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public partial class Foundations : QCAlgorithm
    {
        public SecurityInitializerMine securityInitializer;
        public RustPricingPool pricer;
        internal Resolution resolution;

        /// <summary>
        /// Daily TradeBar series fetched by the seeder (GetLastKnownPricesTradeOrQuote), keyed by
        /// symbol so SecurityInitializerMine's fill model can reuse them for the mean daily volume
        /// instead of issuing a second daily request. Consumed (removed) by the initializer.
        /// </summary>
        public Dictionary<Symbol, List<TradeBar>> SeedDailyTradeBars = new();

        public Dictionary<Symbol, IDataConsolidator> QuoteBarConsolidators = new();
        public Dictionary<Symbol, IDataConsolidator> TradeBarConsolidators = new();
        public List<OrderEvent> OrderEvents = new();
        public ConcurrentDictionary<Symbol, List<OrderTicket>> orderTickets = new();
        public HashSet<string> optionTicker;
        public HashSet<string> liquidateTicker;
        public HashSet<string> ticker;
        public HashSet<Symbol> equities = new();
        public HashSet<Symbol> options = new();  // Canonical symbols
        public MMWindow mmWindow;
        public Symbol symbolSubscribed;
        public Dictionary<Symbol, SecurityCache> PriceCache = new();

        // Per-slice price-update dedupe: one equity quote tick reprices every option ticket of that
        // underlying and several ticks share one slice. Quotes do not change inside a slice, so the
        // second and later repricings of the same contract are pure waste. This is the single largest
        // backtest cost measured on AMAT 2026-08-17 (23,838 UPDATE LIMIT lines / 566 slices).
        private readonly Dictionary<Symbol, DateTime> _lastPriceUpdateSlice = new();

        // Best-effort mirror of desired option legs to broker-ibkr (target combo discovery).
        // Null unless initialized in live mode and enabled; publishing is non-blocking and
        // failure-tolerant so it can never affect the order path.
        private TargetOptionLegPublisher _targetOptionLegPublisher;

        // PERF counters, reset at the end of every slice when Cfg.PerfProfile is on.
        public long PerfReprices, PerfSweeps, PerfUtilities, PerfSignals;

        public virtual bool HasActiveRequests() => false;

        /// <summary>Broker connectivity, as far as pacing is concerned. Overridden where a client exists.</summary>
        public virtual bool BrokerConnected => false;

        /// <summary>
        /// Whether the algo is waiting on an answer it cannot proceed without (the target-portfolio
        /// response). Telemetry requests do not gate pacing.
        /// </summary>
        public virtual bool HasPendingDecisionRequest() => false;

        private bool _pacingUnavailableLogged;

        public SecurityExchangeHours SecurityExchangeHours;
        private DateTime endOfDay;
        /// <summary>EXECUTION surface — prices resting limit orders (`GetSurfaceQuote`, sweep model IV/vega).</summary>
        public Dictionary<Equity, IIVSurface> IvSurfaceSsviExecution = new();

        /// <summary>
        /// RISK surface — greeks, risk metrics, the delta hedge. Optionally a smoother/laggier product
        /// (`risk-surface-id`); identical to the execution surface until that config value differs.
        /// </summary>
        public Dictionary<Equity, IIVSurface> IvSurfaceSsviRisk = new();

        public Dictionary<int, IUtilityOrder> OrderTicket2UtilityOrder = new();

        /// <summary>
        /// True when the SSVI surface arrives as slice data — i.e. a backtest. Live never subscribes to
        /// the SurfaceSSVI custom type: it implements no GetSource, so LiveTradingDataFeed throws while
        /// creating the subscription, and in live the RabbitMQ consumer is the only producer anyway.
        /// Single source for both the subscription (below) and the warm-up seed (SecurityInitializerMine),
        /// so the two cannot disagree when surface-mode is left at its default.
        /// </summary>
        /// <summary>
        /// Where surfaces come from: `slice` (backtest default — <c>AddData&lt;SurfaceSSVI&gt;</c> answered by
        /// the R2 feed) or `rabbitmq` (every surface is requested from the calc-engine over MQ, exactly as
        /// in live). Live is ALWAYS `rabbitmq`.
        /// </summary>
        public string SurfaceMode
        {
            get
            {
                string mode = (Config.Get("surface-mode", "") ?? string.Empty).Trim().ToLowerInvariant();
                if (mode.Length > 0) return mode;
                return LiveMode ? "rabbitmq" : "slice";
            }
        }

        /// <summary>Backtest whose surfaces arrive as slice data (the default backtest producer).</summary>
        public bool SurfaceFromSlice => !LiveMode && SurfaceMode == "slice";

        /// <summary>Surfaces are produced by MQ calibration requests — live, or a backtest under test.</summary>
        public bool SurfaceFromRabbitMq => LiveMode || SurfaceMode == "rabbitmq";

        /// <summary>
        /// Whether the one-shot history seed runs at start-up. Default: everywhere EXCEPT a backtest that
        /// is explicitly exercising the MQ producer — there a seed would hide a broken request path.
        /// Override with <c>"surface-seed": true|false</c>.
        /// </summary>
        public bool SurfaceSeedEnabled
        {
            get
            {
                string configured = (Config.Get("surface-seed", "") ?? string.Empty).Trim().ToLowerInvariant();
                if (configured.Length > 0)
                {
                    return configured is "1" or "true" or "yes" or "on";
                }
                return !(!LiveMode && SurfaceMode == "rabbitmq");
            }
        }
        public RiskScenarioHandler RiskScenarioHandler;
        
        public Dictionary<(Symbol, decimal), UnderlyingMovedX> UnderlyingMovedX = new();
        /// <summary>
        /// Per-underlying trigger for UnderlyingMovedX2RequestTargetPortfolio: anchored on the spot
        /// of the last requested TargetPortfolio and fed the 1-second quote-bar mid (separate from
        /// UnderlyingMovedX so only this instance uses the response anchor and mid feed).
        /// </summary>
        public Dictionary<Symbol, TargetPortfolioMoveTrigger> TargetPortfolioMoveTriggers = new();
        public Dictionary<Equity, HashSet<MarketRegime>> ActiveRegimes = new();
        public ConcurrentDictionary<Symbol, List<PositionSnap>> PositionSnaps = new();
        public ConcurrentDictionary<Symbol, DateTime> LastSSVICalibrationRequestTime = new();
        // End

        public RiskRecorder RiskRecorder;
        public TickCounter TickCounterFilter;  // Not in use
        public PortfolioRisk PfRisk;
        public decimal TotalPortfolioValueSinceStart = 0m;
        public Dictionary<int, OrderFillData> OrderFillDataTN1 = new();
        public Dictionary<Symbol, List<Trade>> Trades = new();
        public Dictionary<Symbol, Position> Positions = new();
        public EarningsAnnouncement[] EarningsAnnouncements;
        public Dictionary<string, ManualOrderInstruction> ManualOrderInstructionBySymbol;
        public Dictionary<string, EarningsAnnouncement[]> EarningsBySymbol;
        public FoundationsConfig Cfg;

        /// <summary>
        /// Live configuration deltas (RabbitMQ "config.all" / "config.&lt;ALGO_INSTANCE_ID&gt;").
        /// Started in Initialize; applied on the algorithm thread at the top of OnData, so settings
        /// never change mid-cycle.
        /// </summary>
        public ConfigUpdateChannel ConfigUpdates;
        public string FoundationsConfigFileName = "FoundationsConfig.json";

        public Dictionary<Symbol, RiskDiscount> AbsoluteDiscounts = new();
        public OfiBurstAlerter OfiAlerter;
        internal ComboQuoter Combos;

        public Dictionary<Symbol, RiskProfile> RiskProfiles = new();
        public Dictionary<Symbol, GammaScalper> GammaScalpers = new();
        public Dictionary<Symbol, OrderEventWriter> OrderEventWriters = new();
        public TradeWriter TradeWriter;
        public Dictionary<int, Quote<Option>> Quotes = new();
        public ConcurrentDictionary<Symbol, List<Position>> PositionsRealized = new();

        public HashSet<OrderStatus> orderStatusFilled = new() { OrderStatus.Filled, OrderStatus.PartiallyFilled };
        public HashSet<OrderStatus> orderCanceledOrPending = new() { OrderStatus.CancelPending, OrderStatus.Canceled };
        public HashSet<OrderStatus> orderFilledCanceledInvalid = new() { OrderStatus.Filled, OrderStatus.Canceled, OrderStatus.Invalid };
        public HashSet<OrderStatus> orderFilledCanceledCancelPendingInvalid = new() { OrderStatus.Filled, OrderStatus.Canceled, OrderStatus.CancelPending, OrderStatus.Invalid };

        /// <summary>Per-symbol cap on retained OrderTickets (see <see cref="PruneOrderTickets"/>).</summary>
        private const int MaxTicketsPerSymbol = 2_000;
        public HashSet<OrderStatus> orderPartialFilledCanceledPendingInvalid = new() { OrderStatus.PartiallyFilled, OrderStatus.Filled, OrderStatus.CancelPending, OrderStatus.Canceled, OrderStatus.Invalid };
        public HashSet<OrderStatus> orderSubmittedPartialFilledUpdated = new() { OrderStatus.PartiallyFilled, OrderStatus.Submitted, OrderStatus.UpdateSubmitted };
        public HashSet<OrderStatus> orderNewSubmittedPartialFilledUpdated = new() { OrderStatus.New, OrderStatus.PartiallyFilled, OrderStatus.Submitted, OrderStatus.UpdateSubmitted };
        public HashSet<OrderStatus> orderNewSubmittedUpdated = new() { OrderStatus.New, OrderStatus.Submitted, OrderStatus.UpdateSubmitted };
        public HashSet<SecurityType> securityTypeOptionEquity = new() { SecurityType.Equity, SecurityType.Option };
        public HashSet<OrderType> orderTypeMarketLimit = new() { OrderType.Market, OrderType.Limit };

        public HashSet<MarketRegime> beforeEarnings = new() { MarketRegime.PreEarningsReleaseBeforeMarketClose, MarketRegime.PreEarningsRelease };
        public record MMWindow(TimeSpan Start, TimeSpan End);
        public Dictionary<Symbol, DateTime> SignalsLastRun = new();
        /// <summary>Option contracts parked off-market after an IB condition cancel, and when they resume.</summary>
        private readonly ConcurrentDictionary<Symbol, DateTime> _optionConditionCanceledUntil = new();
        private readonly ConcurrentDictionary<Symbol, DateTime> _optionConditionCancelPendingResume = new();
        /// <summary>Per-underlying single-flight gate + worker threads for off-thread signal passes.</summary>
        public readonly SignalRunner SignalRunner = new();
        /// <summary>Backtests run the pass inline (deterministic); live runs it off-thread.</summary>
        public bool AsyncSignals = false;
        public readonly ConcurrentQueue<Signal> _signalQueue = new();
        public readonly TimeSpan OffsetToMarketOpen = new(0, 0, -120);
        public int ocaGroupId;
        public int SignalQuantityDflt = 9999;
        public ConcurrentDictionary<Symbol, decimal> TargetHoldings = new();
        protected readonly ConcurrentDictionary<Symbol, List<TargetPortfolioPb>> TargetPortfolios = new();

        // A response may arrive in parts (IsLastTransmission=false until the final message). Only
        // the current transmission's books may stay live: leaving earlier solves in the list made
        // the merge below union them, so two 10-lot books became a 20-lot target.
        protected readonly ConcurrentDictionary<Symbol, bool> TargetPortfoliosInTransmission = new();
        protected IUtilityOrderFactory UtilityOrderFactory;
        public Dictionary<Symbol, double> LastDeltaAcrossDsOptionsOnly = new();
        public readonly ConcurrentDictionary<Holding, double> MarginalUtility = new();
        // The solver's utility decomposition of the CURRENT target book, per underlying, from the
        // TargetPortfolioPb response: total utility and the per-term map (vrp, turn, stick, ...).
        public readonly ConcurrentDictionary<Symbol, double> PortfolioTotalUtility = new();
        // Fill-latency analytics: the option-fill → hedge-fill lag and the adverse markout on
        // option fills. Per-fill records only (no quote history) — safe in live trading.
        public readonly Risk.LatencyTracker Latency = new();
        public readonly ConcurrentDictionary<Symbol, ConcurrentDictionary<string, double>> PortfolioUtilityTerms = new();
        //public ConcurrentDictionary<Symbol, ConcurrentDictionary<OrderDirection, Sweep>> SweepState = new();
        public Dictionary<OrderDirection, ConcurrentDictionary<Symbol, SpreadBuffer>> SpreadBuffers = new() { { OrderDirection.Buy, new() }, { OrderDirection.Sell, new() } };
        public Dictionary<Equity, PositionWriter> PositionWriters = new();
        public ConcurrentDictionary<Option, double> PresumedFillIV = new();
        public Dictionary<Symbol, DateTime> CurrentMarketOpen = new();
        public Dictionary<Symbol, DateTime> NextMarketClose = new();

        /// <summary>
        /// Per underlying: whether the first post-open surface of the day has already triggered the
        /// first-surface delta hedge callback (<see cref="HedgeDeltaFlatFirstSurface"/>). Reset at
        /// midnight in <see cref="ClearNextMarketOpenClose"/>, so each session hedges at most once
        /// per underlying.
        /// </summary>
        public Dictionary<Symbol, bool> FirstSurfaceOfDayHedgeTriggered = new();

        /// <summary>
        /// Per underlying: a post-open surface was installed and the first-surface hedge still has to
        /// run on the algorithm thread (OnDataCore). ApplySurface also runs on the live stream and
        /// calibration-RPC threads, so the hedge itself is never submitted from there.
        /// </summary>
        private readonly ConcurrentDictionary<Symbol, bool> _pendingFirstSurfaceHedge = new();
        public Dictionary<Symbol, RequestContractsHandler> RequestContractsHandlers = new();
        public Dictionary<Symbol, Func<QuoteRequest<Option>, decimal>> PricingStrategy = new();
        
        public TaskHandler TaskHandler = new();

        // Main-thread watchdog. Every queued task runs synchronously inside OnData, so a slow task
        // is a slow slice — and a stalled slice starves the signal drain, which then looks like a
        // stale batch. Both numbers are logged so a stall can be attributed rather than guessed at.
        public double OnDataGapWarnMs = 2_000;
        public double TaskWarnMs = 250;
        private long _lastOnDataTicks;
        private double _lastOnDataMs;

        /// <summary>Per-equity tick telemetry: quote ticks processed against the second bars they
        /// replace. One accepted tick is one BBO change (EquityQuoteChangeFilter).</summary>
        private sealed class EquityTickStats
        {
            public long Ticks;
            public long SecondBars;
            public long MidChanges;
            public long LastSecond = -1;
            public DateTime LastTickTime = DateTime.MinValue;   // last accepted quote tick (for price age)
            public decimal LastMid;
            public bool HasMid;
        }
        private readonly Dictionary<Symbol, EquityTickStats> _equityTickStats = new();
        private readonly Dictionary<Symbol, (decimal Bid, decimal Ask)> _equityTickBbo = new();
        private readonly Dictionary<Symbol, decimal> _equityTickHedgeMid = new();
        private DateTime _equityTickStatsLastLog = DateTime.MinValue;

        private void ReportTask(string name, double ms)
        {
            if (ms < TaskWarnMs) return;
            Log($"{Time} SlowTask: {name} took {ms:0}ms on the algorithm thread.");
            QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.algo.task_ms", ms,
                new[] { new KeyValuePair<string, object>("task", name) });
        }
        private DateTime _lastOnDataLagWarningUtc = DateTime.MinValue;

        /// <summary>
        /// Initialise the data and resolution required, as well as the cash and start-end dates for your algorithm. All algorithms must initialized.
        /// </summary>
        public void InitializeAlgo(IUtilityOrderFactory utilityOrderFactory)
        {
            UtilityOrderFactory = utilityOrderFactory;
            OfiAlerter = new OfiBurstAlerter(this, Cfg);
            Combos = new ComboQuoter(this);
            Log($"{Time} InitializeAlgo: OfiBurstAlerter enabled={Cfg.OfiBurstAlerterEnabled} " +
                $"offlineSeconds={Cfg.OfiBurstOfflineSeconds:0.#} lookbackMs={Cfg.OfiBurstLookbackMs} " +
                $"jumpBps=[{string.Join(", ", (Cfg.OfiBurstJumpBps ?? new Dictionary<string, double>()).Select(kv => $"{kv.Key}:{kv.Value:0.##}"))}] " +
                $"heartbeatSeconds={Cfg.OfiBurstHeartbeatSeconds:0.#} aliveLogSeconds={Cfg.OfiBurstAliveLogSeconds:0.#} " +
                $"cancelOnTrigger={Cfg.OfiBurstCancelQuotesOnTrigger}.");
            Log($"{Time} InitializeAlgo: ComboQuoter enabled={Cfg.ComboQuotingEnabled} " +
                $"backtests=true " +
                $"discountPerLeg={Cfg.ComboQuoteDiscountPerLeg.ToStringInvariant()} USD/share " +
                $"(10 cents per 2-leg combo at default 0.05) " +
                $"cancelExistingOpenOrdersOnStartup={Cfg.CancelExistingOpenOrdersOnStartup}.");
            // Backtests run the pass inline so fills stay deterministic; live runs it off-thread and
            // applies the result on a later slice. Cfg.SignalsAsync can force async in a backtest.
            AsyncSignals = LiveMode || Cfg.SignalsAsync;

            // Moneyness replica: verify it against the RPC once per (ticker, day) unless disabled, and
            // on a mismatch commit the day to one path (default: the replica, so no per-quote round trip).
            MoneynessForward.Reconcile = Cfg.MoneynessForwardReconcile;
            MoneynessForward.UseRpcOnMismatch = Cfg.MoneynessForwardUseRpcOnMismatch;
            Log($"{Time} InitializeAlgo: MoneynessForward reconcile={MoneynessForward.Reconcile} " +
                $"onMismatch={(MoneynessForward.UseRpcOnMismatch ? "rpc" : "local")}.");
            TaskHandler.Timed = ReportTask;
            IvSolveAsync = LiveMode;
            StartIvSolver();
            UniverseSettings.Resolution = resolution = Resolution.Second;
            SetStartDate(Cfg.StartDate);
            SetEndDate(Cfg.EndDate);
            SetCash(1_000_000);
            SetBrokerageModel(BrokerageName.InteractiveBrokersBrokerage, AccountType.Margin);
            UniverseSettings.DataNormalizationMode = DataNormalizationMode.Raw;
            UniverseSettings.Leverage = 10;
            Portfolio.MarginCallModel = MarginCallModel.Null;

            // Buying-power protection off. The portfolio only carries the underlying this job is scoped
            // to (the brokerage hides every other underlying's holdings and orders), so cash and margin
            // are partial by design and Lean's margin arithmetic is meaningless here — it kept refusing
            // orders against a MarginRemaining of a few hundred dollars. Single-position groups already
            // fall through to the security's model (BuyingPowerModel.Null, see SecurityInitializerMine);
            // what still enforced margin was the option-strategy grouping, so drop grouping altogether.
            // In live, IB remains the real margin authority and rejects with 201/103.
            Portfolio.SetPositions(QuantConnect.Securities.Positions.SecurityPositionGroupModel.Null);

            EarningsAnnouncements = JsonConvert.DeserializeObject<EarningsAnnouncement[]>(File.ReadAllText(Path.Combine(Globals.DataFolder, "symbol-properties", "EarningsAnnouncements.json")));

            // To be handled with API.Essentially get in realtime positions out of algo and ingest orders in realtime
            ManualOrderInstructionBySymbol = JsonConvert.DeserializeObject<ManualOrderInstruction[]>(File.ReadAllText("ManualOrderInstructions.json")).GroupBy(x => x.Symbol).ToDictionary(g => g.Key, g => g.First());
            EarningsBySymbol = EarningsAnnouncements.GroupBy(ea => ea.Symbol).ToDictionary(g => g.Key, g => g.ToArray());

            securityInitializer = new SecurityInitializerMine(BrokerageModel, this, new FuncSecuritySeeder(GetLastKnownPricesTradeOrQuote), Cfg.VolatilityPeriodDays);
            SetSecurityInitializer(securityInitializer);

            // PRECOMPUTED SURFACES AS DATA. One subscription per underlying, answered by the R2 feed
            // from r2.market.iv_surface_event (the recipe is `surface-id` in config). Each row reaches
            // OnData at its availability timestamp, so a backtest cannot see a surface before its fit
            // finished — the engine's clock IS that column. `surface-mode = rabbitmq` keeps the live
            // consumer as the only producer, so the two never drive the same IIVSurface.
            if (SurfaceFromSlice)
            {
                foreach (string ticker in Cfg.Ticker)
                {
                    Security surfaceSecurity = AddData<SurfaceSSVI>(ticker, Resolution.Minute, false);
                    Log($"{Time} InitializeAlgo: SurfaceSSVI subscription {surfaceSecurity.Symbol} for {ticker} " +
                        $"(surface-id={Config.Get("surface-id", "<unset>")})");
                }
            }
            else if (LiveMode)
            {
                Log($"{Time} InitializeAlgo: SurfaceSSVI slice subscription skipped in live " +
                    $"(surface-mode={Config.Get("surface-mode", "<unset>")}); the rabbitmq consumer is the producer.");
            }

            AssignCachedFunctions();
            RiskScenarioHandler = new(this);

            // Option chain from the R2 warehouse — registry (option_contract_live) ∩ loaded ledger
            // (loaded_symbol_sessions) for the requested date, never the QC zip/map-file layout
            // (the trade mount carries no chain files). BacktestingSetupHandler installed the
            // zip-based provider before Initialize; swap it here, before the subscription loop's
            // AddOptionIfScoped resolves any chain. The provider caches per (underlying, date).
            // Fail loudly rather than silently continuing on the zip provider: without the R2
            // assembly in the catalog, every chain request would come back empty and the run
            // would "succeed" without options.
            var r2ChainProvider = Composer.Instance.GetExportedValueByTypeName<QuantConnect.Interfaces.IOptionChainProvider>(
                "QuantConnect.Lean.DataSource.R2.R2OptionChainProvider");  // move plugin name to config.json
            if (r2ChainProvider == null)
            {
                throw new InvalidOperationException(
                    "Foundations: R2OptionChainProvider not found in the composition catalog — " +
                    "the QuantConnect.Lean.DataSource.R2 assembly is missing from the deployment.");
            }
            SetOptionChainProvider(r2ChainProvider);

            // Subscriptions
            optionTicker = Cfg.Ticker;
            ticker = optionTicker;
            symbolSubscribed = null;
            liquidateTicker = Cfg.LiquidateTicker;

            int subscriptions = 0;
            foreach (string ticker in ticker)
            {
                // Options stay on the second; the equity can run on the tick for hedge pricing.
                // Lean keys Securities by Symbol, so this is one subscription at one resolution —
                // adding the same equity twice (Second then Tick) does not give two feeds.
                Resolution equityResolution = Cfg.EquityTickResolution ? Resolution.Tick : resolution;
                var equity = AddEquity(ticker, resolution: equityResolution, Market.USA, fillForward: false, extendedMarketHours: false);
                if (equityResolution == Resolution.Tick)
                {
                    Log($"{Time} InitializeAlgo: {ticker} equity on Tick (hedge path), option contracts on {resolution}.");
                }
                symbolSubscribed ??= equity.Symbol;

                subscriptions++;
                equities.Add(equity.Symbol);

                if (optionTicker.Contains(ticker))
                {
                    var option = QuantConnect.Symbol.CreateCanonicalOption(equity.Symbol, Market.USA, $"?{equity.Symbol}");
                    options.Add(option);
                }
                UnderlyingMovedX[(equity.Symbol, 0.005m)].UnderlyingMovedXEvent += (sender, e) => RunSignals(e);
                UnderlyingMovedX[(equity.Symbol, 0.005m)].UnderlyingMovedXEvent += (sender, e) => SnapPositions();
                
                decimal underlyingMovedX2CheckDeltaRiskExceedingBand = Cfg.UnderlyingMovedX2CheckDeltaRiskExceedingBand.TryGetValue(ticker, out underlyingMovedX2CheckDeltaRiskExceedingBand) ? underlyingMovedX2CheckDeltaRiskExceedingBand : Cfg.UnderlyingMovedX2CheckDeltaRiskExceedingBand[CfgDefault];
                UnderlyingMovedX[(equity.Symbol, underlyingMovedX2CheckDeltaRiskExceedingBand)].UnderlyingMovedXEvent += (sender, e) => PfRisk.CheckHandleDeltaRiskExceedingBand(e);
                //UnderlyingMovedX[(equity.Symbol, 0.002m)].UnderlyingMovedXEvent += RiskProfiles[equity.Symbol].OnDS;
            }
            SecurityExchangeHours = MarketHoursDatabase.FromDataFolder().GetExchangeHours(Market.USA, symbolSubscribed, SecurityType.Equity);
            // Needs refactoring to handle early closes and trading across days and reference an updated config.
            mmWindow = new MMWindow(
                GetCurrentMarketOpen(symbolSubscribed).TimeOfDay + TimeSpan.FromMinutes(Cfg.MinutesAfterOpenMMWindowStarts),
                GetNextMarketClose(symbolSubscribed).TimeOfDay - TimeSpan.FromMinutes(Cfg.MinutesBeforeCloseMMWindowEnds)
            );

            Debug($"Subscribing to {subscriptions} securities");
            SetUniverseSelection(new ManualUniverseSelectionModel(equities));

            PfRisk = PortfolioRisk.E(this);

            // SCHEDULED EVENTS
            Schedule.On("OnMarketOpen", DateRules.EveryDay(symbolSubscribed), TimeRules.AfterMarketOpen(symbolSubscribed), OnMarketOpen);
            // Schedule.On("ExerciseOnExpiryDate", DateRules.EveryDay(symbolSubscribed), TimeRules.AfterMarketOpen(symbolSubscribed, 120), ExerciseOnExpiryDate);  // Unable to handle for other client-ids. TWS side cancelation triggered event that crashed exercising lean client.
            Schedule.On("ClearNextMarketOpenClose", DateRules.EveryDay(symbolSubscribed), TimeRules.At(TimeSpan.FromMinutes(0)), ClearNextMarketOpenClose);
            Schedule.On("SetActiveMarketRegimes", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(1)), SetActiveMarketRegimes);  // make event driven. which event?

            // Before EOD - stop trading & overnight hedge
            Schedule.On("CancelOpenOptionTickets", DateRules.EveryDay(symbolSubscribed), TimeRules.At(mmWindow.End), CancelOpenOptionTickets);  // Stop MM
            Schedule.On("HedgeDeltaFlat", DateRules.EveryDay(symbolSubscribed), TimeRules.BeforeMarketClose(symbolSubscribed, Cfg.MinutesBeforeMarketCloseHedgeDeltaFlat), HedgeDeltaFlat);
            Schedule.On("OnMarketClose", DateRules.EveryDay(symbolSubscribed), TimeRules.BeforeMarketClose(symbolSubscribed), OnMarketClose);  // just some logging & cache clearing

            // Logging events
            Schedule.On("LogRiskSchedule", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(15)), LogRiskSchedule);

            // Logging
            RiskRecorder = new(this);
            TradeWriter = new(this);
            // Stack Overflow
            TradeEventHandler += TradeWriter.OnTradeEvent;
            TradeEventHandler += RiskRecorder.OnTradeEvent;

            // Wiring up events
            NewBidAskEventHandler += OnNewBidAskEventUpdateLimitPrices;
            // Delta-band checks on tick equities: the filtered tick path is where a fast move shows
            // up first. Second-resolution equities keep the UnderlyingMovedX trigger only.
            NewBidAskEventHandler += OnNewBidAskEventCheckRiskLimits;

            RiskLimitExceededEventHandler += OnRiskLimitExceededEventHedge;

            MarketRegimesChangeEventHandler += OnMarketRegimesChange;

            // For backtesting purposes: Test risk profile moves or compare BT to Live
            SetBacktestingHoldings();
        }

        public void ClearTargetPortfolios(Symbol underlying)
        {
            Log($"{Time} ClearTargetPortfolios(): {underlying}");
            
            TargetPortfolios.TryRemove(underlying, out _);
            SyncOptionSubscriptions(underlying, "ClearTargetPortfolios");
        }

        /// <summary>
        /// Expect triggers cancelation of all dependent orders...
        /// </summary>
        public void ClearTargetHoldings(Symbol underlying)
        {
            lock (TargetHoldings)
            {
                Log($"{Time} ClearTargetHoldings(): {underlying}");
                foreach (Symbol symbol in TargetHoldings.Keys.Where(k => Underlying(k) == underlying).ToList())
                {
                    TargetHoldings.TryRemove(symbol, out _);
                }
            }
            SyncOptionSubscriptions(underlying, "ClearTargetHoldings");
        }
        
        public void CancelOrdersNotAlignedWithTargetPortfolio()
        {
            foreach (var kvp in orderTickets.Where(kvp => kvp.Key.SecurityType == SecurityType.Option && kvp.Value.Any()))
            {
                Symbol symbol = kvp.Key;
                var tickets = kvp.Value;
                if (tickets.Count > 1)
                {
                    string tag = $"CancelOrdersNotAlignedWithTargetPortfolio: Symbol={symbol}, Count={tickets.Count}";
                    tickets.DoForEach(ticket => Cancel(ticket, tag));
                }
                OrderTicket ticket = tickets.First();
                if (TargetHoldings.TryGetValue(symbol, out decimal targetQuantity))
                {
                    decimal quantityIfFilled = ticket.Quantity + Portfolio[symbol].Quantity;
                    bool shouldCancel = (targetQuantity < 0 ? quantityIfFilled < targetQuantity : quantityIfFilled > targetQuantity) || ticket.Quantity * targetQuantity < 0;
                    if (shouldCancel)
                    {
                        string tag = $"CancelOrdersNotAlignedWithTargetPortfolio: Symbol={symbol}, TicketQuantity={ticket.Quantity}, PortfolioQuantity={Portfolio[symbol].Quantity}, TargetQ={targetQuantity}";
                        Cancel(ticket, tag);
                    }
                }
            }
        }

        public DateTime GetCurrentMarketOpen(Symbol symbol)
        {
            var exchangeHours = MarketHoursDatabase.GetEntry(symbol.ID.Market, symbol, symbol.SecurityType).ExchangeHours;
            DateTime nextMarketOpen = exchangeHours.GetNextMarketOpen(Time, false);
            return Time.Date == nextMarketOpen.Date && Time.TimeOfDay < nextMarketOpen.TimeOfDay ? nextMarketOpen : exchangeHours.GetNextMarketOpen(Time.Subtract(TimeSpan.FromDays(1)), false);
        }
        public DateTime GetNextMarketClose(Symbol symbol)
        {
            var exchangeHours = MarketHoursDatabase.GetEntry(symbol.ID.Market, symbol, symbol.SecurityType).ExchangeHours;
            return exchangeHours.GetNextMarketClose(Time, false);
        }

        public bool IsMyMarketOpen(Symbol symbol, TimeSpan? offsetToOpen=null)
        {
            if (!NextMarketClose.TryGetValue(symbol, out DateTime nextMarketClose))
            {
                NextMarketClose[symbol] = nextMarketClose = GetNextMarketClose(symbol);
            }
            if (!CurrentMarketOpen.TryGetValue(symbol, out DateTime currentMarketOpen))
            {
                CurrentMarketOpen[symbol] = currentMarketOpen = GetCurrentMarketOpen(symbol);
            }
            DateTime openTime = offsetToOpen is null ? currentMarketOpen : currentMarketOpen.Add((TimeSpan)offsetToOpen);
            return Time >= openTime && Time < nextMarketClose;
        }

        public void ClearNextMarketOpenClose()
        {
            CurrentMarketOpen.Clear();
            NextMarketClose.Clear();
            FirstSurfaceOfDayHedgeTriggered.Clear();
            _pendingFirstSurfaceHedge.Clear();
            Log($"{Time} ClearNextMarketOpenClose");
        }
        
        void WarnIfProcessedMarketDataIsLagging(Slice slice)
        {
            if (!LiveMode) return;

            var lag = DateTime.UtcNow - slice.UtcTime;
            if (lag <= TimeSpan.FromSeconds(5)) return;

            if (_lastOnDataLagWarningUtc != DateTime.MinValue && DateTime.UtcNow - _lastOnDataLagWarningUtc < TimeSpan.FromSeconds(30)) return;
            _lastOnDataLagWarningUtc = DateTime.UtcNow;

            QuickLog(new Dictionary<string, string>
            {
                { "topic", "DATA" },
                { "msg", $"Processed market data is lagging by {lag.TotalSeconds:F1}s. SliceTime={slice.Time:O}, SliceUtcTime={slice.UtcTime:O}, NowUtc={DateTime.UtcNow:O}" }
            });
        }

        /// <summary>
        /// The algorithm manager calls events in the following order:
        /// Scheduled Events
        /// Consolidation event handlers
        /// OnData event handler
        /// </summary>
        public override void OnData(Slice slice)
        {
            long entry = Stopwatch.GetTimestamp();
            if (_lastOnDataTicks != 0)
            {
                double gapMs = (entry - _lastOnDataTicks) * 1000.0 / Stopwatch.Frequency;
                if (gapMs >= OnDataGapWarnMs)
                {
                    Log($"{Time} OnData gap {gapMs:0}ms since previous entry (previous body {_lastOnDataMs:0}ms, " +
                        $"slice={slice.Time:HH:mm:ss.fff}, dataLag={(DateTime.UtcNow - slice.UtcTime).TotalSeconds:0.0}s).");
                }
            }
            _lastOnDataTicks = entry;

            try
            {
                OnDataCore(slice);
            }
            finally
            {
                _lastOnDataMs = (Stopwatch.GetTimestamp() - entry) * 1000.0 / Stopwatch.Frequency;
                if (_lastOnDataMs >= OnDataGapWarnMs)
                {
                    Log($"{Time} OnData took {_lastOnDataMs:0}ms on the algorithm thread " +
                        $"(slice={slice.Time:HH:mm:ss.fff}).");
                }
            }
        }

        /// <summary>
        /// The warehouse surface → the SSVI dictionary the algorithm's IIVSurface consumes. The live
        /// consumer builds the same object from its protobuf payload, so a surface is a surface
        /// regardless of which producer delivered it.
        /// </summary>
        private static SSVIParamsDictionary ToSsviParamsDictionary(SurfaceSSVI surface)
        {
            var modelParams = new SSVIParamsDictionary();
            foreach (var (tenor, p) in surface.Tenors)
            {
                modelParams[tenor] = new SSVIParamsRecord(p.Theta, p.Rho, p.Psi);
            }
            return modelParams;
        }

        private void OnDataCore(Slice slice)
        {
            long perfEnter = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;

            // Live config deltas land here, on the algorithm thread: a settings object read by this
            // cycle never changes underneath it. Applied during warm-up too — a knob changed before
            // the session opens should be in force at the open.
            ConfigUpdates?.ApplyPending();

            // A surface delivered as data: same call the live RabbitMQ consumer makes
            // (IIVSurface.SetModelParams), so the two producers are interchangeable by construction.
            // ONE SLICE CAN CARRY SEVERAL SURFACES for the same underlying (execution surface, risk
            // surface, a raw fit and its filtered product), so read the slice's full surface list and
            // let this loop do the routing. slice.Get<SurfaceSSVI>() is keyed by Symbol and keeps
            // only the last row per underlying — using it silently drops every other product.
            // Guarded by SurfaceFromSlice: live never subscribes to the type, so this avoids an
            // AllData scan per slice on the live path.
            if (SurfaceFromSlice)
            {
                foreach (SurfaceSSVI surface in slice.SurfaceSSVIs)
                {
                    Equity surfaceEquity = Securities.Values.OfType<Equity>()
                        .FirstOrDefault(e => e.Symbol.Value == surface.Symbol.Value);
                    if (surfaceEquity == null)
                    {
                        continue;
                    }

                    // ROUTE BY ID. One data stream can carry both products: the execution surface prices
                    // limit orders, the risk surface feeds greeks/hedging. Today both ids are the same value,
                    // so every row lands in both stores. `kind` is carried on the row for diagnostics and for
                    // the raw/filtered decision; the routing key is the surface id.
                    bool forExecution = SurfaceIdMatches(surface.SurfaceId, ExecutionSurfaceId);
                    bool forRisk = SurfaceIdMatches(surface.SurfaceId, RiskSurfaceId);
                    if (!forExecution && !forRisk)
                    {
                        Log($"{Time} OnDataCore: SurfaceSSVI {surface.SurfaceId} kind={surface.Kind} {surface.Status} ignored — neither " +
                            $"the execution ({ExecutionSurfaceId}) nor the risk ({RiskSurfaceId}) surface id.");
                        continue;
                    }

                    // One entry point for every surface. The snapshot time (ET) is what the
                    // first-surface-of-day hedge gates on.
                    ApplySurface(surfaceEquity, ToSsviParamsDictionary(surface), "slice", surface.IsRaw, forExecution, forRisk,
                        surface.TimeSnap);
                    Log($"{Time} OnData: SurfaceSSVI {surface.SurfaceId} kind={surface.Kind} {surface.Status} " +
                        $"snap={surface.TimeSnap:HH:mm:ss} available={surface.AvailableTime:HH:mm:ss} " +
                        $"tenors={surface.Tenors.Count} spot={surface.Value} -> {surfaceEquity.Symbol} " +
                        $"as={(forExecution ? "execution" : "")}{(forExecution && forRisk ? "+" : "")}{(forRisk ? "risk" : "")}");
                }
            }

            UpdateFillRaceState(slice);

            if (IsWarmingUp) return;

            // A surface may have arrived off the algorithm thread (live stream / calibration RPC);
            // evaluate the first post-open one here, where orders can be submitted.
            ProcessPendingFirstSurfaceHedge();

            PerfReprices = PerfSweeps = PerfUtilities = PerfSignals = 0;
            long perfBody = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
            long perfMark = perfBody;

            long perfPaceStart = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
            PaceBacktestNearRealtime();
            long perfPace = Cfg.PerfProfile ? Stopwatch.GetTimestamp() - perfPaceStart : 0;

            long perfWarnStart = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
            WarnIfProcessedMarketDataIsLagging(slice);
            long perfWarn = Cfg.PerfProfile ? Stopwatch.GetTimestamp() - perfWarnStart : 0;

            // Two very different costs hide in the quote loop: Publish() runs every NewBidAsk handler
            // synchronously on this thread (repricing, sweeps, order updates), while Cache.Clone() is a
            // per-symbol copy of the whole security cache. Split them, or a slow slice says nothing.
            long perfQuotePublish = 0;
            long perfQuoteClone = 0;
            long perfQuoteStart = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;

            foreach (Symbol symbol in slice.QuoteBars.Keys)
            {
                if (!Cfg.Ticker.Contains(Underlying(symbol).Value))
                {
                    continue;
                }
                long handlerMark = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
                if (IsEventNewQuote(symbol)) // also called in Consolidator. Should cache result at timestamp, update PriceCache and read here from cache.
                {
                    Publish(new NewBidAskEventArgs(symbol));
                }
                if (Cfg.PerfProfile) perfQuotePublish += Stopwatch.GetTimestamp() - handlerMark;

                long cloneMark = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
                PriceCache[symbol] = Securities[symbol].Cache.Clone();
                if (Cfg.PerfProfile) perfQuoteClone += Stopwatch.GetTimestamp() - cloneMark;
            }

            // Equity on Tick. The feed filter already dropped quote ticks whose BBO did not change,
            // so each tick here is a reason to reprice the equity hedge ticket and to re-check the
            // delta band. Option repricing stays on the option quote bars above.
            foreach (var ticksBySymbol in slice.Ticks)
            {
                Symbol symbol = ticksBySymbol.Key;
                if (symbol.SecurityType != SecurityType.Equity) continue;
                if (!Securities.TryGetValue(symbol, out Security equity) || equity.Resolution != Resolution.Tick) continue;
                if (!Cfg.Ticker.Contains(symbol.Value)) continue;

                bool hasQuote = false;
                decimal acceptedMid = 0m;
                foreach (Tick tick in ticksBySymbol.Value)
                {
                    if (tick.TickType != TickType.Quote) continue;
                    if (tick.BidPrice <= 0 || tick.AskPrice <= 0) continue;
                    // The subscription filter is only applied by FileSystemDataFeed/R2; live feeds
                    // bypass SubscriptionFilterEnumerator. Repeat the BBO check here so the live
                    // tick path is filtered too.
                    if (_equityTickBbo.TryGetValue(symbol, out var last) &&
                        last.Bid == tick.BidPrice && last.Ask == tick.AskPrice)
                    {
                        continue;
                    }
                    _equityTickBbo[symbol] = (tick.BidPrice, tick.AskPrice);
                    hasQuote = true;

                    if (OfiAlerter != null)
                    {
                        DateTime tickUtc = tick.EndTime.ConvertToUtc(equity.Exchange.TimeZone);
                        OfiAlerter.OnTick(symbol, tick.BidPrice, tick.AskPrice, tickUtc);
                    }

                    if (!_equityTickStats.TryGetValue(symbol, out EquityTickStats stats))
                    {
                        _equityTickStats[symbol] = stats = new EquityTickStats();
                    }
                    stats.Ticks++;
                    stats.LastTickTime = tick.EndTime;
                    long second = tick.EndTime.Ticks / TimeSpan.TicksPerSecond;
                    if (second != stats.LastSecond)
                    {
                        stats.SecondBars++;
                        stats.LastSecond = second;
                    }
                    decimal mid = (tick.BidPrice + tick.AskPrice) / 2m;
                    acceptedMid = mid;
                    if (stats.HasMid && mid != stats.LastMid)
                    {
                        stats.MidChanges++;
                    }
                    stats.LastMid = mid;
                    stats.HasMid = true;
                }

                if (hasQuote)
                {
                    // Guard the delta pass: every accepted tick used to rerun the full risk delta
                    // (band check + hedge reprice). Only republish when the mid moved at least
                    // EquityTickHedgeMinSpotMove relative to the last republished mid; cumulative
                    // small moves still trigger once they add up to the threshold.
                    double minMove = Cfg.EquityTickHedgeMinSpotMove;
                    bool hedgePassDue = true;
                    if (minMove > 0 && _equityTickHedgeMid.TryGetValue(symbol, out decimal lastHedgeMid) && lastHedgeMid > 0)
                    {
                        hedgePassDue = Math.Abs(acceptedMid - lastHedgeMid) >= (decimal)minMove * lastHedgeMid;
                    }
                    if (hedgePassDue)
                    {
                        _equityTickHedgeMid[symbol] = acceptedMid;
                        long publishMark = Cfg.PerfProfile ? Stopwatch.GetTimestamp() : 0;
                        Publish(new NewBidAskEventArgs(symbol));
                        if (Cfg.PerfProfile) perfQuotePublish += Stopwatch.GetTimestamp() - publishMark;
                    }
                    PriceCache[symbol] = equity.Cache.Clone();
                }
            }

            LogEquityTickStats();

            long perfPublish = 0;
            long perfQuotes = 0;
            if (Cfg.PerfProfile)
            {
                perfQuotes = Stopwatch.GetTimestamp() - perfQuoteStart;
                perfPublish = perfPace + perfWarn + perfQuotes;
                perfMark = Stopwatch.GetTimestamp();
            }

            foreach (Symbol underlying in equities)
            {
                // Seeded to DateTime.MinValue at initialization, so an entry normally always exists. A
                // MISSING entry must schedule a pass, never throw: a bare indexer here took the whole run
                // down with KeyNotFoundException 'NET'.
                if (!SignalsLastRun.TryGetValue(underlying, out DateTime lastRun) || lastRun < Time - TimeSpan.FromMinutes(5))
                {
                    RunSignals(underlying);
                }
            }

            // Resume option contracts that were parked off-market by an IB condition cancel once
            // their wait time has elapsed.
            foreach (KeyValuePair<Symbol, DateTime> pending in _optionConditionCancelPendingResume.ToArray())
            {
                if (Time < pending.Value) continue;
                _optionConditionCancelPendingResume.TryRemove(pending.Key, out _);
                Symbol pendingUnderlying = Underlying(pending.Key);
                if (pendingUnderlying != null && IsMyMarketOpen(pendingUnderlying))
                {
                    RunSignals(pendingUnderlying);
                }
            }

            long perfSignals = 0;
            if (Cfg.PerfProfile)
            {
                perfSignals = Stopwatch.GetTimestamp() - perfMark;
                perfMark = Stopwatch.GetTimestamp();
            }

            // Results of any off-thread signal pass, applied here on the algorithm thread.
            DrainCompletedSignals();
            TaskHandler.RunTasks();

            if (Cfg.PerfProfile)
            {
                LogPerfSlice(perfBody, perfPublish, perfSignals, Stopwatch.GetTimestamp() - perfMark,
                    perfEnter, perfPace, perfWarn, perfQuotes, perfQuotePublish, perfQuoteClone);
            }
        }

        /// <summary>
        /// One line per slice: what the body cost and how many expensive calls it made. Counters are
        /// per slice, so `reprices=0 sweeps=0` on a slow slice means the time went somewhere else.
        /// </summary>
        private void LogPerfSlice(long bodyStart, long publishTicks, long signalTicks, long drainTicks,
            long enterTicks, long paceTicks, long warnTicks, long quotesTicks, long quotePublishTicks, long quoteCloneTicks)
        {
            double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            double bodyMs = Ms(Stopwatch.GetTimestamp() - bodyStart);
            if (bodyMs < Cfg.PerfProfileMinMs) return;
            double preMs = Ms(bodyStart - enterTicks);
            Log($"PERF slice={Time:HH:mm:ss} body={bodyMs:0}ms " +
                $"pre={preMs:0}ms pace={Ms(paceTicks):0}ms warn={Ms(warnTicks):0}ms quotes={Ms(quotesTicks):0}ms " +
                $"(publishHandlers={Ms(quotePublishTicks):0}ms clone={Ms(quoteCloneTicks):0}ms) " +
                $"signals={Ms(signalTicks):0}ms drain={Ms(drainTicks):0}ms | " +
                $"reprices={PerfReprices} sweeps={PerfSweeps} utilities={PerfUtilities} signals={PerfSignals}");
        }

        public void PaceBacktestNearRealtime()
        {
            if (LiveMode || !Cfg.BacktestNearRealtimePacingEnabled)
            {
                return;
            }

            // Pacing that silently does nothing is worse than no pacing: a backtest that never waits for
            // the calc-engine looks exactly like one whose requests came back instantly, and the answers
            // are then consumed one bar late. Say it once, loudly, when there is no broker to wait on.
            if (!_pacingUnavailableLogged && !BrokerConnected)
            {
                _pacingUnavailableLogged = true;
                Error($"{Time} PaceBacktestNearRealtime: pacing is enabled but the MQ client is NOT connected — " +
                      "this backtest will not wait for calc-engine responses. Check MQHost/MQPort in EarningsAlgorithmConfig.json.");
            }

            if (HasPendingDecisionRequest())
            {
                // Block until all outstanding calc-engine requests have been answered. Delivery of
                // each response at sentAtAlgoTime + elapsedMs is handled by the scheduler, so no
                // wall-clock alignment is needed here.
                var pacingSinceUtc = DateTime.UtcNow;
                var lastLogUtc = pacingSinceUtc;
                Log($"Pacing backtest near realtime: waiting for active calc-engine requests to complete.");
                while (HasPendingDecisionRequest())
                {
                    System.Threading.Thread.Sleep(100);
                    if ((DateTime.UtcNow - lastLogUtc).TotalSeconds >= 5)
                    {
                        lastLogUtc = DateTime.UtcNow;
                        Log($"Pacing backtest near realtime: still waiting, elapsed {(DateTime.UtcNow - pacingSinceUtc).TotalSeconds:F0}s");
                    }
                }
            }
        }

        public void CancelOptionTicketsWithSameDeltaSign(Symbol symbol)
        {
            decimal spot = MidPrice(Underlying(symbol));
            if (symbol.SecurityType != SecurityType.Option) return;

            double deltaSign = OptionContractWrap.E(this, (Option)Securities[symbol], Time.Date).Delta(MidIVSsviRisk(symbol), spot);

            var tickets = orderTickets.Values.SelectMany(t => t).Where(t => Underlying(t.Symbol) == Underlying(symbol) && t.SecurityType == SecurityType.Option).ToList();
            foreach (OrderTicket t in tickets)
            {
                if (OptionContractWrap.E(this, (Option)Securities[t.Symbol], Time.Date).Delta(MidIVSsviRisk(t.Symbol), spot) * deltaSign > 0)
                {
                    Cancel(t, "DeltaSign");
                }
            }
        }

        public void CancelOcaGroup(OrderEvent orderEvent)
        {
            Order order = Transactions.GetOrderById(orderEvent.OrderId);
            if (order.OcaGroup != null)
            {
                CancelOcaGroup(order.OcaGroup, orderEvent.OrderId);
            }
        }

        public void CancelOcaGroup(string ocaGroup, int? exceptOrderId = null)
        {
            Combos?.CancelOcaGroup(ocaGroup, $"Canceling OcaGroup: {ocaGroup}", exceptOrderId);
            var tickets = orderTickets.Values.SelectMany(t => t).Where(t => t.OcaGroup == ocaGroup).ToList();
            string tag = $"Canceling OcaGroup: {ocaGroup}";
            tickets.DoForEach(t => Cancel(t, tag));
        }

        /// <summary>ComboQuoter access to the same liveness test used by single-leg tickets.</summary>
        internal bool IsComboTicketLive(OrderTicket ticket) => IsLiveTicket(ticket);
        /// <summary>
        /// Exercise options to reduce delta if non-RTH
        /// </summary>
        /// <param name="assignmentEvent"></param>
        public override void OnAssignmentOrderEvent(OrderEvent assignmentEvent)
        {
            Log($"OnAssignmentOrderEvent: {assignmentEvent}");
            if (Time.Date == assignmentEvent.Symbol.ID.Date)
            {
                Symbol underlying = Underlying(assignmentEvent.Symbol);
                // Delta Total. ensure it's after security has been removed
                decimal deltaPfTotal = PfRisk.RiskByUnderlying(underlying, HedgeMetric(underlying));

                var itmPositions = Positions.Values.Where(p => p.Quantity > 0 && p.IsITM1).OrderBy(p => p.Expiry);
                foreach (Position pos in itmPositions)
                {
                    decimal deltaPos = pos.DeltaTotal() / pos.Quantity;
                    decimal ifFilledDeltaPfTotal = deltaPfTotal + deltaPos;

                    if (Math.Abs(ifFilledDeltaPfTotal) < Math.Abs(deltaPfTotal) && Math.Sign(ifFilledDeltaPfTotal) == Math.Sign(deltaPfTotal))
                    {
                        // Exercising this position would not bring us to zero delta
                        decimal quantity = Math.Min((int)pos.Quantity, Math.Floor(Math.Abs(deltaPfTotal / deltaPos)));
                        deltaPfTotal += deltaPos * quantity;
                        ExerciseIfInTheMoney(pos.Symbol, (int)quantity);
                    }
                }
            }
        }

        /// <summary>
        /// On Expiration, there may be a risky mismatch of assignable and exersizable option position leading to potentially large
        /// equity positions to be accumlated overnight, leading to undesirable gap risk. That is why here, positions that are exercisable
        /// in excess are exercised during market hours, ie, when this function is scheduled to run.
        /// </summary>
        /// <summary>
        /// True when exercising this contract can settle value: a call needs the underlying above the
        /// strike, a put below it. IB rejects exercise requests for OTM contracts ("Exercise ignored
        /// because option is not in-the-money"), and an OTM contract must simply expire worthless.
        /// </summary>
        public bool IsOptionInTheMoneyForExercise(Symbol optionSymbol)
        {
            if (optionSymbol.SecurityType != SecurityType.Option) return false;
            Symbol underlying = Underlying(optionSymbol);
            if (!Securities.ContainsKey(underlying)) return false;

            Security security = Securities[underlying];
            decimal spot = security.Price;
            if (spot <= 0) spot = (security.BidPrice + security.AskPrice) / 2m;
            if (spot <= 0) return false;   // no reference price: do not attempt an exercise

            decimal strike = optionSymbol.ID.StrikePrice;
            return optionSymbol.ID.OptionRight == OptionRight.Call ? spot > strike : spot < strike;
        }

        /// <summary>Exercise a long option only when it is in the money; log and skip otherwise.</summary>
        private void ExerciseIfInTheMoney(Symbol optionSymbol, int quantity)
        {
            if (quantity == 0) return;
            if (!IsOptionInTheMoneyForExercise(optionSymbol))
            {
                Log($"{Time} Exercise skipped for {optionSymbol}: out of the money (strike={optionSymbol.ID.StrikePrice}, " +
                    $"underlying={Securities[Underlying(optionSymbol)].Price}). It will expire worthless.");
                return;
            }
            ExerciseOption(optionSymbol, quantity);
        }

        public void ExerciseOnExpiryDate()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            List<Position> shortPositions = Positions.Values.Where(p => p.Quantity < 0 && p.SecurityType == SecurityType.Option && p.Expiry == Time.Date).ToList();
            List<Position> longPositions = Positions.Values.Where(p => p.Quantity > 0 && p.SecurityType == SecurityType.Option && p.Expiry == Time.Date).ToList();

            decimal cumDeltaAssignable = shortPositions.Sum(p => p.DeltaTotal());

            List<Position> posToExercise = new();
            foreach (Position pos in longPositions.OrderBy(p => p.Delta()).Reverse())
            {
                decimal deltaPos = pos.DeltaTotal() / pos.Quantity;
                decimal ifFilledCumDeltaAssignable = cumDeltaAssignable + deltaPos;
                if (Math.Abs(ifFilledCumDeltaAssignable) < Math.Abs(cumDeltaAssignable) && Math.Sign(ifFilledCumDeltaAssignable) == Math.Sign(cumDeltaAssignable))
                {
                    // Exercising this position would not bring us to zero delta
                    decimal quantity = Math.Min((int)pos.Quantity, Math.Floor(Math.Abs(cumDeltaAssignable / deltaPos)));
                    cumDeltaAssignable += deltaPos * quantity;
                }
                else
                {
                    posToExercise.Add(pos);
                }
            }
            posToExercise.DoForEach(p => ExerciseIfInTheMoney(p.Symbol, (int)p.Quantity));
        }
        
        public bool OptionInSsviParams(Symbol option)
        {
            Equity equity = (Equity)Securities[option.ID.Underlying.Symbol];

            // The filter is only in the path when opted in; otherwise the surface IS the state.
            SSVIParamsDictionary parameters = null;
            if (IvSurfaceSsviExecution.TryGetValue(equity, out IIVSurface surface) && surface is IVSurfaceSSVI ssvi)
            {
                parameters = ssvi.ModelParams;
            }
            return parameters != null && parameters.ContainsKey(option.ID.Date);
        }

        public override void OnEndOfDay(Symbol symbol)
        {
            if (IsWarmingUp || Time.Date == endOfDay) { return; }
            SnapPositions();
            LogPortfolioHighLevel();
            endOfDay = Time.Date;
        }

        public override void OnEndOfAlgorithm()
        {
            // Simple final summary stats for comparing fill behavior across runs.
            // Fill counts count fill events (partials included), split by security type.
            SetSummaryStatistic("Total Fills (Equity)",
                OrderEvents.Count(e => e.Symbol.SecurityType == SecurityType.Equity && orderStatusFilled.Contains(e.Status)));
            SetSummaryStatistic("Total Fills (Option)",
                OrderEvents.Count(e => e.Symbol.SecurityType == SecurityType.Option && orderStatusFilled.Contains(e.Status)));

            StopIvSolver();
            OnEndOfDay();
            PositionWriters.Keys.DoForEach(RiskRecorder.Record);
            RiskRecorder.Dispose();
            IvSurfaceSsviExecution.Values.DoForEach(s => s.Dispose());
            IvSurfaceSsviRisk.Values.DoForEach(s => s.Dispose());
            PositionWriters.Values.DoForEach(w => w.Dispose());
            RiskProfiles.Values.DoForEach(s => s.Dispose());
            OrderEventWriters.Values.DoForEach(w => w.Dispose());
            TradeWriter.Dispose();
            _targetOptionLegPublisher?.Dispose();
        }

        public void OnMarketOpen()
        {
            if (IsWarmingUp) { return; }

            // New day => Securities may have fallen into scope for trading embargo.
            // embargoedSymbols = Securities.Keys.Where(s => EarningsAnnouncements.Where(ea => ea.Symbol == s.Underlying && Time.Date >= ea.EmbargoPrior && Time.Date <= ea.EmbargoPost).Any()).ToHashSet();

            // Trigger events
            Securities.Values.Where(s => s.Type == SecurityType.Equity).DoForEach(s => Publish(new NewBidAskEventArgs(s.Symbol)));

            LogRisk();
            LogPnL();
            LogPositions();
        }

        /// <summary>
        /// Cancels broker-restored open orders for this job's traded underlyings before the first
        /// strategy cycle. A recreated container otherwise adopts leftover BAG/single-leg orders
        /// from the previous run, holding contracts open on both sides and causing IB error 201.
        /// Runs only in live/paper because backtests cannot have broker-side open orders at start.
        /// </summary>
        private void CancelPreExistingOpenOrdersForTradedUnderlyings()
        {
            if (!LiveMode || !Cfg.CancelExistingOpenOrdersOnStartup) return;
            try
            {
                List<OrderTicket> openTickets = Transactions.GetOpenOrderTickets().ToList();
                if (openTickets.Count == 0)
                {
                    Log($"{Time} CancelPreExistingOpenOrders: no pre-existing open orders for traded underlyings.");
                    return;
                }

                HashSet<string> traded = new(Cfg.Ticker ?? new HashSet<string>(), StringComparer.OrdinalIgnoreCase);
                List<OrderTicket> matching = openTickets.Where(t =>
                {
                    if (t == null) return false;
                    Symbol u = Underlying(t.Symbol);
                    return traded.Contains(u.Value) || traded.Contains(t.Symbol.Value);
                }).ToList();

                Log($"{Time} CancelPreExistingOpenOrders: found {matching.Count}/{openTickets.Count} pre-existing open order ticket(s) for traded underlyings [{string.Join(", ", traded)}]; canceling.");
                foreach (OrderTicket ticket in matching)
                {
                    string tag = $"{Time} CancelPreExistingOpenOrders: {ticket.Symbol} LeanId={ticket.OrderId} type={ticket.OrderType} status={ticket.Status}";
                    Cancel(ticket, tag);
                }
            }
            catch (Exception err)
            {
                Log($"{Time} CancelPreExistingOpenOrders: failed: {err.Message}");
            }
        }

        protected virtual void AfterInitializeAlgo()
        {
            CancelPreExistingOpenOrdersForTradedUnderlyings();

            IEnumerable<OrderTicket> openTransactions = Transactions.GetOpenOrderTickets();

            Log($"Adding Open Transactions to OrderTickets: {openTransactions.Count()}");
            foreach (OrderTicket ticket in openTransactions)
            {
                if (!orderTickets.ContainsKey(ticket.Symbol))
                {
                    orderTickets[ticket.Symbol] = new List<OrderTicket>();
                }
                orderTickets[ticket.Symbol].Add(ticket);
            }

            InitializePositionsFromPortfolioHoldings();
            InitializeTradesFromPortfolioHoldings();

            TotalPortfolioValueSinceStart = Portfolio.TotalPortfolioValue;

            LogRisk();
            LogPnL();

            OnMarketOpen();

            // The repeating schedules do nothing while warming up (the clock sweeps the span and would fire
            // them hundreds of times for nothing), so run them once here: before trading, right after warm-up.
            // UpdateUniverseSubscriptions();
            SetActiveMarketRegimes();
            LogRiskSchedule();
        }

        public void SnapPositions()
        {
            using var _pcs = PricingCallSite.Scope("Snap");
            if (IsWarmingUp ||
                Time.TimeOfDay <= mmWindow.Start ||
                Time.TimeOfDay >= mmWindow.End
               )
            {
                return;
            }
            
            // Snapshot under the lock. This runs from an indicator update on the data thread while the
            // signal pass (Parallel.For) and the order/fill handlers add and replace entries, so a live
            // enumeration over Positions.Values threw "Collection was modified" and killed the run
            // (2026-11-11 14:47:58). `Snap` also calls back into risk/pricing, which is exactly the kind
            // of call-out that must not happen mid-enumeration.
            List<Position> snapshot;
            lock (Positions)
            {
                snapshot = Positions.Values
                    .Where(p => p.Quantity != 0 && Cfg.Ticker.Contains(Underlying(p.Symbol).Value))
                    .ToList();
            }

            snapshot.DoForEach(p => Snap(p.Symbol));
            foreach (PositionWriter writer in PositionWriters.Values)
            {
                writer.WriteMetrics(snapshot);
            }
        }

        public void ExportIVSurface()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            IvSurfaceSsviExecution.Values.DoForEach(s => s.WriteMetrics());
            // Identical params when the ids match: writing both would emit every gauge twice under the
            // same dimensions.
            if (RiskSurfaceIsDistinct) IvSurfaceSsviRisk.Values.DoForEach(s => s.WriteMetrics());
            //IVSurfaceSSVIBid.Values.Union(IVSurfaceSSVIAsk.Values).DoForEach(s => s.WriteCsvRows());
        }

        public void HedgeDeltaFlat()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            foreach (Symbol symbol in ticker.Select(tickerStr => Securities[tickerStr].Symbol))
            {
                if (!HasSsviSurface(symbol, out string reason))
                {
                    Log($"{Time} HedgeDeltaFlat: {symbol} skipped — {reason}.");
                    continue;
                }
                Log($"{Time} HedgeDeltaFlat: {symbol}");
                HedgeOptionWithUnderlying(symbol);
            }
        }

        /// <summary>
        /// First-surface-of-day delta hedge: runs once per underlying and session, when the first SSVI
        /// risk surface whose snapshot falls inside the regular session has been applied (see
        /// <see cref="ApplySurface"/> → <see cref="ProcessPendingFirstSurfaceHedge"/> → here). Reuses
        /// the in-session hedge funnel — PfRisk delta → share band → ExecuteHedge → EquityHedgeQuantity —
        /// with its own trigger band expressed in SHARES (Cfg.FirstSurfaceHedgeDeltaBandShares, default
        /// 3) and a hedge straight back to delta 0.
        /// </summary>
        public void HedgeDeltaFlatFirstSurface(Symbol symbol)
        {
            if (IsWarmingUp) return;

            Symbol underlying = Underlying(symbol);
            if (!HasSsviSurface(underlying, out string reason))
            {
                Log($"{Time} HedgeDeltaFlatFirstSurface: {underlying} skipped — {reason}.");
                return;
            }

            decimal deltaTotal = PfRisk.RiskByUnderlying(underlying, HedgeMetric(underlying), skipCache: true);
            decimal band = Cfg.FirstSurfaceHedgeDeltaBandSharesFor(underlying.Value);
            if (Math.Abs(deltaTotal) <= band)
            {
                Log($"{Time} HedgeDeltaFlatFirstSurface: {underlying} not hedging — |delta|={Math.Abs(deltaTotal):0.##} shares " +
                    $"<= band {band} shares.");
                return;
            }

            Log($"{Time} HedgeDeltaFlatFirstSurface: {underlying} |delta|={Math.Abs(deltaTotal):0.##} shares > band {band} shares " +
                $"— hedging to delta 0.");
            ExecuteHedge(underlying, EquityHedgeQuantity(underlying, skipCache: true));
        }

        /// <summary>
        /// Consumes the per-underlying flag set by <see cref="ApplySurface"/> when a risk surface whose
        /// snapshot is at/after today's regular open was installed: the first such surface fires
        /// <see cref="HedgeDeltaFlatFirstSurface"/> once per underlying (the boolean
        /// <see cref="FirstSurfaceOfDayHedgeTriggered"/> is set here and reset at midnight). A Hold
        /// schedule keeps the flag pending for the next slice; a surface without full coverage drops
        /// the flag without burning the trigger, so the next surface re-arms it.
        /// </summary>
        private void ProcessPendingFirstSurfaceHedge()
        {
            if (IsWarmingUp || _pendingFirstSurfaceHedge.IsEmpty) return;

            foreach (Symbol symbol in _pendingFirstSurfaceHedge.Keys.ToList())
            {
                if (!_pendingFirstSurfaceHedge.TryRemove(symbol, out _)) continue;

                try
                {
                    if (FirstSurfaceOfDayHedgeTriggered.TryGetValue(symbol, out bool triggered) && triggered) continue;

                    Symbol equitySymbol = symbol.SecurityType == SecurityType.Equity ? symbol : Underlying(symbol);
                    if (!Securities.ContainsKey(equitySymbol) || !Cfg.Ticker.Contains(equitySymbol.Value)) continue;

                    // Hold schedule in force (e.g. 09:30-09:31): keep the flag pending for the next slice.
                    if (IsHedgeOnHold(equitySymbol))
                    {
                        _pendingFirstSurfaceHedge[symbol] = true;
                        continue;
                    }
                    if (!IsMyMarketOpen(equitySymbol)) continue;

                    // Unusable surface (missing a held tenor): drop the flag without setting the trigger,
                    // so the next applied surface re-arms the callback.
                    if (!HasSsviSurface(equitySymbol, out string surfaceReason))
                    {
                        Log($"{Time} ProcessPendingFirstSurfaceHedge: {equitySymbol} surface not usable yet — " +
                            $"{surfaceReason}; waiting for the next surface.");
                        continue;
                    }

                    FirstSurfaceOfDayHedgeTriggered[symbol] = true;
                    Log($"{Time} ProcessPendingFirstSurfaceHedge: {symbol} first post-open surface — triggering first-surface hedge.");
                    HedgeDeltaFlatFirstSurface(symbol);
                }
                catch (Exception exception)
                {
                    // Never let a surface callback kill the slice.
                    Log($"{Time} ProcessPendingFirstSurfaceHedge: {symbol} failed: {exception.Message}");
                }
            }
        }

        public void OnMarketClose()
        {
            Log($"{Time} OptionContractWrap.ClearCache: Removed {OptionContractWrap.ClearCache(Time - TimeSpan.FromDays(3))} instances."); ;
        }
        /// <summary>
        /// Set Holdings in Backtesting to compare a live trading day with a backtesting day
        /// Read Live Holdings from file or pass in arguments.
        /// For best comparison with IB, use market midnight closing prices. Best approximation: T-1 closing prices.
        /// </summary>
        public SnapWriter _snapWriter;
        public ObservationWriter _observationWriter;

        /// <summary>
        /// Snapshot the book to ClickHouse every <paramref name="every"/> while the market is open.
        /// Inert unless CLICKHOUSE_URL is configured, so an ordinary run pays nothing. The snap is
        /// the research plane: OTLP carries the scalars, this carries the stress curve and the
        /// holdings vector, which are arrays and do not fit a metric.
        /// </summary>
        public void ScheduleSnaps(Symbol underlying, TimeSpan every)
        {
            if (!SnapWriter.IsConfigured) return;

            Schedule.On(DateRules.EveryDay(underlying), TimeRules.Every(every), () =>
            {
                if (IsWarmingUp) return;
                if (!Securities[underlying].Exchange.ExchangeOpen) return;
                (_snapWriter ??= new SnapWriter(this)).Write(underlying);
                (_observationWriter ??= new ObservationWriter(this)).Write(underlying);
            });
            Log($"{Time} ScheduleSnaps: every {every.TotalMinutes:0} min for {underlying.Value}");
        }

        public void SetBacktestingHoldings()
        {
            // if (LiveMode || !Cfg.BacktestingHoldings.Any()) return;

            decimal averagePrice = 0m;
            foreach ((string ticker, decimal quantity) in Cfg.BacktestingHoldings.Select(h => (h.Key, h.Value)))
            {
                try
                {
                    if (!Securities.Keys.Select(s => s.Value).Contains(ticker))
                    {
                        string underlyingTicker = ticker.Split(' ')[0];
                        if (ticker.Split(' ').Length > 1)
                        {
                            var optionSymbol = QuantConnect.Symbol.CreateCanonicalOption(underlyingTicker, Market.USA, $"?{underlyingTicker}");
                            var contractSymbols = OptionChainProvider.GetOptionContractList(optionSymbol, Time);
                            contractSymbols.Where(s => s.Value == ticker).DoForEach(contractSymbol => AddOptionContract(contractSymbol, Resolution.Second, fillForward: false, extendedMarketHours: false));
                        }
                        else if (!Securities.Keys.Contains(underlyingTicker))
                        {
                            Resolution equityResolution = Cfg.EquityTickResolution ? Resolution.Tick : resolution;
                            AddEquity(underlyingTicker, equityResolution, Market.USA, fillForward: false, extendedMarketHours: false);
                        }
                    }

                    Log($"{Time} SetBacktestingHoldings: Symbol={ticker}, Quantity={quantity}, AvgPrice={averagePrice}");
                    Securities[ticker].Holdings.SetHoldings(averagePrice == 0 ? Securities[ticker].Price : averagePrice, quantity);
                    TotalPortfolioValueSinceStart += Securities[ticker].Holdings.HoldingsValue;
                }
                catch (Exception e)
                {
                    Log($"{Time} SetBacktestingHoldings: {ticker} {e.Message}");
                    throw e;
                }
            }
        }
        public void AddSignals(IEnumerable<Signal> signals)
        {
            lock (_signalQueue)
            {
                // Append, do not Clear: ConsumeSignal can bail early while submissions are still
                // unprocessed (`:1027`), and a later batch wiping the queue would silently drop
                // signals. Per-underlying async batches make that reachable (B applies while A's
                // signals are still queued).
                signals.DoForEach(s => _signalQueue.Enqueue(s));
                ConsumeSignal();
            }
        }

        /// <summary>
        /// Mid IV is bad - Always convert from MidPrice
        /// </summary>
        /// <param name="symbol"></param>
        /// <param name="defaultSpread"></param>
        /// <returns></returns>
        public double MidIV(Symbol symbol)
        {
            if (symbol.SecurityType != SecurityType.Option) return double.NaN;
            decimal mid = MidPrice(symbol);
            return OptionContractWrap.E(this, (Option)Securities[symbol], Time.Date).IV(mid, MidPrice(Underlying(symbol)), 0.0001);
        }
        public double MidIV(Symbol symbol, decimal price, decimal spot)
        {
            if (symbol.SecurityType != SecurityType.Option) return double.NaN;
            return OptionContractWrap.E(this, (Option)Securities[symbol], Time.Date).IV(price, spot, 0.0001);
        }

        /// <summary>
        /// RISK-surface IV: greeks, risk metrics and the delta hedge read this one. When a distinct
        /// `risk-surface-id` is configured it is the smoother/laggier product, so hedges do not chase
        /// execution-surface noise.
        /// </summary>
        public double MidIVSsvi(Symbol symbol, double defaultSpread = 0.005) =>
            MidIVSsviFrom(IvSurfaceSsviRisk, symbol);

        /// <summary>
        /// EXECUTION-surface IV: the pricing path (`GetSurfaceQuote`, sweep model IV/vega) reads this one.
        /// </summary>
        public double MidIVSsviExecution(Symbol symbol) =>
            MidIVSsviFrom(IvSurfaceSsviExecution, symbol);
        
        public double MidIVSsviExecution(Symbol symbol, decimal price, decimal spot) =>
            MidIVSsviFrom(IvSurfaceSsviExecution, symbol, price, spot);
        public double MidIVSsviRisk(Symbol symbol) => MidIVSsviFrom(IvSurfaceSsviRisk, symbol);

        private double MidIVSsviFrom(Dictionary<Equity, IIVSurface> surfaces, Symbol symbol)
        {
            if (symbol.SecurityType != SecurityType.Option) return 0;

            Option option = (Option)Securities[symbol];
            Equity equity = (Equity)option.Underlying;
            if (!surfaces.TryGetValue(equity, out IIVSurface ivSurface) || ivSurface is not IVSurfaceSSVI ssviSurface || !ssviSurface.IsCalibrated || !ssviSurface.HasParams(option))
            {
                return MidIV(symbol);
            }

            return ssviSurface.IV(option);
        }

        private double MidIVSsviFrom(Dictionary<Equity, IIVSurface> surfaces, Symbol symbol, decimal price, decimal spot)
        {
            if (symbol.SecurityType != SecurityType.Option) return 0;

            Option option = (Option)Securities[symbol];
            Equity equity = (Equity)option.Underlying;
            if (!surfaces.TryGetValue(equity, out IIVSurface ivSurface) || ivSurface is not IVSurfaceSSVI ssviSurface || !ssviSurface.IsCalibrated || !ssviSurface.HasParams(option))
            {
                return MidIV(symbol, price, spot);
            }

            return ssviSurface.IV(option, spot);
        }

        public Equity ToEquity(Symbol underlying) => (Equity)Securities[underlying];
        public Equity ToEquity(Option o) => (Equity)o.Underlying;
        
        public void AlertLateOrderRequests()
        {
            var lateCancelRequests = Transactions.CancelRequestsUnprocessed.Where(r => Time - r.Time > TimeSpan.FromSeconds(15));
            var lateSubmitRequests = Transactions.SubmitRequestsUnprocessed.Where(r => Time - r.Time > TimeSpan.FromMinutes(5));

            if (lateCancelRequests.Any())
            {
                Log($"{Time} AlertLateCancelRequests. Late CancelRequests: {string.Join(", ", lateCancelRequests.Select(r => r.OrderId))}");
                DiscordClient.Send($"AlertLateCancelRequests. Late CancelRequests: {string.Join(", ", lateCancelRequests.Select(r => r.OrderId))}", DiscordChannel.Emergencies, LiveMode);
            }
            if (lateSubmitRequests.Any())
            {
                Log($"{Time} AlertLateSubmitRequests. Late SubmitRequests: {string.Join(", ", lateSubmitRequests.Select(r => r.OrderId))}");
                DiscordClient.Send($"AlertLateSubmitRequests. Late SubmitRequests: {string.Join(", ", lateSubmitRequests.Select(r => r.OrderId))}", DiscordChannel.Emergencies, LiveMode);
            }
        }
        protected void ConsumeSignal()
        {
            lock (_signalQueue)
            {
                if (_signalQueue.IsEmpty) return;
                if (Transactions.CancelRequestsUnprocessed.Any() || Transactions.SubmitRequestsUnprocessed.Count() >= Cfg.MinSubmitRequestsUnprocessedBlockingSubmit)
                {
                    if (LiveMode)
                    {
                        Log($"{Time} ConsumeSignal. WAITING with signal submission: Queue Length: {_signalQueue.Count()}, " +
                        $"CancelRequestsUnprocessed: Count={Transactions.CancelRequestsUnprocessed.Count()}, LeanID={string.Join(", ", Transactions.CancelRequestsUnprocessed.Select(r => r.OrderId))}, " +
                        $"SubmitRequestsUnprocessed: Count={Transactions.SubmitRequestsUnprocessed.Count()}, LeanID={string.Join(", ", Transactions.SubmitRequestsUnprocessed.Select(r => r.OrderId))}, " +
                        $"UpdateRequestsUnprocessed: Count={Transactions.UpdateRequestsUnprocessed.Count()}");
                    }
                    AlertLateOrderRequests();
                    return;
                }

                if (_signalQueue.TryDequeue(out Signal signal))
                {
                    var sw = Stopwatch.StartNew();
                    SubmitSignal(signal);
                    Log($"{Time} ConsumeSignal. SubmitSignal {signal?.Symbol} took {sw.ElapsedMilliseconds}ms.");
                    ConsumeSignal();
                }
            }
        }
        public PositionSnap Snap(Symbol symbol)
        {
            PositionSnap lastSnap = new(this, symbol);
            if (!PositionSnaps.ContainsKey(symbol))
            {
                PositionSnaps[symbol] = new();
            }
            PositionSnaps[symbol].Add(lastSnap);
            return lastSnap;
        }
        public PositionSnap LastSnap(Symbol symbol)
        {
            return PositionSnaps.TryGetValue(symbol, out List<PositionSnap> snaps) ? snaps.Last() : Snap(symbol);
        }
        public OrderStatus OcaGroupStatus(string ocaGroup)
        {
            if (string.IsNullOrEmpty(ocaGroup))
            {
                return OrderStatus.None;
            }
            else
            {
                return Transactions.OcaGroupStatus.TryGetValue(ocaGroup, out OrderStatus status) ? status : OrderStatus.None;
            }
        }
        /// <summary>
        /// A ticket is live only if its own status is open AND its OCA group is still open.
        ///
        /// Lean learns ticket status only from the broker's order events, and IB cancels OCA
        /// siblings server-side when one leg fills — those events can be missed for a given order,
        /// leaving its ticket "Submitted" forever. The group status is updated by whichever event
        /// does arrive, so it is the reliable half: once a group is Filled/Canceled, every ticket
        /// still carrying it is dead, whatever its own status says.
        /// </summary>
        private protected bool IsLiveTicket(OrderTicket ticket) =>
            !orderFilledCanceledCancelPendingInvalid.Contains(ticket.Status)
            && !orderFilledCanceledCancelPendingInvalid.Contains(OcaGroupStatus(ticket.OcaGroup));

        public void SubmitSignal(Signal signal)
        {
            if (signal == null)
            {
                Log($"{Time} SubmitSignal: signal is null");
                return;
            }
            // Order desired tickets
            bool anyTickets = orderTickets.TryGetValue(signal?.Symbol, out List<OrderTicket> tickets) && tickets.Any(IsLiveTicket);
            if (anyTickets)
            {
                Log($"{Time} SubmitSignal: Not submitting signal={signal}, symbol={signal.Symbol} because ticketsCnt={tickets.Count}, tickets={string.Join(",", tickets.Where(IsLiveTicket))}, OcaGroupStatus={OcaGroupStatus(signal.OcaGroup)}");
                // Already have a ticket. No problem / ok.
                return;
            }

            // A closed OCA group is not a reason to drop the signal: the id is dead for the run, so
            // the signal inherits a veto that never lifts. Give it a fresh group and place the order.
            // Only a genuinely closed group is reassigned — a partially filled group is alive and
            // keeps its id, so new orders still join it.
            var inheritedStatus = OcaGroupStatus(signal.OcaGroup);
            if (orderFilledCanceledCancelPendingInvalid.Contains(inheritedStatus))
            {
                var staleGroup = signal.OcaGroup;
                signal.AssignOcaGroup(NewOcaGroupId());
                Log($"{Time} SubmitSignal: signal={signal}, symbol={signal.Symbol} inherited closed " +
                    $"OcaGroup={staleGroup} (status={inheritedStatus}); reassigned {signal.OcaGroup}.");
            }

            OrderOptionContract(signal, OrderType.Limit);
            // A new single-leg limit may complete a 2-leg COB pair; refresh combo quotes for the
            // underlying (opposite-delta pairs only). No-op when the leg is unpaired.
            Combos?.Sync(Underlying(signal.Symbol));
        }

        public int Periods(Resolution? thisResolution = null, int days = 5)
        {
            return (thisResolution ?? resolution) switch
            {
                Resolution.Daily => days,
                Resolution.Hour => (days * 24),
                Resolution.Minute => (days * 24 * 60),
                Resolution.Second => (days * 24 * 60 * 60),
                _ => 1,
            };
        }

        public decimal Spread(Symbol symbol) => Spread(Securities[symbol]);

        public decimal Spread(Security security)
        {
            return security.AskPrice - security.BidPrice;
        }

        public decimal MidPrice(Symbol symbol)
        {
            var security = Securities[symbol];
            return (security.AskPrice + security.BidPrice) / 2;
        }

        /// <summary>
        /// Size-weighted mid for a subscribed security: see <see cref="Statics.MicroPrice(decimal, decimal, decimal, decimal)"/>.
        /// </summary>
        public decimal MicroPrice(Symbol symbol)
        {
            var security = Securities[symbol];
            return Statics.MicroPrice(security.BidPrice, security.AskPrice, security.BidSize, security.AskSize);
        }

        public decimal KeepSreadPrice(Symbol symbol, OrderDirection direction)
        {
            var security = Securities[symbol];
            return direction == OrderDirection.Buy ? security.BidPrice : security.AskPrice;
        }
        public decimal CrossSreadPrice(Symbol symbol, OrderDirection direction)
        {
            var security = Securities[symbol];
            return direction == OrderDirection.Buy ? security.AskPrice : security.BidPrice;
        }

        static decimal Strike(Order o) => o.Symbol.ID.StrikePrice;

        Order NewEquityExerciseOrder(OptionExerciseOrder o)
        {
            // Get last trade for this symbol. Hacky. To avoid getting a PnL from this, but rather just modifying the quantity of an existing equity position, setting all prices to trade0.Mid0Underlying => PnLDelta 0.
            Positions.TryGetValue(Underlying(o.Symbol), out Position currentPosition);

            decimal fillPrice = currentPosition == null ? MidPrice(o.Symbol.Underlying) : currentPosition.Trade0.Mid0Underlying;
            var localTime = o.Time.ConvertFromUtc(Securities[o.Symbol].Exchange.TimeZone);
            var order = new EquityExerciseOrder(o, new OrderFillData(localTime, fillPrice, fillPrice, fillPrice, fillPrice, fillPrice, fillPrice)) // using Time instead of o.Time avoiding UTC conversion.
            {
                Status = OrderStatus.Filled,
            };
            return order;
        }
        public List<Trade> WrapToTrade(OrderEvent orderEvent)
        {
            // Apply to internal Positions and add a simulated trade setting the position quantity to zero, snapping data.

            List<Trade> newTrades = new();
            Symbol symbol = orderEvent.Symbol;

            //if (orderEvent.IsAssignment)
            //{
            //    Log($"WrapToTrade. IsAssignment: {symbol}. {orderEvent.OrderId}.");
            //    OptionExerciseOrder optionExerciseOrder = (OptionExerciseOrder)Transactions.GetOrderById(orderEvent.OrderId);
            //    Trade tradeOptionExercise = new(this, optionExerciseOrder, orderEvent);
            //    var equityExerciseOrder = NewEquityExerciseOrder(optionExerciseOrder);
            //    Trade equityExerciseTrade = new(this, equityExerciseOrder, orderEvent);
            //    newTrades.Add(tradeOptionExercise);
            //    newTrades.Add(equityExerciseTrade);
            //}
            if (symbol.SecurityType == SecurityType.Option && symbol.ID.Date <= Time.Date)  // Assignment or Exercise Option Leg or OTM Expiry
            {
                Log($"WrapToTrade. Option OptionExersiseOrder - Option Leg - IsInTheMoney={orderEvent.IsInTheMoney}: {symbol}. {orderEvent.OrderId}.");
                //OptionExerciseOrder optionExerciseOrder = (OptionExerciseOrder)Transactions.GetOrderById(orderEvent.OrderId);
                Trade tradeOptionExercise = new(this, orderEvent, orderEvent.IsInTheMoney ? orderEvent.FillQuantity : -Positions[symbol].Quantity, orderEvent.IsInTheMoney);
                newTrades.Add(tradeOptionExercise);
            }
            //else if (symbol.SecurityType == SecurityType.Option && symbol.ID.Date <= Time.Date)  // Expired OTM
            //{
            //    Log($"WrapToTrade. Option Expired OTM: {symbol}. {Portfolio[symbol].Quantity}");
            //    newTrades.Add(new(this, orderEvent, -Positions[symbol].Quantity));
            //}
            else if (symbol.SecurityType == SecurityType.Equity && Transactions.GetOrderById(orderEvent.OrderId).SecurityType == SecurityType.Option)  // Assignment Or Exercise Equity Leg
            {
                Log($"WrapToTrade. Equity OptionExersiseOrder - Equity Leg.");
                OptionExerciseOrder optionExerciseOrder = (OptionExerciseOrder)Transactions.GetOrderById(orderEvent.OrderId);
                var equityExerciseOrder = NewEquityExerciseOrder(optionExerciseOrder);
                Trade equityExerciseTrade = new(this, orderEvent, equityExerciseOrder);
                newTrades.Add(equityExerciseTrade);
            }
            else
            {
                //Log($"WrapToTrade. Neither expired not Assigned.");
                newTrades.Add(new(this, orderEvent, Transactions.GetOrderById(orderEvent.OrderId)));
            }

            foreach (Trade trade in newTrades)
            {
                if (!Trades.ContainsKey(trade.Symbol))
                {
                    Trades[trade.Symbol] = new();
                }
                Log($"Adding OrderEvent: {orderEvent.OrderId} -> Trade");
                Trades[orderEvent.Symbol].Add(trade);
            }
            return newTrades;
        }
        /// <summary>
        /// Refactor into position. This here has the risk of double-counting trades. Need to not apply when order id equal to trade0.ID.
        /// </summary>
        /// <param name="trade"></param>
        public void ApplyToPosition(List<Trade> trades)
        {
            foreach (var trade in trades)
            {
                if (trade.SecurityType == SecurityType.Option && trade.Expiry <= Time.Date)
                {
                    // Positions.Remove(trade.Symbol);
                    RemoveSecurity(trade.Symbol);
                    return;
                }

                lock (Positions)
                {
                    if (!Positions.ContainsKey(trade.Symbol))
                    {
                        // Brand new position
                        Positions[trade.Symbol] = new(null, trade, this, null, Securities[trade.Symbol].Holdings.Quantity);
                    }
                    else
                    {
                        // Trade modifies / operates on existing position.
                        Positions[trade.Symbol] = new(Positions[trade.Symbol], trade, this, null, Securities[trade.Symbol].Holdings.Quantity);
                    }
                }
            }
        }
        public void UpdateOrderFillData(OrderEvent orderEvent)
        {
            if (orderEvent.Status == OrderStatus.Filled || orderEvent.Status == OrderStatus.PartiallyFilled)
            {
                var symbol = orderEvent.Symbol;
                var security = Securities[symbol];
                var order = Transactions.GetOrderById(orderEvent.OrderId);
                if (!PriceCache.ContainsKey(symbol))
                {
                    PriceCache[symbol] = Securities[symbol].Cache.Clone();
                }
                //orderEvent.OrderFee
                OrderFillDataTN1[order.Id] = symbol.SecurityType switch
                {
                    SecurityType.Option => new OrderFillData(
                        orderEvent.UtcTime, PriceCache[symbol].BidPrice, PriceCache[symbol].AskPrice, PriceCache[symbol].Price,
                        ((Option)security).Underlying.Cache.BidPrice,
                        ((Option)security).Underlying.Cache.AskPrice,
                        ((Option)security).Underlying.Cache.Price,
                        orderEvent.OrderFee
                        ),
                    _ => new OrderFillData(Time, PriceCache[symbol].BidPrice, PriceCache[symbol].AskPrice, PriceCache[symbol].Price, fee: orderEvent.OrderFee) // Time is off.
                };
            }
        }

        public bool IsEventNewQuote(Symbol symbol)
        {
            // called in Consolidator AND OnData. Should cache result at timestamp, update PriceCache and read here from cache.
            if (!PriceCache.TryGetValue(symbol, out SecurityCache cache))
            {
                return false;
            }
            var security = Securities[symbol];
            return cache.BidPrice != security.BidPrice ||
                cache.AskPrice != security.AskPrice;
        }

        public bool OptionIsTradeable(Option o)
        {
            return o.IsTradable && (
                    // to be review with Gamma hedging. Selling option at ultra-high, near-expiry IVs with great gamma hedge could be extra profitable.
                    (o.Symbol.ID.Date - Time.Date).Days > 1  //  Currently unable to handle the unpredictable underlying dynamics in between option epiration and ITM assignment.
                    && !o.Symbol.IsCanonical()
                    && o.BidPrice != 0
                    && o.AskPrice != 0

                    // price is not stale. Bit inefficient here. May rather have an indicator somewhere.
                    //&& PriceCache.ContainsKey(o.Symbol)
                    //&& PriceCache[o.Symbol].GetData().EndTime > Time - TimeSpan.FromMinutes(5)

                    //&& IsLiquid(o.Symbol, 5, Resolution.Daily)
                    //&& o.Symbol.ID.StrikePrice >= MidPrice(o.Symbol.Underlying) * (Cfg.ScopeContractStrikeOverUnderlyingMinSignal)
                    //&& o.Symbol.ID.StrikePrice <= MidPrice(o.Symbol.Underlying) * (Cfg.ScopeContractStrikeOverUnderlyingMaxSignal)
                    //&& (
                    //    ((Option)o).GetPayOff(MidPrice(o.Symbol.Underlying)) < Cfg.ScopeContractMoneynessITM * MidPrice(o.Symbol.Underlying) || (
                    //        orderTickets.ContainsKey(o.Symbol) &&
                    //        orderTickets[o.Symbol].Count > 0 &&
                    //        ((Option)o).GetPayOff(MidPrice(o.Symbol.Underlying)) < (Cfg.ScopeContractMoneynessITM + 0.05m) * MidPrice(o.Symbol.Underlying)
                    //    )
                    //)
                    && !liquidateTicker.Contains(o.Symbol.Underlying.Value)  // No new orders, Function oppositeOrder & hedger handle slow liquidation at decent prices.
                                                                             //&& IVSurfaceRelativeStrikeBid[Underlying(o.Symbol)].IsReady(o.Symbol)
                                                                             //&& IVSurfaceRelativeStrikeAsk[Underlying(o.Symbol)].IsReady(o.Symbol)
                                                                             //&& symbol.ID.StrikePrice > 0.05m != 0m;  // Beware of those 5 Cent options. Illiquid, but decent high-sigma underlying move protection.
                );
        }


        public bool ContractScopedForNewPosition(Option o)
        {
            Equity equity = ToEquity(o);

            // Same class of bug as the OnData indexer: ActiveRegimes is filled by a 1-minute schedule, so
            // the FIRST signal pass of the session had no entry and this bare indexer threw — surfacing as
            // "RunSignals(NET): scope capture failed: The given key 'NET' was not present in the dictionary".
            if (!ActiveRegimes.TryGetValue(equity, out HashSet<MarketRegime> regimes) || regimes == null)
            {
                regimes = GetMarketRegimes(equity.Symbol);
            }
            if (!regimes.Any()) return false;

            return OptionIsTradeable(o)
                && (  // Exiting after earnings
                    regimes.Contains(MarketRegime.PostEarningsRelease) &&
                    !(o.Symbol.ID.Date <= Time.Date)
                    && Portfolio[o.Symbol].Quantity != 0  // Need to exit eventually
                    // Theta profile: exit only what a book actually asks us to exit. With no target
                    // entry the contract must never trade - and it must never be read as a zero target
                    // either, which would turn "no book yet" into "flatten the position".
                    && (!UseThetaProfile(equity.Symbol) || TargetHoldings.ContainsKey(o.Symbol))
                )
                // Theta profile: a target book is an instruction to TRADE, not just to exit. Without
                // this branch a flat book (AMAT NoHoldings 2026-08-17) scoped nothing at all: every
                // contract failed Portfolio[].Quantity != 0, so the shipped book was never acted on.
                || (UseThetaProfile(equity.Symbol)
                    && TargetHoldings.TryGetValue(o.Symbol, out decimal thetaTarget)
                    && thetaTarget != Portfolio[o.Symbol].Quantity)
                || ManualOrderInstructionBySymbol.ContainsKey(o.Symbol.Value)  // from config
                || (beforeEarnings.Intersect(regimes).Any() && TargetHoldings.ContainsKey(o.Symbol))
                || (regimes.Contains(MarketRegime.PreEarningsReleaseBeforeMarketClose) && RiskScenarioHandler.TradableOptions.ContainsKey(equity) && RiskScenarioHandler.TradableOptions[equity].Contains(o));
        }

        public void SetActiveMarketRegimes()
        {
            if (IsWarmingUp) return;

            foreach (var underlying in equities)
            {
                if (IsMyMarketOpen(underlying, OffsetToMarketOpen))
                {
                    var regimes = GetMarketRegimes(underlying);
                    Equity equity = ToEquity(underlying);
                    if ((ActiveRegimes.TryGetValue(equity, out HashSet<MarketRegime> activeRegimes) && !activeRegimes.SetEquals(regimes)) || activeRegimes == null)
                    {
                        ActiveRegimes[equity] = regimes;
                        MarketRegimesChangeEventHandler?.Invoke(this, new MarketRegimesChangeEventArgs(underlying, regimes));
                    }
                    ActiveRegimes[equity] = regimes;
                }
            }
        }

        public HashSet<MarketRegime> GetMarketRegimes(Symbol underlying)
        {
            // Towards end of day, go delta neutral wit options only. Reduce abs. equity position. A regime, not just exterior but still..
            // bool isReducingAbsEquityPosition = IsReducingAbsEquityPosition(qr.Underlying);
            HashSet<MarketRegime> regimes = new();

            if (IsPreparingEarningsRelease(underlying))
            {
                if (TimeToMarketClose(underlying).TotalMinutes < Cfg.MinutesBeforeCloseIsPreEarningsReleaseEOD)
                {
                    regimes.Add(MarketRegime.PreEarningsReleaseBeforeMarketClose);
                }
                else
                {
                    regimes.Add(MarketRegime.PreEarningsRelease);
                }
            }
            else if (IsPostEarningsReleaseWindow(underlying))
            {
                regimes.Add(MarketRegime.PostEarningsRelease);
            }

            return regimes;
        }

        /// <summary>
        /// Signals. Securities where we assume risk. Not necessarily same as positions or subscriptions.
        ///
        /// Synchronous path: capture the scope on THIS thread, compute inline, return the signals.
        /// <see cref="RunSignals"/> uses the same three steps so the compute step can move off-thread.
        /// </summary>
        public List<Signal> GetDesiredOrders(Symbol underlying)
        {
            var scope = CaptureScope(underlying);
            if (scope == null) return new();

            var batch = ComputeSignals(underlying, scope, MinUtility(underlying), Time);
            LogSignalBatch(batch);
            return batch.Signals;
        }

        private double MinUtility(Symbol underlying) =>
            Cfg.MinUtility.TryGetValue(underlying.Value, out double configured) ? configured : Cfg.MinUtility[CfgDefault];

        /// <summary>
        /// Snapshot of the option scope, taken ON THE ALGORITHM THREAD. Everything the utility loop
        /// needs from live state is resolved here — the scoped set, the side gates, the quantities
        /// and the prices — so the worker never enumerates Securities, evaluates a regime gate or
        /// scans order tickets while OnData may be adding contracts.
        /// </summary>
        private List<ScopedOption> CaptureScope(Symbol underlying)
        {
            Equity equity = ToEquity(underlying);
            if (!IvSurfaceSsviExecution.ContainsKey(equity))
            {
                Log($"{Time} GetDesiredOrders: {underlying} execution IV surface not ready.");
                return null;
            }

            var scope = new List<ScopedOption>();
            foreach (Security security in Securities.Values)
            {
                if (security.Type != SecurityType.Option) continue;
                var option = (Option)security;
                if (option.Underlying.Symbol != underlying) continue;
                if (!ContractScopedForNewPosition(option)) continue;

                // Pick the side BEFORE building the utilities. Constructing one costs its whole
                // greek vector; the delta-hedge gate already knows which direction reduces risk (a
                // sign test on delta against the portfolio's), so when a hedge is in progress only
                // one side is built instead of both — halving the loop's pricer work.
                bool sellAllowed = IfFilledDecreasesEquityHedgeOrderSize(option.Symbol, OrderDirection.Sell);
                bool buyAllowed = IfFilledDecreasesEquityHedgeOrderSize(option.Symbol, OrderDirection.Buy);
                if (!sellAllowed && !buyAllowed) continue;

                scope.Add(new ScopedOption(option, sellAllowed, buyAllowed,
                    sellAllowed ? SignalQuantity(option.Symbol, OrderDirection.Sell) : 0m,
                    buyAllowed ? SignalQuantity(option.Symbol, OrderDirection.Buy) : 0m));
            }
            return scope;
        }

        /// <summary>
        /// The utility loop. Safe off the algorithm thread: it reads the captured scope plus numeric
        /// market data, and fans out per contract — each option's IV→greeks chain is serial, but
        /// contracts are independent, so K workers keep K requests in flight against the pricer.
        /// </summary>
        private SignalBatch ComputeSignals(Symbol underlying, List<ScopedOption> scope, double minUtility,
            DateTime capturedAt)
        {
            var batch = new SignalBatch
            {
                Underlying = underlying,
                CapturedTicks = Stopwatch.GetTimestamp(),
                CapturedUtc = DateTime.UtcNow,
                CapturedAt = capturedAt,
                OptionCount = scope.Count,
            };

            // Bounded by the admission budget — offering more than the pricer's worker count only
            // deepens its queue. Two pool threads are left free because each worker blocks on its
            // reply (sync GetResult) and the TCS continuations need a thread to complete on.
            int parallelism = Math.Max(1, Math.Min(
                Math.Min(scope.Count, pricer?.Budget.Capacity ?? Environment.ProcessorCount),
                Math.Max(2, Environment.ProcessorCount - 2)));
            batch.Parallelism = parallelism;

            var outcome = new Signal[scope.Count];
            long soloTicks = 0;
            int optionErrors = 0;
            var errorSamples = new System.Collections.Concurrent.ConcurrentQueue<string>();

            var sw = Stopwatch.StartNew();
            System.Threading.Tasks.Parallel.For(0, scope.Count,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = parallelism },
                i =>
                {
                    // The caller tag is thread-static, so it must be set ON the worker thread;
                    // a Scope around the whole loop would tag only the calling thread.
                    using (PricingCallSite.Scope("UtilityLoop"))
                    {
                        long t0 = Stopwatch.GetTimestamp();
                        try
                        {
                            outcome[i] = Evaluate(scope[i], minUtility);
                        }
                        catch (Exception ex)
                        {
                            // ONE contract's pricing failure must not abort the pass, and must
                            // never reach the caller: Parallel.For aggregates and rethrows, which
                            // killed a backtest on 2026-10-30 when a socket send failed.
                            System.Threading.Interlocked.Increment(ref optionErrors);
                            if (errorSamples.Count < 3) errorSamples.Enqueue($"{scope[i].Symbol}: {ex.Message}");
                        }
                        System.Threading.Interlocked.Add(ref soloTicks, Stopwatch.GetTimestamp() - t0);
                    }
                });
            sw.Stop();

            batch.ComputeMs = sw.Elapsed.TotalMilliseconds;
            batch.SerialMs = soloTicks * 1000.0 / Stopwatch.Frequency;
            batch.Errors = optionErrors;
            batch.ErrorSample = errorSamples.Count == 0 ? null : string.Join("; ", errorSamples);
            for (int i = 0; i < outcome.Length; i++)
            {
                if (outcome[i] != null) batch.Signals.Add(outcome[i]);
            }
            return batch;
        }

        /// <summary>One contract's two utilities. Reads the captured scope only — no live gates.</summary>
        private Signal Evaluate(ScopedOption scoped, double minUtility)
        {
            // BuySell Distinction is insufficient. Scenario: We are delta short, gamma long. Would only want to buy/sell options reducing both, unless the utility is calculated better to compare weight 
            // beneficial risk and detrimental risk against each other. That's what the RiskDiscounts are for.
            IUtilityOrder utilSell = scoped.SellAllowed
                ? CreateUtility(scoped.Option, scoped.QuantitySell, scoped.AskPrice)
                : null;
            IUtilityOrder utilBuy = scoped.BuyAllowed
                ? CreateUtility(scoped.Option, scoped.QuantityBuy, scoped.BidPrice)
                : null;

            // ── theta profile: the Mind target is the instruction ────────────────
            // Trade the difference to the target, whatever the utilities say. The per-leg utility
            // loop is what drifted the book away from the target within minutes of applying it
            // (2026-08-17: vega +52.8 returned, -60.5 held), which made a backtest incomparable
            // with the research walk. Direction comes from the target; the size comes from
            // QuantityToTargetHolding (and its delta cap) in SignalQuantity.
            if (UseThetaProfile(Underlying(scoped.Symbol)) && TargetHoldings.ContainsKey(scoped.Symbol))
            {
                decimal toTarget = QuantityToTargetHolding(scoped.Symbol);
                if (toTarget == 0) return null;
                if (toTarget > 0 && utilBuy != null)
                {
                    UtilityTelemetry.Emit(utilBuy, Cfg.OtelUtilityMetrics);
                    return new Signal(scoped.Symbol, OrderDirection.Buy, utilBuy);
                }
                if (toTarget < 0 && utilSell != null)
                {
                    UtilityTelemetry.Emit(utilSell, Cfg.OtelUtilityMetrics);
                    return new Signal(scoped.Symbol, OrderDirection.Sell, utilSell);
                }
                // Target side not quotable this pass: do NOT substitute a utility trade.
                return null;
            }

            // UtilNo is a VETO, not a summand: no target entry (or a target the order would move away
            // from) means the contract must not trade, whatever the gamma/capital/equity terms say.
            // Without this a large positive term outvoted the -2000 and the algo traded a book it had
            // no target for (AMAT 2026-08-14: buy-backs with no TargetPortfolio behind them).
            if (utilSell != null && utilSell.UtilityTargetHoldings <= UtilityOrderBase.UtilNo) utilSell = null;
            if (utilBuy != null && utilBuy.UtilityTargetHoldings <= UtilityOrderBase.UtilNo) utilBuy = null;

            if (utilSell != null && utilSell.Utility >= minUtility &&
                (utilBuy == null || utilSell.Utility >= utilBuy.Utility))
            {
                UtilityTelemetry.Emit(utilSell, Cfg.OtelUtilityMetrics);
                return new Signal(scoped.Symbol, OrderDirection.Sell, utilSell);
            }
            if (utilBuy != null && utilBuy.Utility >= minUtility &&
                (utilSell == null || utilBuy.Utility > utilSell.Utility))
            {
                UtilityTelemetry.Emit(utilBuy, Cfg.OtelUtilityMetrics);
                return new Signal(scoped.Symbol, OrderDirection.Buy, utilBuy);
            }
            return null;
        }

        /// <summary>
        /// All per-pass logging, on the algorithm thread. The three StatsSinceLast calls reset their
        /// baselines while formatting, so they must never run on a worker (two passes would split
        /// one interval between them) — that is why this is separate from ComputeSignals.
        /// </summary>
        private void LogSignalBatch(SignalBatch batch)
        {
            Symbol underlying = batch.Underlying;
            double avgOptionMs = batch.OptionCount > 0 ? batch.SerialMs / batch.OptionCount : 0;
            var attributes = new[]
            {
                new KeyValuePair<string, object>("underlying", underlying.Value),
                new KeyValuePair<string, object>("parallelism", (double)batch.Parallelism),
                new KeyValuePair<string, object>("options", (double)batch.OptionCount),
            };
            // Total wall time AND per-option cost: the pair is what shows whether the fan-out
            // actually overlapped work (serial-equivalent >> loop means it did).
            QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.utility.loop_ms", batch.ComputeMs, attributes);
            QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.utility.option_ms", avgOptionMs, attributes);
            QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.utility.loop_serial_ms", batch.SerialMs, attributes);
            Log($"{batch.CapturedAt} GetDesiredOrders: {underlying}. Utility loop over {batch.OptionCount} options took {batch.ComputeMs:0}ms " +
                $"(avg={avgOptionMs:0.0}ms/option, serial-equivalent={batch.SerialMs:0}ms, parallelism={batch.Parallelism}, " +
                $"speedup={batch.Speedup:0.0}x).");

            Log($"{Time} GetDesiredOrders: {underlying}. RustPricing since last report (run totals in brackets): {RustPricingPool.StatsSinceLast()}");

            // Always printed: which caller spends the pricer budget.
            Log($"{Time} GetDesiredOrders: {underlying}. Pricing by caller since last report: {PricingCallSite.StatsSinceLast()}");
            Log($"{Time} GetDesiredOrders: {underlying}. UtilityCache since last report: {UtilityCacheStatsSinceLast()}");

            var filteredSignals = batch.Signals.Where(s => s.Symbol.Underlying == underlying).ToList();
            Log($"{Time}, topic=SIGNALS, " +
                $"#Underlying={underlying}, " +
                $"#Symbols={filteredSignals.Select(s => s.Symbol).Distinct().Count()}, " +
                $"#Signals={filteredSignals.Count}, " +
                $"#BuyCalls={filteredSignals.Where(s => s.OrderDirection == OrderDirection.Buy && s.Symbol.ID.OptionRight == OptionRight.Call).Count()}, " +
                $"#SellCalls={filteredSignals.Where(s => s.OrderDirection == OrderDirection.Sell && s.Symbol.ID.OptionRight == OptionRight.Call).Count()}, " +
                $"#BuyPuts={filteredSignals.Where(s => s.OrderDirection == OrderDirection.Buy && s.Symbol.ID.OptionRight == OptionRight.Put).Count()}, " +
                $"#SellPuts={filteredSignals.Where(s => s.OrderDirection == OrderDirection.Sell && s.Symbol.ID.OptionRight == OptionRight.Put).Count()}");

            Log($"{Time}, topic=# UNPROCESSED, " +
                    $"# SubmitRequests={Transactions.SubmitRequestsUnprocessed.Count()}, " +
                    $"# UpdateRequests={Transactions.UpdateRequestsUnprocessed.Count()}, " +
                    $"# CancelRequests={Transactions.CancelRequestsUnprocessed.Count()}");
        }
        
        /// <summary>
        /// Bid and ask implied vols for one contract. Two modes, per underlying (<c>BidAskIvMode</c>):
        ///   "invert" — solve each side of the quote. Exact; what attribution has always used.
        ///   "vega"   — take the risk-surface σ and shift it by ∓ halfspread / vega. One greek instead of
        ///              two full inversions (each ~19 FD solves), which is the backtest cost driver.
        /// Attribution then decomposes PnL in surface-σ space rather than in inverted-quote space: a
        /// labelling difference, not a PnL difference, and it falls back to inversion whenever σ or vega
        /// is unusable.
        /// </summary>
        public (double Bid, double Ask) BidAskIV(Symbol symbol)
        {
            if (symbol.SecurityType != SecurityType.Option)
            {
                return (0, 0);
            }

            Option option = (Option)Securities[symbol];
            OptionContractWrap ocw = OptionContractWrap.E(this, option, Time.Date);
            decimal midUnderlying = MidPrice(Underlying(symbol));

            string mode = Cfg.BidAskIvMode != null && Cfg.BidAskIvMode.TryGetValue(Underlying(symbol).Value, out string configured) ? configured
                : Cfg.BidAskIvMode != null && Cfg.BidAskIvMode.TryGetValue(CfgDefault, out configured) ? configured
                : "invert";

            if (string.Equals(mode, "vega", StringComparison.OrdinalIgnoreCase))
            {
                using (PricingCallSite.Scope("Attribution:vega"))
                {
                    double sigma = MidIVSsviRisk(symbol);
                    double vega = ocw.Vega(sigma);
                    double halfSpread = (double)(option.AskPrice - option.BidPrice) / 2.0;
                    if (double.IsFinite(sigma) && sigma > 0 && double.IsFinite(vega) && vega > 0 && halfSpread >= 0)
                    {
                        double shift = halfSpread / vega;
                        return (Math.Max(0, sigma - shift), sigma + shift);
                    }
                }
            }

            using (PricingCallSite.Scope("Attribution:invert"))
            {
                return (ocw.IV(option.BidPrice, midUnderlying, OptionContractWrap.Accuracy),
                        ocw.IV(option.AskPrice, midUnderlying, OptionContractWrap.Accuracy));
            }
        }

        public decimal InitialMargin()
        {
            if (LiveMode)
            {
                return Portfolio.MarginMetrics.FullInitMarginReq;
            }
            else
            {
                return Portfolio.TotalMarginUsed / 5;  // IB's Portfolio Margining requires a much lower margin.
            }
        }

        /// <summary>
        /// May rather need to become a manager class.Instead of checking all orderTickets, pick from sets of active OCA groups.
        /// </summary>
        /// <param name="signals"></param>
        /// <param name="ticketsWithOCAGroupsToReuse"></param>
        /// <returns></returns>
        public IEnumerable<Signal> AssignOCAGroups(IEnumerable<Signal> signals, List<OrderTicket> ticketsWithOCAGroupsToReuse)
        {
            if (!signals.Any()) return signals;

            Dictionary<(Symbol, int), string> ocaGroupByUnderlyingDelta = new();

            // Use the remaining tickets as source for OCA groups.
            foreach (OrderTicket t in ticketsWithOCAGroupsToReuse)
            {
                // Never adopt a ticket whose group is closed, and never adopt a dead ticket: once
                // Lean marks a group Canceled/Filled the id is dead for the rest of the run, so
                // seeding from a ticket that still carries it poisons every later signal.
                if (!IsLiveTicket(t))
                {
                    continue;
                }

                Symbol ticketUnderlying = Underlying(t.Symbol);
                decimal spot = MidPrice(ticketUnderlying);
                double delta = OptionContractWrap.E(this, (Option)Securities[t.Symbol], Time.Date)
                    .Delta(MidIVSsviRisk(t.Symbol), spot);
                if (!double.IsFinite(delta)) continue;

                // Group by the delta the fill would add to the book: buying a +0.5 call and
                // selling the same call move portfolio delta in opposite directions.
                var key = (t.Symbol.Underlying, Math.Sign(delta * (double)t.Quantity));
                if (ocaGroupByUnderlyingDelta.ContainsKey(key)) continue;
                ocaGroupByUnderlyingDelta[key] = t.OcaGroup;
            }

            foreach (Signal s in signals)
            {
                decimal spot = MidPrice(Underlying(s.Symbol));
                double delta = OptionContractWrap.E(this, (Option)Securities[s.Symbol], Time.Date)
                    .Delta(MidIVSsviRisk(s.Symbol), spot);
                // Quantity is signed on the utility order (negative for a sell), so this is the
                // delta the fill would add to the book.
                int deltaSign = double.IsFinite(delta) && s.UtilityOrder != null
                    ? Math.Sign(delta * (double)s.UtilityOrder.Quantity)
                    : 0;
                var key = (Underlying(s.Symbol), deltaSign);
                if (!ocaGroupByUnderlyingDelta.ContainsKey(key))
                {
                    ocaGroupByUnderlyingDelta[key] = NewOcaGroupId();
                }
                s.AssignOcaGroup(ocaGroupByUnderlyingDelta[key]);
            }

            return signals;
        }

        /// <summary>
        /// Bounds the per-symbol order-ticket lists.
        ///
        /// Terminal tickets are history (the order-event writers persist them), but `orderTickets`
        /// was never pruned: a multi-hour run accumulated every ticket it ever submitted — 7.8 GB
        /// RSS measured on 2026-10-21 — and the cancel tag built from the still-live ones grew with
        /// it until StreamWriter.WriteLine threw OverflowException. Keep the newest
        /// <see cref="MaxTicketsPerSymbol"/> tickets per symbol, always keeping live ones.
        /// </summary>
        private void PruneOrderTickets()
        {
            lock (orderTickets)
            {
                foreach (var kvp in orderTickets)
                {
                    var list = kvp.Value;
                    if (list.Count <= MaxTicketsPerSymbol) continue;
                    var live = list.Where(t => !orderFilledCanceledCancelPendingInvalid.Contains(t.Status)).ToList();
                    var terminalRoom = Math.Max(0, MaxTicketsPerSymbol - live.Count);
                    var terminal = list
                        .Where(t => orderFilledCanceledCancelPendingInvalid.Contains(t.Status))
                        .OrderByDescending(t => t.Time)
                        .Take(terminalRoom);
                    var kept = live.Concat(terminal).OrderBy(t => t.Time).ToList();
                    list.Clear();
                    list.AddRange(kept);
                }
            }
        }

        /// <summary>
        /// Cancels undesired orders, places desired orders. In a separate thread, because would only want to place new orders, once all cancelations have been confirmed and order placement will be done in batches to not have tickets dangling in processing/unprocessed state.
        /// </summary>
        public void HandleDesiredOrders(IEnumerable<Signal> signals)
        {
            PruneOrderTickets();
            foreach (var group in signals.GroupBy(s => s.Symbol.Underlying))
            {
                // Cancel any undesired option ticket.
                var underlying = group.Key;
                var symbolDirectionToOrder = group.Select(s => (s.Symbol, s.OrderDirection)).ToList();

                // Best-effort observation channel for broker-ibkr combo discovery. Encapsulated
                // separately so it can be removed or disabled without touching order handling.
                PublishTargetOptionLegs(underlying, symbolDirectionToOrder);

                List<OrderTicket> liveTickets = orderTickets.ToList().
                    Where(kvp => kvp.Key.SecurityType == SecurityType.Option && kvp.Key.Underlying == underlying).
                    SelectMany(kvp => kvp.Value).
                    Where(IsLiveTicket).
                    ToList();

                var ticketsToCancel = liveTickets.Where(t => !symbolDirectionToOrder.Contains((t.Symbol, Num2Direction(t.Quantity)))).ToList();
                if (ticketsToCancel.Any())
                {
                    // The tag goes into a log line: cap the id list. Building it from every live
                    // ticket made the line grow with the run until StreamWriter.WriteLine threw
                    // OverflowException (2026-10-21, a multi-hour run with an unpruned ticket list).
                    const int maxIdsInTag = 20;
                    var ids = ticketsToCancel.Select(t => t.OrderId).ToList();
                    var orderIDs = string.Join(", ", ids.Take(maxIdsInTag));
                    if (ids.Count > maxIdsInTag)
                    {
                        orderIDs += $", …(+{ids.Count - maxIdsInTag} more)";
                    }
                    string tag = $"HandleDesiredOrders. Canceling {ticketsToCancel.Count} tickets: {orderIDs}";
                    ticketsToCancel.ForEach(t => Cancel(t, tag));
                }
                List<OrderTicket> remainingLiveTickets = liveTickets.Where(t => !ticketsToCancel.Contains(t)).ToList();

                // Order by OVERALL utility, not UtilityMargin: UtilityMargin returned a hard-coded 0 for
                // every order (see GetUtilityMargin), so this sort was a no-op and the Take() below kept
                // an arbitrary subset — liquid ATM contracts won by default while wing protection lagged.
                IEnumerable<Signal> signalByUnderlying = group.OrderByDescending(g => g.UtilityOrder.Utility);
                // Pick only the n best orders because othrewise too risky
                signalByUnderlying = signalByUnderlying.Take(Cfg.MaxDesiredOrders);

                // Keep the signal in the cancel pass above, but never submit a duplicate: skip a
                // symbol that has a live ticket, and one that has an order in the transaction
                // handler (restored from the broker, so never registered by StoreOrderTicket).
                IEnumerable<Symbol> remainingLiveSymbols = liveTickets.Select(t => t.Symbol);
                signalByUnderlying = signalByUnderlying.Where(s =>
                    !remainingLiveSymbols.Contains(s.Symbol) &&
                    !Transactions.GetOpenOrders(s.Symbol).Any()).ToList();

                signalByUnderlying = AssignOCAGroups(signalByUnderlying, remainingLiveTickets);

                AddSignals(signalByUnderlying);
                // Single-leg orders are now queued/submitted; ComboQuoter builds or refreshes COB
                // combo limits from those live leg limits. If AddSignals was blocked, the
                // post-submit hook in SubmitSignal/UpdateLimitPrice will retry on the next event.
                Combos?.Sync(underlying);
            }
        }

        public string NewOcaGroupId()
        {
            return $"oco-{Time:yyMMddHHmmss}-{ocaGroupId++}";
        }

        /// <summary>
        /// Creates the optional target-option-leg mirror. Live-only and gated by
        /// <c>target-option-legs-enabled</c> (default true); failures are logged and ignored.
        /// </summary>
        protected void InitializeTargetOptionLegPublisher(
            string host,
            int port,
            string user,
            string password,
            string virtualHost,
            string exchange)
        {
            try
            {
                if (!LiveMode)
                {
                    return;
                }
                if (!Config.GetBool("target-option-legs-enabled", true))
                {
                    Log($"{Time} TargetOptionLegPublisher: disabled (target-option-legs-enabled=false).");
                    return;
                }
                string container = Environment.GetEnvironmentVariable("CONTAINER_NAME");
                string source = string.IsNullOrWhiteSpace(container)
                    ? $"lean/{Environment.MachineName}"
                    : $"lean/{container.Trim()}";
                _targetOptionLegPublisher = new TargetOptionLegPublisher(
                    host,
                    port,
                    user,
                    password,
                    virtualHost,
                    exchange,
                    source,
                    message => Log($"{Time} TargetOptionLegPublisher: {message}"));
                Log($"{Time} TargetOptionLegPublisher: initialized exchange={exchange} vhost={virtualHost} source={source}.");
            }
            catch (Exception error)
            {
                Log($"{Time} TargetOptionLegPublisher: initialization skipped — {error.Message}");
                _targetOptionLegPublisher = null;
            }
        }

        /// <summary>
        /// Queues the currently desired option contracts for one underlying. Takes only
        /// (contract symbol, Buy/Sell) and maps the side to +1/-1. Never blocks and never
        /// throws into the signal/order path.
        /// </summary>
        private void PublishTargetOptionLegs(
            Symbol underlying,
            IEnumerable<(Symbol Symbol, OrderDirection Direction)> legs)
        {
            var publisher = _targetOptionLegPublisher;
            if (publisher == null)
            {
                return;
            }

            try
            {
                string underlyingKey = underlying?.Value;
                if (string.IsNullOrWhiteSpace(underlyingKey))
                {
                    return;
                }

                var payload = new List<(string Symbol, int Side)>();
                if (legs != null)
                {
                    foreach (var (symbol, direction) in legs)
                    {
                        if (symbol == null || symbol.SecurityType != SecurityType.Option)
                        {
                            continue;
                        }
                        int side = direction == OrderDirection.Buy ? 1
                            : direction == OrderDirection.Sell ? -1
                            : 0;
                        if (side == 0)
                        {
                            continue;
                        }
                        string brokerSymbol = "O:" + symbol.Value.Replace(" ", string.Empty).ToUpperInvariant();
                        payload.Add((brokerSymbol, side));
                    }
                }
                publisher.Publish(underlyingKey, payload);
            }
            catch (Exception error)
            {
                // Best-effort telemetry path: log and ignore, never disturb order flow.
                Log($"{Time} PublishTargetOptionLegs({underlying?.Value}): skipped — {error.Message}");
            }
        }
        public void RunSignals()
        {
            var underlyings = Securities.Values.Where(s => s.Type == SecurityType.Option).Select(s => s.Symbol.Underlying).Distinct().ToList();
            foreach (Symbol underlying in underlyings)
            {
                RunSignals(underlying);
            }
        }

        /// <summary>
        /// Event driven: On MarketOpen ok, OnFill ok. On underlying moves 0.1% ok. at least every x 5mins.
        ///
        /// Launcher only. It validates cheap state, captures the option scope ON THIS THREAD and
        /// either runs the pass inline (backtest) or hands it to the underlying's worker (live).
        /// Order submission happens in <see cref="ApplySignals"/>, on the algorithm thread.
        /// </summary>
        public void RunSignals(Symbol symbol)
        {
            Symbol underlying = Underlying(symbol);

            if (IsWarmingUp ||
                !IsMyMarketOpen(underlying) ||
                Time.TimeOfDay <= mmWindow.Start ||
                Time.TimeOfDay >= mmWindow.End ||
                !Cfg.Ticker.Contains(underlying.Value)
                )
            {
                return;
            }

            if (IsInNoThetaQuotingPeriod(underlying))
            {
                LogOncePerDay($"NoThetaQuoting:RunSignals:{underlying.Value}",
                    $"{Time} RunSignals: {underlying} skipped — NoThetaQuotingPeriods blackout " +
                    "(theta option quoting offline).");
                return;
            }
            if (IsOfiBurstOffline(underlying))
            {
                LogOfiBlocked(underlying, "RunSignals");
                return;
            }

            bool skipRunSignals = Cfg.SkipRunSignals.TryGetValue(underlying.Value, out skipRunSignals) ? skipRunSignals : Cfg.SkipRunSignals[CfgDefault];
            if (skipRunSignals)
            {
                // Do NOT touch SignalsLastRun here: OnData reads it as a plain indexer, and removing the
                // entry is what produced KeyNotFoundException 'NET' on the next tick.
                LogOncePerDay($"SkipRunSignals:{underlying.Value}",
                    $"{Time} RunSignals: {underlying} skipped — SkipRunSignals is true (option trading disabled, equity hedging unaffected).");
                return;
            }

            // Per-underlying single-flight gate. A second request while a pass is in flight is
            // dropped with a log — same scope, and its result would only duplicate submissions.
            if (!SignalRunner.TryAcquire(underlying))
            {
                SignalRunner.CountSkipped();
                Log($"{Time} RunSignals. underlying={underlying}. A signal pass is already running — skipping this request.");
                return;
            }

            List<ScopedOption> scope;
            DateTime capturedAt = Time;
            try
            {
                Log($"{Time} RunSignals. underlying={underlying}");
                scope = CaptureScope(underlying);   // MAIN THREAD — see ScopedOption
            }
            catch (Exception ex)
            {
                SignalRunner.Release(underlying);
                Error($"RunSignals({underlying}): scope capture failed: {ex.Message}");
                return;
            }

            if (scope == null || scope.Count == 0)
            {
                SignalsLastRun[underlying] = Time;
                SignalRunner.Release(underlying);
                return;
            }

            double minUtility;
            try
            {
                minUtility = MinUtility(underlying);
            }
            catch (Exception ex)
            {
                SignalRunner.Release(underlying);
                Error($"RunSignals({underlying}): config lookup failed: {ex.Message}");
                return;
            }

            if (!AsyncSignals)
            {
                // Backtest: identical code path, inline — deterministic, still fanned out per contract.
                // Release in finally: ComputeSignals sits outside ApplySignals' own try/catch, so a
                // throw there would otherwise leave the single-flight gate acquired forever and every
                // later pass for this underlying would be skipped.
                try
                {
                    ApplySignals(ComputeSignals(underlying, scope, minUtility, capturedAt));
                }
                finally
                {
                    SignalRunner.Release(underlying);
                }
                return;
            }

            if (!SignalRunner.Launch(underlying, () => ComputeSignals(underlying, scope, minUtility, capturedAt)))
            {
                SignalRunner.Release(underlying);
            }
        }

        /// <summary>
        /// Applies one completed pass on the ALGORITHM THREAD: re-validate what can have changed
        /// since the scope was captured, then submit. Order submission, OCA assignment and ticket
        /// bookkeeping all live below this point and must never run on a worker.
        /// </summary>
        public void ApplySignals(SignalBatch batch)
        {
            Symbol underlying = batch.Underlying;
            try
            {
                if (batch.Error != null)
                {
                    Error($"RunSignals({underlying}): background pass failed: {batch.Error.Message}");
                    return;
                }

                LogSignalBatch(batch);

                var keep = new List<Signal>(batch.Signals.Count);
                int stale = 0;
                foreach (Signal signal in batch.Signals)
                {
                    if (SignalStillValid(signal, batch)) keep.Add(signal);
                    else stale++;
                }

                double ageMs = batch.StalenessMs(LiveMode, Time);
                double wallMs = batch.WallAgeMs;
                var attributes = new[] { new KeyValuePair<string, object>("underlying", underlying.Value) };
                QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.signals.pass_ms", batch.ComputeMs, attributes);
                QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.signals.apply_delay_ms", ageMs, attributes);
                QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.signals.apply_wall_ms", wallMs, attributes);
                QuantConnect.Logging.OpenTelemetryLogHandler.Metric("lean.signals.stale", stale, attributes);
                Log($"{Time} ApplySignals. underlying={underlying}. #Signals={batch.Signals.Count} #Applied={keep.Count} " +
                    $"#Stale={stale} age={ageMs:0}ms wall={wallMs:0}ms at={batch.CapturedUtc:HH:mm:ss.fff} compute={batch.ComputeMs:0}ms speedup={batch.Speedup:0.0}x" +
                    (batch.Errors > 0 ? $" #Errors={batch.Errors} ({batch.ErrorSample})" : ""));

                if (keep.Count > 0)
                {
                    HandleDesiredOrders(keep);
                }
                else
                {
                    // No desired orders remain for this underlying: clear its target-leg snapshot
                    // so the observer stops keeping combos alive for it.
                    PublishTargetOptionLegs(underlying, Array.Empty<(Symbol, OrderDirection)>());
                    Combos?.CancelUnderlying(underlying, $"{Time} ApplySignals: no desired signals");
                }
                SignalsLastRun[underlying] = Time;
            }
            finally
            {
                SignalRunner.Release(underlying);
            }
        }

        /// <summary>Runs every completed pass on the algorithm thread. Call once per slice.</summary>
        public void DrainCompletedSignals()
        {
            while (SignalRunner.TryDequeueCompleted(out SignalBatch batch))
            {
                ApplySignals(batch);
            }
        }

        /// <summary>
        /// Everything a signal must still satisfy at APPLY time. Prices and quantities are NOT
        /// re-checked here: OrderOptionContract recomputes the quantity from live state and clamps
        /// the limit to the live NBBO. What can genuinely differ is the decision — side gate, scope
        /// membership and age.
        /// </summary>
        private bool SignalStillValid(Signal signal, SignalBatch batch)
        {
            Symbol underlying = Underlying(signal.Symbol);
            if (IsWarmingUp || !IsMyMarketOpen(underlying)) return false;
            if (!Cfg.Ticker.Contains(underlying.Value)) return false;
            double ageMs = batch.StalenessMs(LiveMode, Time);
            if (ageMs > Cfg.MaxSignalBatchAgeMs)
            {
                Log($"{Time} SignalStillValid: dropping {signal.Symbol} — batch age {ageMs:0}ms " +
                    $"(wall {batch.WallAgeMs:0}ms, sim {batch.SimAgeMs(Time):0}ms, live={LiveMode}) > {Cfg.MaxSignalBatchAgeMs}ms.");
                return false;
            }
            if (!IfFilledDecreasesEquityHedgeOrderSize(signal.Symbol, signal.OrderDirection)) return false;
            if (Securities.ContainsKey(signal.Symbol) && Securities[signal.Symbol] is Option option &&
                !ContractScopedForNewPosition(option)) return false;
            return true;
        }

        /// <summary>
        /// Cancels OCA order groups and respective tickets
        /// </summary>
        public void CancelOpenOptionTickets()
        {
            if (IsWarmingUp) return;

            List<OrderTicket> tickets;
            lock (orderTickets)
            {
                tickets = orderTickets.SelectMany(t => t.Value).ToList();
            }

            Combos?.CancelAll($"CancelOpenOptionTickets: {Time}");

            foreach (OrderTicket t in tickets.Where(t => t.Status != OrderStatus.Invalid && t.Symbol.SecurityType == SecurityType.Option))
            {
                // Keep every order the CURRENT target still wants. Cancelling a working order to
                // re-submit the same instruction is what produced the "Cannot cancel order with
                // status: New" races and the cancel/replace churn around each target refresh.
                if (UseThetaProfile(Underlying(t.Symbol)) &&
                    TargetHoldings.TryGetValue(t.Symbol, out decimal target) && target != 0)
                {
                    decimal remaining = target - Portfolio[t.Symbol].Quantity;
                    if (remaining != 0 && Math.Sign(t.Quantity) == Math.Sign(remaining)) continue;
                }
                string tag = QuickLog(new Dictionary<string, string>() { { "topic", "CANCEL" }, { "action", $"CancelOpenTickets. Canceling {t.Symbol} OCAGroup/Type: {t.OcaGroup}/{t.OcaType}. EndOfDay" } });
                Cancel(t, tag);
            }
        }

        public void LogRiskSchedule()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            LogPositions();
            LogRisk();
            LogPnL();
            LogOrderTickets();
            Log($"{Time} LogRiskSchedule. IsMarketOpen(symbolSubscribed)={IsMyMarketOpen(symbolSubscribed)}, symbolSubscribed={symbolSubscribed}");
        }

        /// <summary>
        /// False for options that would increase the abs portfolio delta WHILE an equity order (hedge) is live.
        /// Defaults to true if no equity hedge is ongoing.
        /// </summary>
        /// <returns></returns>
        public bool IfFilledDecreasesEquityHedgeOrderSize(Symbol symbol, OrderDirection orderDirection)
        {
            if (symbol.SecurityType != SecurityType.Option) return false;

            Symbol underlying = Underlying(symbol);
            bool isDeltaHedgeInProgress = IsDeltaHedgeInProgress(underlying);
            if (isDeltaHedgeInProgress)
            {
                decimal spot = MidPrice(underlying);
                int direction = DIRECTION2NUM[orderDirection];
                double iv = MidIVSsviRisk(symbol);
                if (!double.IsFinite(iv))
                {
                    Log($"{Time} IfFilledDecreasesEquityHedgeOrderSize: {symbol} MidIV is NaN/Inf. Defaulting to true.");
                    return true;
                }
                double delta = direction * OptionContractWrap.E(this, (Option)Securities[symbol], Time.Date).Delta(iv, spot);
                if (!double.IsFinite(delta))
                {
                    Log($"{Time} IfFilledDecreasesEquityHedgeOrderSize: {symbol} Delta is NaN/Inf. Defaulting to true.");
                    return true;
                }

                decimal pfDeltaTotal = PfRisk.RiskByUnderlying(symbol, HedgeMetric(symbol));

                return Math.Sign(delta) != Math.Sign(pfDeltaTotal);
            }
            else
            {
                return true;
            }
        }

        /// <summary>
        /// Last Mile Checks
        /// </summary>
        public bool IsOrderValid(Symbol symbol, decimal quantity)
        {
            var security = Securities[symbol];
            if (quantity < 1 && quantity > -1)
            {
                QuickLog(new Dictionary<string, string>() { { "topic", "EXECUTION.IsOrderValid" }, { "msg", $"Submitted Quantity zero. {symbol}. quantity={quantity} Stack Trace: {Environment.StackTrace}" } });
                return false;
            }
            // Tradable
            if (!security.IsTradable)
            {
                // Say WHY, and repair what cannot legitimately be false. IsTradable is a plain flag set
                // at creation from !IsInternalFeed and cleared by RemoveSecurity / universe removals;
                // when Lean reuses the same Security object it never puts the flag back, so a contract
                // we still hold and subscribe to stays non-tradable for the rest of the run (AMAT
                // 2026-08-17 11:15: IsDelisted=False, IsInternalFeed=False, inSecurities=True, 2 live
                // subscriptions, and every signal rejected). A subscribed, non-delisted security is
                // tradable: restore the flag once per symbol, loudly, and only in that case.
                var configs = SubscriptionManager.SubscriptionDataConfigService.GetSubscriptionDataConfigs(symbol);
                var liveConfigs = configs.Where(c => !c.IsInternalFeed).ToList();
                if (!security.IsDelisted && liveConfigs.Count > 0 && Securities.ContainsKey(symbol))
                {
                    security.IsTradable = true;
                    if (_tradableRepairs.Add(symbol))
                    {
                        Log($"{Time} IsOrderValid: {symbol} had IsTradable=false with {liveConfigs.Count} live " +
                            $"subscription(s) and no delisting - repaired to tradable (logged once per symbol).");
                    }
                }
                else
                {
                    QuickLog(new Dictionary<string, string>() { { "topic", "EXECUTION.IsOrderValid" }, { "msg",
                        $"security {security} not marked tradeable. Should not be sent as signal. Not trading... " +
                        $"IsDelisted={security.IsDelisted}, IsInternalFeed={security.IsInternalFeed()}, " +
                        $"subscriptions={configs.Count}, subscriptionIsInternalFeed={configs.Any(c => c.IsInternalFeed)}, " +
                        $"inSecurities={Securities.ContainsKey(symbol)}, type={security.Type}" } });
                    return false;
                }
            }

            // Timing
            if (IsWarmingUp ||
                ((Time.TimeOfDay < mmWindow.Start || Time.TimeOfDay > mmWindow.End) && symbol.SecurityType == SecurityType.Option)  // Delta hedging with Equity anytime.
                )
            {
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION.IsOrderValid" }, { "msg", $"Not time to trade yet." } });
                return false;
            }

            // NoThetaQuotingPeriods: theta profile option quoting/rebalancing is offline, equity
            // hedges remain allowed (they are not options).
            if (symbol.SecurityType == SecurityType.Option && IsInNoThetaQuotingPeriod(Underlying(symbol)))
            {
                LogOncePerDay($"NoThetaQuoting:IsOrderValid:{Underlying(symbol).Value}",
                    $"{Time} IsOrderValid: {symbol} blocked — NoThetaQuotingPeriods blackout " +
                    "(theta option quoting offline).");
                return false;
            }
            if (symbol.SecurityType == SecurityType.Option && IsOfiBurstOffline(Underlying(symbol)))
            {
                LogOfiBlocked(Underlying(symbol), "IsOrderValid");
                return false;
            }
            if (symbol.SecurityType == SecurityType.Option && IsOptionConditionCancelCooldown(symbol, out DateTime conditionUntil))
            {
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION.IsOrderValid" }, { "msg",
                    $"{symbol} blocked — OptionCancelBand cooldown until {conditionUntil:HH:mm:ss}." } });
                return false;
            }

            // Only 1 ticket per Symbol & Side
            if (orderTickets.TryGetValue(symbol, out var tickets))
            {
                foreach (var ticket in tickets.Where(t => !orderFilledCanceledInvalid.Contains(t.Status)))
                {
                    // Assigning fairly negative utility to this inventory increase.
                    if (ticket.Quantity * quantity >= 0)
                    {
                        QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION.IsOrderValid" }, { "msg", $"{symbol}. Already have an order ticket with same sign: LeanID={ticket.OrderId}. Status: {ticket.Status}. For now only want 1 order. Not processing" } });
                        return false;
                    }

                    if (ticket.Quantity * quantity <= 0)
                    {
                        QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION.IsOrderValid" }, { "msg", $"IsOrderValid. {symbol}. IB does not allow opposite-side simultaneous order: LeanID={ticket.OrderId}. Status: {ticket.Status} Not processing..." } });
                        return false;
                    }
                }
            }

            //if (symbol.SecurityType == SecurityType.Option && Portfolio[symbol].Quantity * quantity > 0)
            //{
            //    QuickLog(new Dictionary<string, string>() { { "topic", "EXECUTION.IsOrderValid" }, { "msg", $"{symbol}. Already have an options position with same sign Quantity={Portfolio[symbol].Quantity}. Not processing...\"" } });
            //    return false;
            //}

            // Opening from flat is out of scope for the earnings book, but NOT when a theta target
            // book asks for this contract: that book is an instruction to trade, and
            // ContractScopedForNewPosition already admits it. Without the exception every signal in a
            // flat (NoHoldings) run was rejected here and the contract was unsubscribed on the way out
            // — which is also what churned the subscriptions and left stale non-tradable securities.
            bool thetaEntry = symbol.SecurityType == SecurityType.Option
                              && UseThetaProfile(Underlying(symbol))
                              && TargetHoldings.ContainsKey(symbol);
            if (symbol.SecurityType == SecurityType.Option && Portfolio[symbol].Quantity == 0 && !thetaEntry)
            {
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION" }, { "msg", $"contract {symbol} is not in scope. Not trading..." } });
                RemoveOptionContract(symbol);
                return false;
            }

            if (Transactions.CancelRequestsUnprocessed.Count() >= Cfg.MinCancelRequestsUnprocessedBlockingSubmit && symbol.SecurityType != SecurityType.Equity)
            {
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION" }, { "msg", $"CancelRequests awaiting processing {Transactions.CancelRequestsUnprocessed.Count()}. Not submitting..." } });
                return false;
            }

            if (Transactions.SubmitRequestsUnprocessed.Count() >= Cfg.MinSubmitRequestsUnprocessedBlockingSubmit && symbol.SecurityType != SecurityType.Equity)
            {
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION" }, { "msg", $"SubmitRequest awaiting processing {Transactions.SubmitRequestsUnprocessed.Count()}. Not submitting..." } });
                return false;
            }

            // Protect against ordering on stale data. Especially dangerous when restarting the algo.
            if (IsPriceStale(symbol))
            {
                var lastUpdated = LastPriceUpdateTime(symbol);
                QuickLog(new Dictionary<string, string> { { "topic", "EXECUTION" }, { "msg", $"Price is stale. Not trading... Symbol={symbol}, LastUpdated={lastUpdated:O}" } });
                return false;
            }

            return true;
        }

        /// <summary>
        /// Latest evidence that the security's price is alive. The cache's bar stamps
        /// (LastQuoteBarUpdate / LastOHLCUpdate) cover bar subscriptions; SecurityCache's tick
        /// branch returns before setting them, so a Tick security falls back to the tick timestamps
        /// below or it would read stale for the whole run.
        /// </summary>
        private DateTime LastPriceUpdateTime(Symbol symbol)
        {
            var cache = Securities[symbol].Cache;
            var last = cache.LastQuoteBarUpdate > cache.LastOHLCUpdate ? cache.LastQuoteBarUpdate : cache.LastOHLCUpdate;
            if (Securities[symbol].Resolution != Resolution.Tick) return last;

            // The equity tick loop's last accepted QUOTE tick is the price the hedge mid is built from.
            if (_equityTickStats.TryGetValue(symbol, out var stats) && stats.LastTickTime > last)
            {
                last = stats.LastTickTime;
            }

            // Lean core keeps the latest Tick (quote or trade, whichever is newer) in SecurityCache;
            // covers any tick security that does not pass through the equity tick loop above.
            if (cache.GetData<Tick>()?.EndTime is DateTime tickTime && tickTime > last)
            {
                last = tickTime;
            }

            return last;
        }

        public bool IsPriceStale(Symbol symbol, TimeSpan? timeSpan = null)
        {
            var lastUpdated = LastPriceUpdateTime(symbol);
            return (Time - lastUpdated) > (timeSpan ?? TimeSpan.FromMinutes(15));
        }

        public void StoreOrderTicket(OrderTicket orderTicket, Quote<Option>? quote = null, IUtilityOrder? utilityOrder = null)
        {
            if (orderTicket == null) return;

            lock (orderTickets)
            {
                if (!orderTickets.ContainsKey(orderTicket.Symbol))
                {
                    orderTickets[orderTicket.Symbol] = new List<OrderTicket>();
                }
                orderTickets[orderTicket.Symbol].Add(orderTicket);
            }

            // Start the equity's sweep clock on the first option ticket it gets (see
            // RiskScenarioHandler.NoteOptionTicket - it used to be written from a pricing getter, so
            // the clock depended on which contract asked for a price first).
            RiskScenarioHandler.NoteOptionTicket(orderTicket);
            ClearOptionConditionCancel(orderTicket.Symbol);

            if (quote != null)
            {
                Quotes[orderTicket.OrderId] = quote;
            }
            if (utilityOrder != null)
            {
                OrderTicket2UtilityOrder[orderTicket.OrderId] = utilityOrder;
            }            

            // Submission watchdog. QC's own limit on an unprocessed request is 15 minutes (it ends the
            // run); a stuck ticket otherwise sits there while the target holding goes unsatisfied, so we
            // watch it ourselves - see CheckOrderSubmission for why this warns before it cancels.

            // A queued submit is NOT a broken submit. Until BrokerageTransactionHandler's processing
            // thread picks the request up, the ticket reads Status=New with SubmitRequest.Status=Error
            // (OrderRequest.SetResponse defaults its status to Error) — exactly the state the old 10s
            // check called "bad submission". On prd-trader.AMAT-1 2026-11-12 that check cancelled 67
            // orders whose queue wait was 13.7s at the median (p90 23.7s, max 31.6s), and every one of
            // them was placed at IB after the cancel had been requested. So: warn first, and cancel
            // only at a configurable age, on the wall clock, and only if the handler never touched it.
            int warnSeconds = Math.Max(0, Cfg.OrderSubmissionWarnSeconds);
            int cancelSeconds = Cfg.OrderSubmissionCancelSeconds;
            DateTime submittedUtc = DateTime.UtcNow;
            Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + TimeSpan.FromSeconds(Math.Max(1, warnSeconds))),
                () => CheckOrderSubmission(orderTicket.OrderId, submittedUtc, warnSeconds, cancelSeconds, warned: false));

            OrderEventWriters[Underlying(orderTicket.Symbol)].Write(orderTicket);
        }

        /// <summary>
        /// Submission watchdog for one ticket. Warns once at <paramref name="warnSeconds"/> and cancels at
        /// <paramref name="cancelSeconds"/> so the algorithm can resubmit — but only when the request is
        /// provably still unprocessed: age is measured on the WALL clock (live data time and the brokerage
        /// queue drift apart, and the old check used algorithm time), and a ticket the handler has already
        /// picked up (<see cref="OrderTicket.HasOrder"/>) or that has left <see cref="OrderStatus.New"/> is
        /// left to its order events. A non-positive cancel threshold disables the cancel: warn only.
        /// </summary>
        public void CheckOrderSubmission(int orderId, DateTime submittedUtc, int warnSeconds, int cancelSeconds, bool warned)
        {
            OrderTicket ticket = Transactions.GetOrderTicket(orderId);
            if (ticket == null) return;

            // Picked up by the handler, past New, or a cancel already in flight: order events drive it now.
            if (ticket.HasOrder || ticket.Status != OrderStatus.New || ticket.CancelRequest != null) return;

            double ageSeconds = (DateTime.UtcNow - submittedUtc).TotalSeconds;

            if (!warned)
            {
                warned = true;
                Log($"{Time} CheckOrderSubmission: {ticket.Symbol} LeanId={orderId} not processed {ageSeconds:0}s after submission " +
                    $"(Status={ticket.Status}, SubmitRequest.Status={ticket.SubmitRequest.Status}, warn={warnSeconds}s). " +
                    "Queue wait, not a broken order — " +
                    (cancelSeconds > 0 ? $"cancel threshold {cancelSeconds}s." : "cancel disabled (warn only)."));
            }

            if (cancelSeconds <= 0) return;

            if (ageSeconds < cancelSeconds)
            {
                // Re-arm for the rest of the wait; the warn has been said.
                TimeSpan next = TimeSpan.FromSeconds(Math.Max(1, cancelSeconds - (int)ageSeconds));
                Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + next),
                    () => CheckOrderSubmission(orderId, submittedUtc, warnSeconds, cancelSeconds, warned: true));
                return;
            }

            string tag = $"CheckOrderSubmission: {ticket.Symbol} never processed {ageSeconds:0}s after submission " +
                $"(Status={ticket.Status}, SubmitRequest.Status={ticket.SubmitRequest.Status}, OrderSet={ticket.OrderSet.WaitOne(0)}). " +
                $"Canceling LeanID={orderId}.";
            Cancel(ticket, tag);
        }
        public void OrderEquity(Symbol symbol, decimal quantity, decimal limitPrice, OrderType orderType, string tag = "")
        {
            if (!IsOrderValid(symbol, quantity)) { return; }

            decimal roundedLimitPrice = RoundTick(limitPrice, TickSize(symbol));
            OrderTicket orderTicket = orderType switch
            {
                OrderType.Limit => LimitOrder(symbol, quantity, roundedLimitPrice, tag),
                OrderType.Market => MarketOrder(symbol, quantity, tag: tag, asynchronous: LiveMode),
                _ => throw new NotImplementedException($"OrderType {orderType} not implemented")
            };
            if (orderType == OrderType.Limit && Securities[symbol] is Equity equity)
            {
                RememberHedgeSpreadFraction(orderTicket, equity,
                    quantity > 0 ? OrderDirection.Buy : OrderDirection.Sell, roundedLimitPrice);
            }
            LogOrderTicket(orderTicket);
            StoreOrderTicket(orderTicket);
        }
        public OrderTicket? OrderOptionContract(Signal signal, OrderType orderType = OrderType.Limit, string tag = "")
        {
            Option contract = Securities[signal.Symbol] as Option;
            decimal quantity = SignalQuantity(signal.Symbol, signal.OrderDirection);
            if (Math.Round(quantity, 0) == 0) return null;

            if (!IsOrderValid(contract.Symbol, quantity)) { return null; }

            Quote<Option> quote = GetQuote(new QuoteRequest<Option>(contract, quantity, signal.UtilityOrder));
            decimal limitPrice = quote.Price;
            if (limitPrice == 0)
            {
                Log($"{Time} OrderOptionContract(): No price quoted for {signal.OrderDirection} {Math.Abs(quantity)} {contract.Symbol}. Not trading...");
                return null;
            }
            limitPrice = RoundTick(limitPrice, TickSize(contract.Symbol));
            if (limitPrice == 0 || limitPrice < TickSize(contract.Symbol))
            {
                Log($"{Time} OrderOptionContract(): Invalid price: {limitPrice}. {signal.OrderDirection} {Math.Abs(quantity)} {contract.Symbol}. Not trading... TickSize: {TickSize(contract.Symbol)}");
                return null;
            }

            // limit to NBBO
            limitPrice = quantity < 0 ? Math.Max(limitPrice, contract.BidPrice) : Math.Min(limitPrice, contract.AskPrice);

            OrderTicket orderTicket;
            InteractiveBrokersOrderProperties orderProperties = orderType == OrderType.Limit
                ? OptionCancelBandProperties(contract, quote)
                : null;

            switch (orderType)
            {
                //// Not in use due to IB limiting number of simultaneous pegged orders.
                //case OrderType.PeggedToStock:

                //if (quote.IVPrice == 0) return null;
                //var ocw = OptionContractWrap.E(this, contract, Time.Date);
                //decimal delta = (decimal)Math.Abs(ocw.Delta(quote.IVPrice));
                //decimal gamma = (decimal)ocw.Gamma(quote.IVPrice);
                //var midPriceUnderlying = MidPrice(contract.Underlying.Symbol);
                //var offset = delta * Cfg.PeggedToStockDeltaRangeOffsetFactor / gamma;
                //var underlyingRangeLow = midPriceUnderlying - offset;
                //var underlyingRangeHigh = midPriceUnderlying + offset;
                //orderTicket = PeggedToStockOrder(contract.Symbol, quantity, delta * 100m, limitPrice, midPriceUnderlying, underlyingRangeLow, underlyingRangeHigh, tag);
                //OrderIdIV[orderTicket.OrderId] = quote.IVPrice;
                //break;
                case OrderType.Limit:
                    orderTicket = LimitOrder(contract.Symbol, quantity, limitPrice, tag, orderProperties: orderProperties, ocaGroup: signal.OcaGroup, ocaType: signal.OcaType);
                    if (orderProperties != null)
                    {
                        Log($"{Time} IBCancelBand SET {contract.Symbol}: {string.Join(" | ", orderProperties.Conditions)}");
                    }
                    break;

                case OrderType.Market:
                    orderTicket = MarketOrder(contract.Symbol, (int)quantity, tag: tag, asynchronous: LiveMode);
                    break;

                default:
                    throw new NotImplementedException($"OrderType {orderType} not implemented");
            }

            LogOrderTicket(orderTicket);
            StoreOrderTicket(orderTicket, quote, signal.UtilityOrder);
            return orderTicket;
        }

        /// <summary>
        /// Builds the IBKR conditional-cancel properties for a resting option Limit order: cancel if
        /// the underlying trades outside spot +/- a delta-scaled spot half range. Disabled when
        /// OptionCancelBandHalfRangeBpsFor(ticker) &lt;= 0; returns null when disabled or when spot,
        /// IV or delta are unavailable. The thresholds are fixed at order placement: IB does not
        /// support modifying conditions on a working order, so each new order re-anchors the band.
        /// </summary>
        private InteractiveBrokersOrderProperties OptionCancelBandProperties(Option contract, Quote<Option> quote)
        {
            string ticker = contract.Underlying.Symbol.Value;
            double halfRangeBps = Cfg.OptionCancelBandHalfRangeBpsFor(ticker);
            if (halfRangeBps <= 0)
            {
                return null;
            }

            decimal spot = MidPrice(contract.Underlying.Symbol);
            if (spot <= 0m)
            {
                spot = contract.Underlying.Price;
            }
            if (spot <= 0m)
            {
                return null;
            }

            if (!double.IsFinite(quote.IVPrice) || quote.IVPrice <= 0)
            {
                return null;
            }

            double delta;
            try
            {
                delta = OptionContractWrap.E(this, contract, Time.Date).Delta(quote.IVPrice);
            }
            catch (Exception err)
            {
                Log($"{Time} OptionCancelBandProperties: {contract.Symbol} delta failed: {err.Message}");
                return null;
            }

            if (!double.IsFinite(delta) || delta == 0)
            {
                return null;
            }

            var conditions = InteractiveBrokersPriceCondition.DeltaScaledPriceCancelBand(
                contract.Underlying.Symbol,
                spot,
                delta,
                halfRangeBps,
                Cfg.OptionCancelBandDeltaFloor,
                Cfg.OptionCancelBandMinHalfRange,
                Cfg.OptionCancelBandTriggerMethod);

            return new InteractiveBrokersOrderProperties
            {
                Conditions = conditions,
                ConditionsCancelOrder = true
            };
        }

        /// <summary>
        /// True when spot has drifted far enough from the current cancel-band centre that the band
        /// should be re-anchored even though the limit price is unchanged. Without this a resting
        /// quote whose limit moves slowly keeps a stale band and gets cancelled by ordinary drift.
        /// </summary>
        private bool ShouldRefreshCancelBand(Option option, OrderTicket ticket)
        {
            double fraction = Cfg.OptionCancelBandReanchorFraction;
            if (fraction <= 0) return false;
            if (Cfg.OptionCancelBandHalfRangeBpsFor(option.Underlying.Symbol.Value) <= 0) return false;
            var conditions = ticket.Conditions;
            if (conditions == null || conditions.Count == 0) return true;
            decimal lower = decimal.MaxValue;
            decimal upper = decimal.MinValue;
            foreach (InteractiveBrokersPriceCondition condition in conditions)
            {
                if (condition == null) continue;
                if (condition.Price < lower) lower = condition.Price;
                if (condition.Price > upper) upper = condition.Price;
            }
            if (lower == decimal.MaxValue || upper <= lower) return true;
            decimal center = (lower + upper) / 2m;
            decimal halfRange = (upper - lower) / 2m;
            decimal spot = MidPrice(option.Underlying.Symbol);
            return spot > 0 && Math.Abs(spot - center) >= halfRange * (decimal)fraction;
        }

        /// <summary>
        /// Backtest-only simulation of the Interactive Brokers conditional-cancel band. IB evaluates
        /// these conditions broker-side in live/paper; the BacktestingBrokerage has no notion of
        /// them, so the same OR/AND price-condition rules are evaluated here against the underlying
        /// mid price. Returns true when the band was hit and the ticket was cancelled.
        /// </summary>
        private bool SimulateOptionCancelBand(Option option, OrderTicket ticket)
        {
            if (LiveMode)
            {
                return false;
            }

            var conditions = ticket.Conditions;
            if (conditions == null || conditions.Count == 0)
            {
                return false;
            }

            Symbol underlying = option.Underlying.Symbol;
            for (int i = 0; i < conditions.Count; i++)
            {
                if (conditions[i].Symbol != underlying)
                {
                    return false; // only same-underlying spot conditions are simulated
                }
            }

            decimal spot = MidPrice(underlying);
            if (spot <= 0m)
            {
                spot = option.Underlying.Price;
            }
            if (spot <= 0m)
            {
                return false;
            }

            bool hit = false;
            InteractiveBrokersPriceCondition trigger = null;
            for (int i = 0; i < conditions.Count; i++)
            {
                InteractiveBrokersPriceCondition condition = conditions[i];
                bool met = condition.IsMore ? spot >= condition.Price : spot <= condition.Price;
                if (i == 0)
                {
                    hit = met;
                    trigger = met ? condition : null;
                }
                else
                {
                    bool conjunction = conditions[i - 1].IsConjunctionConnection;
                    hit = conjunction ? hit && met : hit || met;
                    if (hit && trigger == null)
                    {
                        trigger = condition;
                    }
                }
            }

            if (!hit)
            {
                return false;
            }

            string tag = $"IBCancelBand hit: spot={spot} trigger={trigger} conditions=[{string.Join(" | ", conditions)}]";
            Log($"{Time} IBCancelBand CANCEL {option.Symbol} LeanID={ticket.OrderId} spot={spot} trigger={trigger} conditions=[{string.Join(" | ", conditions)}]");
            Cancel(ticket, tag);
            return true;
        }
        /// <summary>One line per minute per equity: how many filtered quote ticks arrived versus the
        /// second bars they replace, and how many of those ticks moved the mid. BBO-change ticks are
        /// a superset of mid changes (bid and ask can move together and leave the mid unchanged).</summary>
        private void LogEquityTickStats()
        {
            if (_equityTickStatsLastLog == DateTime.MinValue)
            {
                _equityTickStatsLastLog = Time;
                return;
            }
            if (Time - _equityTickStatsLastLog < TimeSpan.FromMinutes(1)) return;
            _equityTickStatsLastLog = Time;

            foreach (var (symbol, stats) in _equityTickStats)
            {
                if (stats.Ticks == 0) continue;
                double ticksPerBar = stats.SecondBars > 0 ? (double)stats.Ticks / stats.SecondBars : 0;
                double midPerBar = stats.SecondBars > 0 ? (double)stats.MidChanges / stats.SecondBars : 0;
                Log($"{Time} EquityTickStats: {symbol} ticks={stats.Ticks} secondBars={stats.SecondBars} " +
                    $"ticksPerBar={ticksPerBar:F2} midChanges={stats.MidChanges} midChangesPerBar={midPerBar:F2}");
                stats.Ticks = stats.SecondBars = stats.MidChanges = 0;
            }
        }

        public void UpdateLimitPrice(Symbol symbol)
        {
            if (symbol == null) return;
            switch (symbol.SecurityType)
            {
                case SecurityType.Option:
                    UpdateLimitPrice(Securities[symbol] as Option);
                    break;
                case SecurityType.Equity:
                    UpdateLimitPrice(Securities[symbol] as Equity);
                    break;
            }
        }

        public void UpdateLimitPrice(Option security)
        {
            PerfReprices++;
            if (security == null || !orderTickets.ContainsKey(security.Symbol)) return;
            if (!security.Symbol.IsCanonical())
            {
                UpdateLimitOrder(security);
                Combos?.Sync(security.Underlying.Symbol);
            }
        }
        
        public void UpdateLimitPrice(Equity security)
        {
            PerfReprices++;
            if (security == null || !orderTickets.ContainsKey(security.Symbol)) return;
            UpdateLimitOrder(security);
        }

        /// <summary>
        /// Cache this ...
        /// </summary>
        /// <param name="underlying"></param>
        /// <param name="dt"></param>
        /// <returns></returns>
        public DateTime NextReleaseDate(Symbol underlying, DateTime? dt = null)
        {
            var dfltReleaseDate = new DateTime(2000, 1, 1);
            if (EarningsBySymbol.TryGetValue(underlying, out var earningsBySymbol))
            {
                var eas = earningsBySymbol.Where(ea => ea.Date >= (dt ?? Time.Date));
                return eas.Any() ? eas.Select(ea => ea.Date).Min() : dfltReleaseDate;
            }
            return dfltReleaseDate;
        }
        public DateTime PreviouReleaseDate(Symbol underlying, DateTime? dt = null)
        {
            var dfltReleaseDate = new DateTime(2000, 1, 1);
            if (EarningsBySymbol.TryGetValue(underlying, out var earningsBySymbol))
            {
                var eas = earningsBySymbol.Where(ea => ea.Date < (dt ?? Time.Date));
                return eas.Any() ? eas.Select(ea => ea.Date).Max() : dfltReleaseDate;
            }
            return dfltReleaseDate;
        }
        /// <summary>True when this symbol was already priced in the current slice (and dedupe is on).</summary>
        private bool AlreadyPricedThisSlice(Symbol symbol)
        {
            if (!Cfg.PriceUpdateOncePerSlice) return false;
            if (_lastPriceUpdateSlice.TryGetValue(symbol, out DateTime last) && last == Time) return true;
            _lastPriceUpdateSlice[symbol] = Time;
            return false;
        }

        public void UpdateLimitOrder(Option option)
        {
            if (AlreadyPricedThisSlice(option.Symbol)) return;
            using var _pcs = PricingCallSite.Scope("UpdateLimit");
            if (!Cfg.Ticker.Contains(option.Underlying.ToString()))
            {
                Log($"{Time}: UpdateLimitOrder(option). Not trading {option.Underlying}. Not in ticker.");
                return;
            }
            Symbol symbol = option.Symbol;
            if (IsInNoThetaQuotingPeriod(option.Underlying.Symbol))
            {
                LogOncePerDay($"NoThetaQuoting:UpdateLimitOrder:{option.Underlying.Symbol.Value}",
                    $"{Time}: UpdateLimitOrder(option): {symbol} skipped — NoThetaQuotingPeriods blackout " +
                    "(theta option quoting offline).");
                return;
            }
            if (IsOfiBurstOffline(option.Underlying.Symbol))
            {
                LogOfiBlocked(option.Underlying.Symbol, "UpdateLimitOrderOption");
                return;
            }
            foreach (OrderTicket ticket in orderTickets[symbol].ToList())
            {
                if (orderSubmittedPartialFilledUpdated.Contains(ticket.Status) && ticket.OrderType == OrderType.Limit &&
                    (ticket.CancelRequest == null || ticket.CancelRequest.Status == OrderRequestStatus.Error))
                {
                    // Backtest only: IB order conditions are broker-side in live/paper and never run in
                    // the BacktestingBrokerage. Evaluate the band against the underlying mid here so a
                    // backtest exercises the same cancel trigger; live relies on IB's condition engine.
                    if (SimulateOptionCancelBand(option, ticket))
                    {
                        continue;
                    }

                    decimal tickSize = TickSize(symbol);
                    decimal limitPrice = ticket.Get(OrderField.LimitPrice);

                    decimal orderQuantity = SignalQuantity(symbol, Num2Direction(ticket.Quantity));
                    if (orderQuantity == 0)
                    {
                        Cancel(ticket, tag: $"orderQuantity={orderQuantity}");
                        return;
                    }
                    IUtilityOrder utilityOrder = CreateUtility(option, orderQuantity);
                    Quote<Option> quote = GetQuote(new QuoteRequest<Option>(option, orderQuantity, utilityOrder));

                    decimal idealLimitPrice = quote.Price;

                    if (idealLimitPrice == 0 || quote.Quantity == 0)
                    {
                        string tag = $"UpdateLimitOrderOption: Received 0 price or quantity for submitted order. Canceling {symbol}. Quote: {quote}. Not trading...";
                        Cancel(ticket, tag);
                        return;
                    }
                    idealLimitPrice = RoundTick(idealLimitPrice, tickSize);

                    // Dont undercut one's own order. I would recursively undercutting my own order paying 100% of spread.
                    // This does not sit well with sweep logic. Need to update own order referencing the original spread.
                    //if (
                    //    (Num2Direction(orderQuantity) == OrderDirection.Buy  && idealLimitPrice >= limitPrice && limitPrice >= option.BidPrice ) ||
                    //    (Num2Direction(orderQuantity) == OrderDirection.Sell && idealLimitPrice <= limitPrice && limitPrice <= option.BidPrice )
                    //    )
                    //{
                    //    Log($"{Time}: UpdateLimitOrderOption. Not updating to avoid undercutting own order recursively. Symbol{symbol}: idealLimitPrice={idealLimitPrice}, limitPrice={limitPrice}");
                    //    return;
                    //}

                    // Price
                    if (idealLimitPrice >= tickSize && idealLimitPrice != limitPrice)
                    {
                        // refactor this into a function logging attributes of an order ticket or extension of orderticket.
                        var tag = $"{Time}: UPDATE LIMIT Price Symbol={symbol}, Quantity={ticket.Quantity}, LeanId={ticket.OrderId}, OcaGroup/Type={ticket.OcaGroup}/{ticket.OcaType}, currentLimitPrice={limitPrice}, newLimitPrice={idealLimitPrice}, Bid={option.BidPrice}, Ask={option.AskPrice}";
                        // Re-anchor the IB cancel band to the current mid on every limit update: the
                        // band is a jump guard around the quote's spot, not a fixed fence around the
                        // spot at placement.
                        var cancelBand = OptionCancelBandProperties(option, quote)?.Conditions;
                        var response = ticket.UpdateLimitPrice(idealLimitPrice, tag, cancelBand);
                        if (Cfg.LogOrderUpdates || LiveMode)
                        {
                            Log($"{tag}, Response: {response}, IsProcessed: {response.IsProcessed}");
                            if (cancelBand != null && cancelBand.Count > 0)
                            {
                                Log($"{Time} IBCancelBand SET {symbol} (update): {string.Join(" | ", cancelBand)}");
                            }
                        }
                        Quotes[ticket.OrderId] = quote;
                    }
                    else if (idealLimitPrice < tickSize)
                    {
                        Log($"{Time}: UpdateLimitOrderOption: Price too small Not updating. Symbol={symbol}, limitPrice={limitPrice}, tickSize={tickSize}");
                        //Cancel(ticket);
                    }
                    else if (ShouldRefreshCancelBand(option, ticket))
                    {
                        // Limit price unchanged, but spot moved away from the band centre: re-anchor
                        // the IB cancel band around the current mid without touching the price.
                        var cancelBand = OptionCancelBandProperties(option, quote)?.Conditions;
                        if (cancelBand != null && cancelBand.Count > 0)
                        {
                            var tag = $"{Time}: UPDATE CANCEL BAND Symbol={symbol}, LeanId={ticket.OrderId}, Bid={option.BidPrice}, Ask={option.AskPrice}";
                            var response = ticket.UpdateConditions(cancelBand, tag);
                            if (Cfg.LogOrderUpdates || LiveMode)
                            {
                                Log($"{tag}, Response: {response}, IsProcessed: {response.IsProcessed}");
                                Log($"{Time} IBCancelBand SET {symbol} (update): {string.Join(" | ", cancelBand)}");
                            }
                        }
                    }

                    // Quantity - low overhead. SignalQuantity needs risk metrics that are also fetched for getting a price and cached.
                    if (ticket.Quantity != quote.Quantity && Math.Abs(ticket.Quantity - quote.Quantity) >= 2)
                    {
                        var tag = $"{Time}: UPDATE LIMIT Quantity Symbol {symbol}, PrevQuantity={ticket.Quantity}, NewQuantity={quote.Quantity}, LeanID={ticket.OrderId}, OcaGroup/Type={ticket.OcaGroup}/{ticket.OcaType}";
                        var response = ticket.UpdateQuantity(quote.Quantity, tag);
                        if (Cfg.LogOrderUpdates || LiveMode)
                        {
                            Log($"{tag}, Response: {response}");
                        }
                        Quotes[ticket.OrderId] = quote;
                    }
                }
                else if (ticket.Status == OrderStatus.CancelPending) { }
                //else
                //{
                //    Log($"{Time} UpdateLimitPriceContract {option} ticket={ticket}, OrderStatus={ticket.Status} - Should not run this function for this ticket. Cleanup orderTickets.");
                //}
                // Log($"{Time} UpdateLimitPriceContract {option} ticket={ticket}, OrderStatus={ticket.Status}. No action taken.");
            }
        }

        public OrderResponse? Cancel(OrderTicket ticket, string tag = "")
        {
            if (orderCanceledOrPending.Contains(ticket.Status)) return null;

            Log($"{Time} Cancel: {ticket.Symbol}, LeanID={ticket.OrderId}, Status={ticket.Status} {ticket}, CancelTag={tag}");
            var response = ticket.Cancel(tag);
            OrderEventWriters[Underlying(ticket.Symbol)].Write(ticket);
            return response;
        }

        public double HedgeVolatility(Symbol symbol)
        {
            return GetHedgingMode(symbol) switch
            {
                HedgingMode.FwdRealizedVolatility => (double)Securities[Underlying(symbol)].VolatilityModel.Volatility,
                HedgingMode.HistoricalVolatility => (double)Securities[Underlying(symbol)].VolatilityModel.Volatility,
                HedgingMode.ImpliedVolatility => MidIVSsviRisk(symbol),
                HedgingMode.ImpliedVolatilitySSVI => MidIVSsviRisk(symbol),
                _ => throw new NotImplementedException($"HedgingMode {GetHedgingMode(symbol)} not implemented"),
            };
        }

        public Metric HedgeMetric(Symbol symbol)
        {
            return GetHedgingMode(symbol) switch
            {
                HedgingMode.MvDelta => Metric.MvDeltaTotal,
                HedgingMode.FwdRealizedVolatility or HedgingMode.HistoricalVolatility => Metric.DeltaTotal,
                HedgingMode.ImpliedVolatility => Metric.DeltaImpliedTotal,
                HedgingMode.ImpliedVolatilitySSVI => Metric.DeltaImpliedSSVITotal,
                _ => Metric.DeltaTotal,
            };
        }

        public double IvBid(Symbol symbol)
        {
            try
            {
                return IvBid((Option)Securities[symbol]);
            }
            catch (Exception error)
            {
                Log($"{Time} IvBid: {error}");
                return double.NaN;
            }
        }

        public double IvBid(Option option)
        {
            return OptionContractWrap.E(this, option, Time.Date).IV(option.BidPrice, MidPrice(Underlying(option)), 0.001);
        }
        public double IvAsk(Option option)
        {
            return OptionContractWrap.E(this, option, Time.Date).IV(option.AskPrice, MidPrice(Underlying(option)), 0.001);
        }
        
        public double IvAsk(Symbol symbol)
        {
            try
            {
                return IvAsk((Option)Securities[symbol]);
            }
            catch (Exception error)
            {
                Log($"{Time} IvAsk: {error}");
                return double.NaN;
            }
        }

        public decimal EquityHedgeQuantity(Symbol underlying, bool skipCache = false)
        {
            // Hedge straight back to delta 0: the per-ticket commission is flat and independent of
            // volume, so trading the full distance costs no more than landing halfway.
            decimal deltaTotal = PfRisk.RiskByUnderlying(underlying, HedgeMetric(underlying), skipCache: skipCache);
            decimal quantity = -deltaTotal;

            // subtract pending Market order fills
            List<OrderTicket> tickets = orderTickets.TryGetValue(underlying, out tickets) ? tickets : new List<OrderTicket>();
            if (tickets.Any())
            {
                var marketOrders = tickets.Where(t => t.OrderType == OrderType.Market && orderSubmittedPartialFilledUpdated.Contains(t.Status)).ToList();
                decimal orderedQuantityMarket = marketOrders.Sum(t => t.Quantity);
                quantity -= orderedQuantityMarket;
                if (orderedQuantityMarket != 0)
                {
                    Log($"{Time} EquityHedgeQuantity: Market Orders present for {underlying} {orderedQuantityMarket} LeanID={string.Join(", ", marketOrders.Select(t => t.OrderId))}.");
                }

                Log($"{Time} EquityHedgeQuantity: DeltaTotal={deltaTotal}; S={MidPrice(underlying)}"); //, deltaIVdSTotal={deltaIVdSTotal} (not used)");
            }

            return Math.Round(quantity, 0);
        }

        public void UpdateLimitOrder(Equity equity)
        {
            if (AlreadyPricedThisSlice(equity.Symbol)) return;
            using var _pcs = PricingCallSite.Scope("UpdateLimit");
            if (!Cfg.Ticker.Contains(equity.Symbol.Value))
            {
                Log($"{Time} UpdateLimitOrderEquity: {equity.Symbol} not in ticker. Not trading...");
                return;
            }

            decimal idealLimitPrice;
            int cnt = 0;

            foreach (var ticket in orderTickets[equity.Symbol].ToList().Where(t =>
                    t.OrderType == OrderType.Limit &&
                    orderSubmittedPartialFilledUpdated.Contains(t.Status) &&
                    (t.CancelRequest == null || t.CancelRequest.Status == OrderRequestStatus.Error)
                    )
                )
            {
                if (cnt > 1)
                {
                    string tag = $"UpdateLimitOrderEquity: Reason=Too many orders";
                    Cancel(ticket, tag);
                    continue;
                }
                cnt++;

                decimal quantity = Math.Round(EquityHedgeQuantity(equity.Symbol));

                decimal ts = TickSize(ticket.Symbol);
                decimal ticketPrice = ticket.Get(OrderField.LimitPrice);

                // Price must be re-evaluated on every accepted quote change, independent of the
                // target quantity: otherwise a resting hedge keeps its stale price when the quote
                // moves away and ends up outside the spread. ApplyEquityHedgePriceFloor makes the
                // update one-way (never more passive than the spread fraction already achieved).
                idealLimitPrice = GetEquityHedgePrice(equity, ticket.OrderType, quantity, ticket);
                idealLimitPrice = RoundTick(idealLimitPrice, ts);
                if (idealLimitPrice != ticketPrice && idealLimitPrice > 0)
                {
                    var tag = $"{Time}: {ticket.Symbol} Price not good {ticketPrice}: Changing to ideal limit price: {idealLimitPrice}. Bid={equity.BidPrice}, Ask={equity.AskPrice}";
                    var response = ticket.UpdateLimitPrice(idealLimitPrice, tag);
                    Log($"{tag}, Response: {response}");
                }
                // Only touch the hedge size when the delta implies a material size change: a
                // 1-share wobble from rounding two nearly equal deltas is a cancel/replace at the
                // broker and buys no risk reduction. Strict > 1 share change is required.
                if (Math.Abs(quantity - ticket.Quantity) > 1)
                {
                    var tag = $"{Time}: {ticket.Symbol} Quantity not good {ticket.Quantity}: Changing to ideal quantity: {quantity}";
                    var response = ticket.UpdateQuantity(quantity, tag);
                    Log($"{tag}, Response: {response}");
                }
            }
        }

        /// <summary>
        /// Fee. 0.0035 USD per share. Minimum 0.35 USD per trade. Max 1% of trade value.
        /// IBKR Pro Tiered lowest monthly volume band (<= 300,000 shares). Objective of this
        /// function is return the quantity at which the per-share fee reaches the minimum fee.
        /// </summary>
        /// <param name="symbol"></param>
        /// <returns></returns>
        public decimal QuantityExceedingMinimumBrokerageFee(Symbol symbol)
        {
            return 0.35m / 0.0035m; // 100 shares: 0.0035/share reaches the 0.35 USD minimum
            //return Math.Min(
            //    0.35m / 0.0035m, // Get as many shares as possible for 0.35 USD
            //    // Q * Securities[Underlying(symbol)].Price * 0.01m // Max at 1% of trade value. 
            //    );  
        }

        /// <summary>
        /// To be refactored. Should utitlized Quantconnect's existing system. But it's significantly off for options...
        /// </summary>
        /// <param name="symbol"></param>
        /// <param name="quantity"></param>
        /// <returns></returns>
        public decimal TransactionCosts(Symbol symbol, decimal quantity)
        {
            return symbol.SecurityType switch
            {
                SecurityType.Equity => Math.Abs(Math.Max(quantity * 0.0035m, 0.35m)),
                SecurityType.Option => Math.Abs(quantity * 0.65m),
            };
        }

        public decimal MaxGammaRespectingQuantity(Symbol symbol, OrderDirection orderDirection)
        {
            decimal absQuantity = 9999;
            HashSet<MarketRegime> regimes = ActiveRegimes.TryGetValue(ToEquity(Underlying(symbol)), out regimes) ? regimes : new();
            if (regimes.Contains(MarketRegime.SellEventCalendarHedge))
            {
                var totalGamma = PfRisk.RiskByUnderlying(symbol.Underlying, Metric.GammaTotal);
                var gammaOrder = (double)PfRisk.RiskIfFilled(symbol, DIRECTION2NUM[orderDirection], Metric.GammaTotal);
                if (gammaOrder < 0)
                {
                    absQuantity = Math.Floor((decimal)Math.Abs((double)totalGamma / (double)gammaOrder));
                }
                ;
            }
            return absQuantity;
        }

        public decimal MaxLongRespectingDeltaQuantity(Symbol symbol, OrderDirection orderDirection)
        {
            decimal absMaxLongPosRespectingQuantity;
            /// Want to avoid minimum fee payment of 0.35 USD/stock trade, hence looking to hit a delta that causes at least an equity fee of 0.35 USD during hedding and minimizes an absolute delta increase.
            /// So the target delta is +/-100.
            /// For more expensive stocks, wouldn't want to increase equity position too quickly, hence not exceed 5k long position. configurable

            // Find the delta that would cause an equity position of long max 5k if filled. No restriction for shorting
            decimal targetMaxEquityPositionUSD = Cfg.TargetMaxEquityPositionUSD.TryGetValue(Underlying(symbol).Value, out targetMaxEquityPositionUSD) ? targetMaxEquityPositionUSD : Cfg.TargetMaxEquityPositionUSD[CfgDefault];

            var currentDelta = PfRisk.RiskByUnderlying(symbol.Underlying, HedgeMetric(Underlying(symbol)));
            var deltaPerUnit = PfRisk.RiskIfFilled(symbol, DIRECTION2NUM[orderDirection], HedgeMetric(Underlying(symbol)));

            if (deltaPerUnit == 0) // ZeroDivisionError
            {
                absMaxLongPosRespectingQuantity = SignalQuantityDflt;
            }
            else if (deltaPerUnit * currentDelta > 0) // same direction. Increase risk up to ~200 more. Don't exceed ~5k long position.
            {
                var absMaxLongPosRespectingDelta = targetMaxEquityPositionUSD / Securities[symbol.Underlying].Price;
                absMaxLongPosRespectingQuantity = Math.Abs((absMaxLongPosRespectingDelta - Math.Abs(currentDelta)) / deltaPerUnit);
            }
            else // opposite direction. Risk reducing / reversing. Aim for delta reversal, but not not to max 5k.
            {
                var absMaxLongPosRespectingDelta = Math.Abs(currentDelta) + targetMaxEquityPositionUSD / Securities[symbol.Underlying].Price;
                absMaxLongPosRespectingQuantity = Math.Abs(absMaxLongPosRespectingDelta / deltaPerUnit);
            }
            return absMaxLongPosRespectingQuantity;
        }

        public decimal AbsMaxFeeMinimizingQuantity(Symbol symbol, OrderDirection orderDirection)
        {
            decimal absFeeMinimizingQuantity = 9999;
            var currentDelta = PfRisk.RiskByUnderlying(symbol.Underlying, HedgeMetric(Underlying(symbol)));
            var deltaPerUnit = PfRisk.RiskIfFilled(symbol, DIRECTION2NUM[orderDirection], HedgeMetric(Underlying(symbol)));
            var absFeeMinimizingDelta = QuantityExceedingMinimumBrokerageFee(symbol); // Make the hedge worthwile

            if (deltaPerUnit == 0) // ZeroDivisionError
            {

            }
            else if (deltaPerUnit * currentDelta > 0) // same direction. Increase risk up to ~200 more. Don't exceed ~5k long position.
            {
                absFeeMinimizingQuantity = Math.Abs((absFeeMinimizingDelta - Math.Abs(currentDelta)) / deltaPerUnit);
            }
            else // opposite direction. Risk reducing / reversing. Aim for delta reversal, but not not to max 5k.
            {
                absFeeMinimizingQuantity = Math.Abs((
                    Math.Abs(currentDelta) +  // To zero Risk
                    absFeeMinimizingDelta)  // Reversing Delta Risk to worthwhile ~200
                    / deltaPerUnit);
            }
            return absFeeMinimizingQuantity;
        }

        /// <summary>
        /// TBD
        /// </summary>
        /// <param name="symbol"></param>
        /// <param name="orderDirection"></param>
        /// <returns></returns>
        public decimal MaxQuantityByMarginConstraints(Symbol symbol, OrderDirection orderDirection) => 9999;

        /// <summary>
        /// USD utility of trading `SignalQuantity` of this contract at `price` - one full utility
        /// evaluation (a greek vector across DS buckets), so callers must cache per bar. The sweep uses
        /// it once per ticket when it freezes its anchors, and once per quote for the frontier contract.
        /// </summary>
        private readonly Dictionary<Symbol, DateTime> _lastUtilityAtErrorLog = new();

        /// <summary>Symbols whose IsTradable flag we already repaired (one log line each).</summary>
        private readonly HashSet<Symbol> _tradableRepairs = new();

        /// <summary>
        /// Observes universe membership. Lean clears <see cref="Security.IsTradable"/> when a member's
        /// subscription is removed and never restores it, and nothing logs that transition — which is
        /// why "not marked tradeable" appeared out of nowhere. Enabled by <c>LogUniverseChanges</c>.
        /// </summary>
        public override void OnSecuritiesChanged(QuantConnect.Data.UniverseSelection.SecurityChanges changes)
        {
            base.OnSecuritiesChanged(changes);
            if (!Cfg.LogUniverseChanges) return;

            foreach (Security security in changes.RemovedSecurities)
            {
                Log($"{Time} Universe REMOVED {security.Symbol} (IsTradable={security.IsTradable}, " +
                    $"delisted={security.IsDelisted}, holdings={security.Holdings.Quantity})");
            }
            foreach (Security security in changes.AddedSecurities)
            {
                Log($"{Time} Universe ADDED {security.Symbol}");
            }
        }

        /// <summary>
        /// Depth of UtilityAt() frames on this flow. UtilityAt prices a FULL utility to answer "what is
        /// this order worth at this price", and that utility's risk-scenario term prices the sweep,
        /// which calls UtilityAt again - a loop with no base case (NBIS backtest 2026-11-11: "Stack
        /// overflow", container exit 139, uncatchable). While the depth is non-zero the nested utility
        /// is pricing-only: same terms, minus the risk scenario it is being priced against.
        /// </summary>
        private static readonly System.Threading.AsyncLocal<int> _utilityRiskScenarioDepth = new();
        internal static bool UtilityRiskScenarioSuppressed => _utilityRiskScenarioDepth.Value > 0;

        public double UtilityAt(Option option, OrderDirection direction, decimal price)
        {
            if (option == null || direction == OrderDirection.Hold) return 0;

            decimal quantity = SignalQuantity(option.Symbol, direction);
            if (quantity == 0) return 0;

            _utilityRiskScenarioDepth.Value++;
            try
            {
                IUtilityOrder utilityOrder = CreateUtility(option, quantity, price);
                if (utilityOrder == null) return 0;

                double utility = utilityOrder.Utility;
                return double.IsFinite(utility) ? utility : 0;
            }
            catch (Exception error)
            {
                // A utility that cannot be evaluated (surface not calibrated yet, a greek the pricer
                // cannot produce) must not kill the run from a scheduled event or a pricing call: it
                // means "no utility budget", which leaves the sweep resting on its anchor.
                if (_lastUtilityAtErrorLog.Count > 5000) _lastUtilityAtErrorLog.Clear();
                if (!_lastUtilityAtErrorLog.TryGetValue(option.Symbol, out DateTime last) || Time - last > TimeSpan.FromMinutes(1))
                {
                    _lastUtilityAtErrorLog[option.Symbol] = Time;
                    Log($"{Time} UtilityAt(): utility unavailable for {option.Symbol.Value} {direction} at {price} ({error.GetType().Name}: {error.Message}) - treated as 0.");
                }
                return 0;
            }
            finally
            {
                _utilityRiskScenarioDepth.Value--;
            }
        }

        /// <summary>
        /// Function is buggy and out of date pretty much. Only return -1/+1 at the moment
        /// </summary>
        /// <param name="symbol"></param>
        /// <param name="orderDirection"></param>
        /// <returns></returns>
        /// <exception cref="ArgumentException"></exception>
        public decimal SignalQuantity(Symbol symbol, OrderDirection orderDirection)
        {
            if (orderDirection == OrderDirection.Hold) { throw new ArgumentException("OrderDirection.Hold not allowed in SignalQuantity."); }

            decimal absQuantity;
            decimal maxOptionOrderQuantity = Math.Abs(Cfg.MaxOptionOrderQuantity.TryGetValue(Underlying(symbol).Value, out maxOptionOrderQuantity) ? maxOptionOrderQuantity : Cfg.MaxOptionOrderQuantity[CfgDefault]);
            // Move this into the UtilityOrder class. Let that class determine the best quantity.

            //decimal signalQuantityFraction = Cfg.SignalQuantityFraction.TryGetValue(Underlying(symbol).Value, out signalQuantityFraction) ? signalQuantityFraction : Cfg.SignalQuantityFraction[CfgDefault];
            //absQuantity /= signalQuantityFraction;
            /// Want to avoid minimum fee payment of 0.35 USD/stock trade, hence looking to hit a delta that causes at least an equity fee of 0.35 USD during hedding and minimizes an absolute delta increase.
            /// So the target delta is +/-100.
            /// For more expensive stocks, wouldn't want to increase equity position too quickly, hence not exceed 5k long position. configurable
            /// 
            if (ManualOrderInstructionBySymbol.ContainsKey(symbol.Value) && Cfg.ExecuteManualOrderInstructions)
            {
                ManualOrderInstruction manualOrderInstruction = ManualOrderInstructionBySymbol[symbol.Value];
                return manualOrderInstruction.TargetQuantity - Portfolio[symbol].Quantity;
            }
            else if (TargetHoldings.ContainsKey(symbol))
            {
                absQuantity = Math.Abs(QuantityToTargetHolding(symbol));
                // respect delta: only up to MaxDelta100BpUSDSignalQuantity deltaUSD per 1% of stock price.
                var ocw = OptionContractWrap.E(this, (Option)Securities[symbol], Time.Date);
                double delta1PcUsd = ocw.DeltaXBpUSD(MidIVSsviRisk(symbol), 100);  // Ideally replace 100BP (1% move) with a underlying volatility derived metric
                double maxDeltaUsd = Cfg.MaxDelta100BpUSDSignalQuantity.TryGetValue(Underlying(symbol), out maxDeltaUsd) ? maxDeltaUsd : Cfg.MaxDelta100BpUSDSignalQuantity[CfgDefault];
                decimal maxDeltaQuantity = ToDecimal(Math.Floor(Math.Abs(maxDeltaUsd / delta1PcUsd)));

                absQuantity = Math.Min(absQuantity, maxDeltaQuantity);
            }
            else
            {
                absQuantity = new HashSet<decimal>() {
                    maxOptionOrderQuantity,
                    AbsMaxFeeMinimizingQuantity(symbol, orderDirection),  // This is not just fee minimizing, but putting a threshold on the equity position. That should be left to a risk based margin reducing model, eg, only increase margin in steps of 0.5k.
                    MaxQuantityByMarginConstraints(symbol, orderDirection),
                    MaxGammaRespectingQuantity(symbol, orderDirection),
                    MaxLongRespectingDeltaQuantity(symbol, orderDirection)
                }.Min();
            }

            absQuantity = Math.Round(Math.Min(Math.Max(absQuantity, 1), maxOptionOrderQuantity), 0);
            if (absQuantity == 0)
            {
                Log($"{Time} SignalQuantity is 0, not trading: {symbol} absquantity={absQuantity}, maxOptionOrderQuantity={maxOptionOrderQuantity}, QuantityToTargetHolding={QuantityToTargetHolding(symbol)}");
            }

            return DIRECTION2NUM[orderDirection] * absQuantity;
        }

        private static readonly HashSet<OrderStatus> skipOrderStatus = new() { OrderStatus.Canceled, OrderStatus.Filled, OrderStatus.Invalid, OrderStatus.CancelPending };

        public void InitializePositionsFromPortfolioHoldings()
        {
            // Setting internal positions from algo state. takes a min+ in debug.
            // Built off to the side and swapped under the lock: replacing the reference while another
            // thread enumerates the old dictionary is the same "Collection was modified" failure.
            var rebuilt = new Dictionary<Symbol, Position>();
            foreach (var holding in Portfolio.Values.Where(x => securityTypeOptionEquity.Contains(x.Type)))
            {
                Log($"Initialized Position {holding.Symbol} with Holding: {holding}");
                // refactor: make this event driven. Publish a trade -> Trades and Positions are updated.
                rebuilt[holding.Symbol] = new(this, holding);
            }
            lock (Positions)
            {
                Positions = rebuilt;
            }
        }
        public void InitializeTradesFromPortfolioHoldings()
        {
            foreach (var holding in Portfolio.Values.Where(x => securityTypeOptionEquity.Contains(x.Type) && x.Quantity != 0))
            {
                Log($"Added Trade from Holding {holding.Symbol} with Holding: {holding}");
                // refactor: make this event driven. Publish a trade -> Trades and Positions are updated.
                Trades[holding.Symbol] = new()
                {
                    new(this, holding)
                };
            }
        }
        public IEnumerable<BaseData> GetLastKnownPricesTradeOrQuote(Security security)
        {
            Symbol symbol = security.Symbol;
            if (
                symbol.ID.Symbol.Contains(Statics.Volatility)
                || !HistoryRequestValid(symbol)
                || HistoryProvider == null
                )
            {
                return Enumerable.Empty<BaseData>();
            }

            // Daily bars, irrespective of the subscription resolution: a day is one small row set
            // per warehouse table (cheap to fetch; the R2 handler's day cache answers repeats from
            // memory) and a daily close seeds the price for any resolution the contract runs at.
            // The retry does not change resolution either, it only looks further back.
            var result = new Dictionary<TickType, BaseData>();
            var dailyTradeBars = new Dictionary<DateTime, TradeBar>();
            Func<int, bool> requestData = period =>
            {
                var historyRequests = CreateBarCountHistoryRequests(new[] { symbol }, period, Resolution.Daily)
                    .Select(request =>
                    {
                        // force no fill forward behavior
                        request.FillForwardResolution = null;
                        return request;
                    })
                    // request only those tick types we didn't get the data we wanted
                    .Where(request => !result.ContainsKey(request.TickType))
                    .ToList();
                if (historyRequests.Count == 0)
                {
                    // this shouldn't happen but just in case
                    Error($"GetLastKnownPricesTradeOrQuote(): no history request was created for symbol {symbol} at {Time}");
                    return true;
                }
                foreach (var slice in History(historyRequests))
                {
                    for (var i = 0; i < historyRequests.Count; i++)
                    {
                        var historyRequest = historyRequests[i];
                        var data = slice.Get(historyRequest.DataType);
                        if (data.ContainsKey(symbol))
                        {
                            // keep the last data point per tick type
                            var point = (BaseData)data[symbol];
                            result[historyRequest.TickType] = point;

                            // remember the whole daily trade series for the fill model's volume average
                            if (point is TradeBar tradeBar)
                            {
                                dailyTradeBars[tradeBar.Time] = tradeBar;
                            }
                        }
                    }
                }
                // true when all history requests tick types have a data point
                return historyRequests.All(request => result.ContainsKey(request.TickType));
            };

            // Last 7 tradeable days first; an illiquid contract retries further back, same resolution.
            if (!requestData(1))
            {
                Log($"GetLastKnownPricesTradeOrQuote(): {symbol} no daily trade or quote point in the last 30 tradeable days.");
            }

            // Hand the daily trade series to the initializer's fill model (mean daily volume): one
            // fetch serves both the seed price and the volume average.
            if (dailyTradeBars.Count > 0)
            {
                SeedDailyTradeBars[symbol] = dailyTradeBars.Values.OrderBy(bar => bar.Time).ToList();
            }

            // return the data ordered by time ascending
            return result.Values.OrderBy(data => data.Time);
        }
        /// <summary>
        /// Reconcile QC Position with AMM Algo Position object
        /// </summary>
        public void InternalAudit(OrderEvent? orderEvent = null)
        {
            if (orderEvent?.IsAssignment == true)
            {
                Log($"{Time} InternalAudit: OrderEvent.IsAssignment. Not running InternalAudit as 2 sequential orderEvents adjust option as well as equity position.");
                return;
            }
            var qcPositions = Portfolio.Where(x => x.Value.Quantity != 0).ToDictionary(x => x.Key.ToString(), x => x.Value.Quantity.ToString(CultureInfo.InvariantCulture));
            var algoPositions = Positions.Where(x => x.Value.Quantity != 0).ToDictionary(x => x.Key.ToString(), x => x.Value.Quantity.ToString(CultureInfo.InvariantCulture));

            if (!qcPositions.OrderBy(x => x.Key).SequenceEqual(algoPositions.OrderBy(x => x.Key)))
            {
                Error($"{Time} Portfolio and Positions mismatch!\n" +
                    $"QC POSITIONS: {Humanize(qcPositions)}\n" +
                    $"ALGO POSTIONS: {Humanize(algoPositions)}");
                InitializePositionsFromPortfolioHoldings();
            }
        }

        /// <summary>
        /// Brokerage message event handler. This method is called for all types of brokerage messages.
        /// </summary>
        public override void OnBrokerageMessage(BrokerageMessageEvent messageEvent)
        {
            Log($"Brokerage meesage received - {messageEvent}");
        }

        public HedgingMode GetHedgingMode(Symbol symbol)
        {
            string ticker = Underlying(symbol).Value;

            // A matching hedge schedule may impose its own delta basis for its window.
            if (ScheduledHedgeMode(symbol) is byte scheduled && HedgingModeMap.ContainsKey(scheduled))
            {
                return HedgingModeMap[scheduled];
            }

            // `EquityHedgeMode` is the delta basis (0..4). `HedgingMode` remains as the fallback key so
            // an existing config without the new one keeps working.
            if (Cfg.EquityHedgeMode != null &&
                (Cfg.EquityHedgeMode.ContainsKey(ticker) || Cfg.EquityHedgeMode.ContainsKey(CfgDefault)))
            {
                return HedgingModeMap[AlgoConfig.GetEntry(Cfg.EquityHedgeMode, ticker)];
            }
            return HedgingModeMap[Cfg.HedgingMode.TryGetValue(ticker, out int hedgeMode) ? hedgeMode : Cfg.HedgingMode[CfgDefault]];
        }

        public TimeSpan TimeToMarketClose(Symbol underlying)
        {
            DateTime nextMarketClose = NextMarketClose.TryGetValue(underlying, out nextMarketClose) ? nextMarketClose : GetNextMarketClose(underlying);
            return nextMarketClose.TimeOfDay - Time.TimeOfDay;
        }

        /// <summary>
        /// Release date is referred to as last trading session before earnings release, so adding a day.
        /// </summary>
        /// <param name="underlying"></param>
        /// <returns></returns>
        public bool IsAfterEarningsRelease(Symbol underlying)
        {
            // The post-release window must not extend into the next release's prep window:
            // a quarter shorter than `days` would otherwise put us "after" the previous release
            // on the next release's entry day (CBRS: 06-23 → 08-12, 50 days).
            if (IsPreparingEarningsRelease(underlying)) return false;
            return Time.Date > PreviouReleaseDate(underlying).Date;
        }

        /// <summary>
        /// True inside the post-release window the strategy acts on: the calendar says the release
        /// is behind us (and the next prep window has not started), or config pins the name there
        /// for a theta-capture SIT run. The regime and the profile are both derived from this — a
        /// forced-theta name must be <c>PostEarningsRelease</c> too, or an empty regime set makes
        /// <c>OptionIsTradeable</c> reject the book that was just received.
        /// </summary>
        public bool IsPostEarningsReleaseWindow(Symbol underlying) =>
            IsAfterEarningsRelease(underlying) ||
            (Cfg.ThetaProfileEnabled && ThetaProfileForced(underlying));

        /// <summary>
        /// True when the theta-capture profile should be used for this underlying: the post-release
        /// window holds and theta capture is enabled. The pre-earnings vega-capture profile is the
        /// default everywhere else.
        /// </summary>
        public bool UseThetaProfile(Symbol underlying) =>
            Cfg.ThetaProfileEnabled && IsPostEarningsReleaseWindow(underlying);

        private readonly Dictionary<string, List<(TimeSpan Start, TimeSpan End)>> _noThetaQuotingCache = new();

        /// <summary>
        /// True when the underlying is in the theta profile and the current ET time-of-day is inside
        /// one of its <c>NoThetaQuotingPeriods</c> blackout windows ([start, end)).
        /// </summary>
        public bool IsInNoThetaQuotingPeriod(Symbol underlying)
        {
            if (!UseThetaProfile(underlying)) return false;
            List<(TimeSpan Start, TimeSpan End)> periods = NoThetaQuotingPeriods(underlying);
            if (periods.Count == 0) return false;
            TimeSpan tod = Time.TimeOfDay;
            foreach ((TimeSpan start, TimeSpan end) in periods)
            {
                bool inside = end > start ? (tod >= start && tod < end) : (tod >= start || tod < end);
                if (inside) return true;
            }
            return false;
        }

        /// <summary>True while the deterministic OFI burst alerter has option quoting offline.</summary>
        public bool IsOfiBurstOffline(Symbol underlying)
        {
            return OfiAlerter != null && OfiAlerter.IsOffline(underlying, UtcTime);
        }

        /// <summary>True while an option contract is off-market after an IB condition cancel.</summary>
        private bool IsOptionConditionCancelCooldown(Symbol symbol, out DateTime until)
        {
            until = default;
            if (!_optionConditionCanceledUntil.TryGetValue(symbol, out DateTime when)) return false;
            if (Time < when)
            {
                until = when;
                return true;
            }
            _optionConditionCanceledUntil.TryRemove(symbol, out _);
            return false;
        }

        /// <summary>
        /// Parks an option after its resting limit order was cancelled by the IB conditional cancel
        /// band: keep the sweep state/anchors, keep the contract off-market for the configured wait,
        /// then resume quoting (the sweep walk continues from the original clock, not from ratio 0).
        /// </summary>
        protected void NoteOptionConditionCanceled(OrderTicket ticket)
        {
            if (ticket == null || ticket.Symbol.SecurityType != SecurityType.Option) return;
            double waitSeconds = Math.Max(0.0, Cfg.OptionCancelBandWaitSeconds);
            DateTime until = Time + TimeSpan.FromSeconds(waitSeconds);
            if (waitSeconds > 0 && _optionConditionCanceledUntil.TryGetValue(ticket.Symbol, out DateTime existingUntil) && existingUntil == until)
            {
                return; // duplicate order event for the same cancel
            }
            if (waitSeconds > 0)
            {
                _optionConditionCanceledUntil[ticket.Symbol] = until;
                _optionConditionCancelPendingResume[ticket.Symbol] = until;
            }
            OrderDirection direction = Num2Direction(ticket.Quantity);
            RiskScenarioHandler?.NoteConditionCancel(ticket.Symbol, direction);
            Log($"{Time} OptionCancelBand: {ticket.Symbol} condition-canceled LeanID={ticket.OrderId} — " +
                $"sweep parked, off market {waitSeconds:0.#}s (resume at {until:HH:mm:ss}).");
        }

        /// <summary>Clears the off-market park once a new ticket for the contract is stored.</summary>
        private void ClearOptionConditionCancel(Symbol symbol)
        {
            _optionConditionCanceledUntil.TryRemove(symbol, out _);
            _optionConditionCancelPendingResume.TryRemove(symbol, out _);
        }

        private void LogOfiBlocked(Symbol underlying, string gate)
        {
            OfiAlerter?.LogBlocked(underlying, UtcTime, gate);
        }

        /// <summary>
        /// Cancels working option order tickets for one underlying (OFI burst offline entry).
        /// Equity hedge orders are untouched.
        /// </summary>
        public int CancelOptionTicketsForUnderlying(Symbol underlying, string reason)
        {
            if (IsWarmingUp) return 0;
            List<OrderTicket> tickets;
            lock (orderTickets)
            {
                tickets = orderTickets.SelectMany(t => t.Value).ToList();
            }
            int canceled = 0;
            foreach (OrderTicket ticket in tickets)
            {
                if (ticket.Symbol.SecurityType != SecurityType.Option) continue;
                if (Underlying(ticket.Symbol) != underlying) continue;
                if (!orderSubmittedPartialFilledUpdated.Contains(ticket.Status)) continue;
                if (ticket.CancelRequest != null && ticket.CancelRequest.Status != OrderRequestStatus.Error) continue;
                string tag = QuickLog(new Dictionary<string, string>
                {
                    { "topic", "CANCEL" },
                    { "action", $"OfiBurst. Canceling {ticket.Symbol} OCAGroup/Type: {ticket.OcaGroup}/{ticket.OcaType}. reason={reason}" },
                });
                Cancel(ticket, tag);
                canceled++;
            }
            Combos?.CancelUnderlying(underlying, $"CancelOptionTicketsForUnderlying: {reason}");
            return canceled;
        }

        private List<(TimeSpan Start, TimeSpan End)> NoThetaQuotingPeriods(Symbol underlying)
        {
            string ticker = underlying.SecurityType == SecurityType.Option
                ? underlying.ID.Underlying.Symbol
                : underlying.Value;
            if (_noThetaQuotingCache.TryGetValue(ticker, out var cached))
            {
                return cached;
            }

            var periods = new List<(TimeSpan, TimeSpan)>();
            if (Cfg.NoThetaQuotingPeriods != null)
            {
                if (!Cfg.NoThetaQuotingPeriods.TryGetValue(ticker, out List<List<string>> raw) &&
                    !Cfg.NoThetaQuotingPeriods.TryGetValue(CfgDefault, out raw))
                {
                    raw = null;
                }
                if (raw != null)
                {
                    foreach (List<string> pair in raw)
                    {
                        if (pair == null || pair.Count < 2 ||
                            !TryParseClock(pair[0], out TimeSpan start) ||
                            !TryParseClock(pair[1], out TimeSpan end))
                        {
                            Log($"{Time} NoThetaQuotingPeriods: {ticker} ignoring malformed period " +
                                $"[{string.Join(", ", pair ?? new List<string>())}].");
                            continue;
                        }
                        periods.Add((start, end));
                    }
                }
            }
            _noThetaQuotingCache[ticker] = periods;
            return periods;
        }

        private static bool TryParseClock(string text, out TimeSpan value)
        {
            value = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (TimeSpan.TryParse(text.Trim(), System.Globalization.CultureInfo.InvariantCulture, out value))
            {
                return true;
            }
            string[] parts = text.Trim().Split(':');
            if (parts.Length >= 2 && parts.Length <= 3 &&
                int.TryParse(parts[0], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int hour) &&
                int.TryParse(parts[1], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int minute))
            {
                int second = 0;
                if (parts.Length == 3 &&
                    !int.TryParse(parts[2], System.Globalization.NumberStyles.Integer,
                        System.Globalization.CultureInfo.InvariantCulture, out second))
                {
                    return false;
                }
                value = new TimeSpan(hour, minute, second);
                return true;
            }
            return false;
        }

        private bool ThetaProfileForced(Symbol underlying)
        {
            if (Cfg.ThetaProfileForce == null || Cfg.ThetaProfileForce.Count == 0)
            {
                return false;
            }
            string ticker = underlying.SecurityType == SecurityType.Option
                ? underlying.ID.Underlying.Symbol
                : underlying.Value;
            return Cfg.ThetaProfileForce.Contains(ticker);
        }

        public bool IsReleaseDate(Symbol underlying)
        {
            DateTime releaseDate = NextReleaseDate(underlying);
            return Time.Date == releaseDate.Date;
        }

        public bool IsPreparingEarningsRelease(Symbol underlying)
        {
            DateTime releaseDate = NextReleaseDate(underlying);
            int prepDays = Cfg.PrepareEarningsPeriodDays.TryGetValue(underlying, out prepDays) ? prepDays : Cfg.PrepareEarningsPeriodDays[CfgDefault] - 1;
            prepDays = Math.Max(prepDays, 0);
            return Time.Date >= releaseDate - TimeSpan.FromDays(prepDays) && Time.Date <= releaseDate;
        }
        public bool IsReducingAbsEquityPosition(Symbol underlying)
        {
            TimeRange timeRange = AlgoConfig.GetTimeRange(AlgoConfig.GetEntry(Cfg.TimeRangeReduceAbsDeltaPosition, Underlying(underlying).Value));
            return IsReleaseDate(underlying) && timeRange.Start <= Time.TimeOfDay && Time.TimeOfDay <= timeRange.End;
        }
        public decimal QuantityToTargetHolding(Symbol symbol)
        {
            if (TargetHoldings.TryGetValue(symbol, out decimal targetQuantity))
            {
                return targetQuantity - Portfolio[symbol].Quantity;
            }
            return 0;
        }

        public OrderTicket? GetOrderTicket(Symbol symbol, OrderType orderType)
        {
            return orderTickets.TryGetValue(symbol, out List<OrderTicket> tickets) ? tickets.FirstOrDefault(t => t.OrderType == orderType) : null;
        }
    }
}
