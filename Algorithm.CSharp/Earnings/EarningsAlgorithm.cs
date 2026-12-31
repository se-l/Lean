/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using MathNet.Numerics.LinearAlgebra;
using Newtonsoft.Json;
using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Logging;
using QuantConnect.Algorithm.CSharp.Core.Indicators;
using QuantConnect.Algorithm.CSharp.Core.IO;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Configuration;
using QuantConnect.Data;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;
using QuantConnect.Util;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Earnings
{
    public class EarningsAlgorithm : Foundations
    {
        private EarningsAlgorithmConfig CfgAlgo;
        private readonly string CfgAlgoName = "EarningsAlgorithmConfig.json";
        private RabbitMQClient rMQClient;
        private SurfaceStreamClient _surfaceStreamClient;
        private readonly Dictionary<(Symbol Symbol, string SurfaceId), DateTime> _lastSurfaceStreamTs = new();
        private readonly object _surfaceStreamGate = new();

        /// <summary>
        /// Minimum spacing between automatic recovery requests for the same underlying. An empty
        /// answer must not turn the restart watchdog into a request loop.
        /// </summary>
        private static readonly TimeSpan TargetPortfolioRecoveryInterval = TimeSpan.FromMinutes(5);

        /// <summary>Last automatic recovery request per underlying (algorithm time).</summary>
        private readonly Dictionary<Symbol, DateTime> _lastTargetPortfolioRecoveryRequest = new();

        /// <summary>
        /// Spot (from the request's own market data snapshot) of each sent TargetPortfolio request,
        /// keyed by underlying ticker and the request timestamp the response echoes. Used to anchor
        /// the UnderlyingMovedX2RequestTargetPortfolio jump on the spot the book was requested at;
        /// also the fallback when the response does not carry a spot (older mind build, or a cached
        /// pre-spot payload).
        /// </summary>
        private readonly ConcurrentDictionary<(string Underlying, string Ts), decimal> _targetPortfolioRequestSpot = new();

        /// <summary>
        /// Run identity for telemetry. Shape: <utc trigger stamp>-<container>-<underlyings>-<start>-<hex>./// <summary>
        /// Telemetry run id: `yyyyMMdd-HHmmss` (UTC trigger time) - underlyings - start date - 6 hex.
        /// The stamp leads so a descending sort puts the most recent run on top; the hash keeps two
        /// runs started in the same second distinct.
        /// </summary>
        private string BuildRunId()
        {
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string underlyings = string.Join(",", Cfg.Ticker.Where(t => !string.IsNullOrWhiteSpace(t)));
            // Cfg.StartDate is the configured backtest start (CfgAlgo overrides Cfg); QCAlgorithm's
            // StartDate is still the engine default at this point. Live runs have no window.
            DateTime configuredStart = Cfg.StartDate;
            string start = configuredStart.Year < 1990 ? "live" : configuredStart.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            string salt = Guid.NewGuid().ToString("N").Substring(0, 6);
            // Carry the container tag (CONTAINER_NAME=bt.AMAT.NoHoldings) inside the id: it is how a
            // run is recognised in the snap table and the dashboards, and it has to survive into the
            // OTLP resource attribute. The stamp stays first so newest-first sorting still works.
            string tag = Environment.GetEnvironmentVariable("CONTAINER_NAME");
            string scope = string.IsNullOrWhiteSpace(tag) ? underlyings : $"{tag.Trim()}-{underlyings}";
            return $"{stamp}-{scope}-{start}-{salt}";
        }

        public override bool HasActiveRequests() => rMQClient?.HasActiveRequests() ?? false;

        public override bool BrokerConnected => rMQClient?.IsConnected ?? false;

        public override bool HasPendingDecisionRequest() => rMQClient?.HasPendingDecisionRequest() ?? false;
        public override void Initialize()
        {
            string foundationsJson = File.ReadAllText(FoundationsConfigFileName);
            Cfg = JsonConvert.DeserializeObject<FoundationsConfig>(foundationsJson);
            Cfg.OverrideWithEnvironmentVariables<FoundationsConfig>();
            string algoJson = File.ReadAllText(CfgAlgoName);
            CfgAlgo = JsonConvert.DeserializeObject<EarningsAlgorithmConfig>(algoJson);
            CfgAlgo.OverrideWithEnvironmentVariables<EarningsAlgorithmConfig>();
            Cfg.OverrideWith(CfgAlgo); // Override with config
            File.Copy($"./{FoundationsConfigFileName}", Path.Combine(Globals.PathAnalytics, FoundationsConfigFileName));
            File.Copy($"./{CfgAlgoName}", Path.Combine(Globals.PathAnalytics, CfgAlgoName));

            // Run identity for telemetry. Shape: <utc trigger stamp>-<underlyings>-<start date>-<6 hex>.
            // Lexicographically descending therefore lists the newest run first, and the run id is a
            // single filter in the backend (it is exported as the lean.run_id resource attribute).
            string runId = BuildRunId();
            OpenTelemetryLogHandler.SetRunId(runId, LiveMode ? "live" : "backtest");
            Log($"{Time} EarningsAlgorithm.Initialize: telemetry run id {runId}");

            pricer = new RustPricingPool(CfgAlgo.PricerConcurrency);
            RustPricingPool.Logger = msg => Log(msg);
            PricerBudget.MetricsSink = (name, value, attrs) => OpenTelemetryLogHandler.Metric(name, value, attrs);
            Log($"Starting in-process RustPricingPool ... (workers={pricer.Budget.Capacity}" +
                $"{(CfgAlgo.PricerConcurrency > 0 ? " from PricerConcurrency" : " = CPU count")})");

            rMQClient = new(this);
            rMQClient.ConnectAsync(CfgAlgo.MQHost, CfgAlgo.MQPort, CfgAlgo.MQUser, CfgAlgo.MQPass, CfgAlgo.MQVirtualHost);
            Log($"Connecting to RabbitMQ: {CfgAlgo.MQHost}:{CfgAlgo.MQPort} VHost: {CfgAlgo.MQVirtualHost} ...");

            // Best-effort mirror of desired option legs to the Massive broker vhost, where
            // broker-ibkr consumes ibkr.target.options. Separate from calc-engine RabbitMQClient.
            InitializeTargetOptionLegPublisher(
                CfgAlgo.MQHost,
                CfgAlgo.MQPort,
                CfgAlgo.MQUser,
                CfgAlgo.MQPass,
                Config.Get("MQVirtualHostMassiveBroker", "/"),
                Config.Get("target-option-legs-exchange", "ibkr.target.options"));

            // Live config deltas: its own connection (the client above owns the catch-all reply
            // queue). Fails open — a broker hiccup must never block Initialize.
            ConfigUpdates = new ConfigUpdateChannel(
                this,
                ConfigUpdateChannel.ResolveInstanceId(),
                CfgAlgo,
                foundationsJson,
                algoJson,
                runId);
            ConfigUpdates.Start(CfgAlgo.MQHost, CfgAlgo.MQPort, CfgAlgo.MQUser, CfgAlgo.MQPass, CfgAlgo.MQVirtualHost);

            UtilityOrderFactory utilityOrderFactory = new (typeof(UtilityOrderEarnings), typeof(UtilityThetaCapture));
            InitializeAlgo(utilityOrderFactory);
            SetStartDate(CfgAlgo.StartDate);
            SetEndDate(CfgAlgo.EndDate);

            // After release date. Reset the target holdings
            foreach (string s in Cfg.Ticker)
            {
                Symbol symbol = Securities[s].Symbol;
                SetTargetHoldingsToZeroAfterEarnings(symbol);
                Schedule.On(DateRules.EveryDay(symbol), TimeRules.At(1, 0),
                    () => SetTargetHoldingsToZeroAfterEarnings(
                        symbol)); // Not just at midnight, but on algo start and better keep this, dont overwrite dict.
            }

            // Research plane: one ClickHouse snapshot row per 30 min of backtest time. Registered
            // AFTER InitializeAlgo — Securities[string] only resolves once the security is added.
            Cfg.Ticker.Where(s => !string.IsNullOrWhiteSpace(s)).DoForEach(s => ScheduleSnaps(Securities[s].Symbol, TimeSpan.FromMinutes(30)));
            
            Schedule.On("SetTargetHoldingsFromTargetPortfolios", DateRules.EveryDay(symbolSubscribed), TimeRules.AfterMarketOpen(symbolSubscribed, minutesAfterOpen: 4), SetTargetHoldingsFromTargetPortfolios);
            Schedule.On("SetPricingStrategies", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(1)), SetPricingStrategies);
            // Restart recovery: a daily schedule does not replay a time that has already passed, and
            // the surface stream can still be empty at the start+2min fetch. Re-check every minute so
            // a process started after the SOD request time asks for a book as soon as a surface exists.
            if (LiveMode)
            {
                Schedule.On("EnsureTargetPortfolioRequested", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(1)), EnsureTargetPortfolioRequested);
            }
            Schedule.On("LogDifferenceTargetHoldingsOrderTickets", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(5)), LogDifferenceTargetHoldingsOrderTickets);
            // Schedule.On("FetchTargetPortfolios", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(15)), FetchTargetPortfolios); // Only runs if marketRegime is matching. refactor
            Schedule.On("FetchPfRiskScenarios", DateRules.EveryDay(symbolSubscribed), TimeRules.Every(TimeSpan.FromMinutes(15)), FetchPfRiskScenarios); // Only runs if marketRegime is matching. refactor
            ScheduleRegularRequestStressTestDs(startTime: new TimeSpan(0, 15, 50, 0), endTime: new TimeSpan(0, 16, 10, 0));

            foreach (string tickerStr in ticker)
            {
                Equity equity = Securities[tickerStr] as Equity;
                if (UseSurfaceStream)
                {
                    // LIVE PUSH: the surface producer publishes both products to surface.<UNDERLYING>
                    // on the config's own event grid. No request is sent from here; the subscription
                    // is started once, after the ticker loop.
                    Log($"{Time} InitializeAlgo: live surfaces from MQ stream " +
                        $"(execution={ExecutionSurfaceId}, risk={RiskSurfaceId}); no calibration requests.");
                }
                else if (SurfaceFromRabbitMq)
                {
                    // MQ BACKTEST ONLY: a 0.5% move asks the calc-engine for a fresh calibration.
                    // This used to be wired only when LiveMode, so a backtest with
                    // surface-mode=rabbitmq never sent a single request.
                    UnderlyingMovedX[(equity.Symbol, 0.005m)].UnderlyingMovedXEvent += (sender, e) => RequestSSVICalibration((Equity)Securities[e]);

                    // A quiet tape sends nothing, which makes the MQ path untestable in a backtest.
                    // A fixed cadence is opt-in: 0 disables it.
                    int calibrationIntervalMinutes = Config.GetInt("ssvi-calibration-interval-minutes", 0);
                    if (calibrationIntervalMinutes > 0)
                    {
                        Schedule.On($"RequestSsviCalibration-{equity.Symbol.Value}", DateRules.EveryDay(equity.Symbol),
                            TimeRules.Every(TimeSpan.FromMinutes(calibrationIntervalMinutes)),
                            () => RequestSSVICalibration(equity));
                        Log($"{Time} InitializeAlgo: SSVI calibration requested every {calibrationIntervalMinutes} min for {equity.Symbol} (plus 0.5% moves).");
                    }
                }
                else
                {
                    Log($"{Time} Backtest: surfaces arrive as slice data (surface-mode={SurfaceMode}); no MQ calibration requests.");
                }

                // Schedules Events only if a earnings release is in preparation
                var releaseDate = NextReleaseDate(equity.Symbol, StartDate);
                
                foreach (TimeSpan requestTime in ScheduledTargetPortfolioTimes(equity.Symbol))
                {
                    string label = requestTime.TotalSeconds % 60 == 0
                        ? $"{requestTime.Hours:00}:{requestTime.Minutes:00}"
                        : $"{requestTime.Hours:00}:{requestTime.Minutes:00}:{requestTime.Seconds:00}";
                    Schedule.On($"FetchTargetPortfolios {label}", DateRules.EveryDay(symbolSubscribed), TimeRules.At(requestTime), FetchTargetPortfolios);
                }
                
                if (false && IsPreparingEarningsRelease(equity.Symbol) || Cfg.ThetaProfileEnabled)
                {
                    if (TargetPortfolioMoveTriggers.TryGetValue(equity.Symbol, out TargetPortfolioMoveTrigger moveTrigger))
                    {
                        moveTrigger.TargetPortfolioMoveEvent +=
                            (object sender, Symbol underlying) =>
                            {
                                Log($"{Time} UnderlyingMovedX2RequestTargetPortfolio: {underlying} {moveTrigger.ChangeToAlert} event fired: FetchTargetPortfolios({underlying}) anchor={moveTrigger.ReferencePrice:0.00##}");
                                RequestTargetPortfolios(underlying, scheduled: true);
                            };
                    }
                    else
                    {
                        Error($"{Time} InitializeAlgo: no TargetPortfolioMoveTrigger registered for {equity.Symbol} — target-portfolio jump trigger disabled.");
                    }
                }
                if (IsPreparingEarningsRelease(equity.Symbol))
                {
                    Schedule.On(DateRules.On(releaseDate), TimeRules.At(new TimeSpan(0, 23, 0, 0)), () =>
                    {
                        Log($"{Time} Clearing MarginalWeightedDNLV, TargetPortfolios and TargetHoldings");
                        MarginalUtility.Clear();
                        ClearTargetPortfolios(equity.Symbol);
                        ClearTargetHoldings(equity.Symbol);
                    });
                }
            }

            rMQClient.EventHandlerConnected += OnWSConnected;
            rMQClient.RegisterEventHandler<TargetPortfoliosEventArgs>(ChannelPb.TargetPortfolio, OnResponseTargetPortfolios);
            rMQClient.RegisterEventHandler<ResultStressTestDsEventArgs>(ChannelPb.StressTestDs, OnResultStressTestDs);
            rMQClient.RegisterEventHandler<CmdCfgOverrideEventArgs>(ChannelPb.CmdCfgOverride, OnCmdCfgOverride);
            rMQClient.RegisterEventHandler<ResponseSSVICalibrationEventArgs>(ChannelPb.RequestSsviCalibration, OnResponseSSVICalibration);
            rMQClient.RegisterEventHandler<ResponsePfRiskScenariosEventArgs>(ChannelPb.RequestPfRiskScenarios, OnResponsePfRiskScenarios);

            if (UseSurfaceStream)
            {
                StartSurfaceStream(ticker);
            }

            MarketRegimesChangeEventHandler += (object sender, MarketRegimesChangeEventArgs e) => RequestPfRiskScenarios(e.Symbol);
            
            AfterInitializeAlgo();
        }

        protected override void AfterInitializeAlgo()
        {
            base.AfterInitializeAlgo();

            // Repeating schedules are skipped during warm-up; run them once here, before trading starts.
            SetPricingStrategies();
            FetchTargetPortfolios();
            FetchPfRiskScenarios();
            LogDifferenceTargetHoldingsOrderTickets();

            Cfg.Ticker.DoForEach(s => SetTargetHoldingsToZeroAfterEarnings(Securities[s].Symbol));

            // This is especially for algo restarts mid day. Wouldn't want TargetHoldings to be set to default 0, and closing positions meant to be held until earnings release.
            Cfg.Ticker
                .Select(s => Securities[s].Symbol)
                .Where(underlying => IsPreparingEarningsRelease(underlying))
                .DoForEach(underlying => RequestTargetPortfolios(underlying, force:true));

            // Given symbols are now lazily subscribed to, became necessary to call this after holdings from IB have been loaded. Likely want to have this as a callback not time scheduled.
            Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + TimeSpan.FromMinutes(1)), () => Cfg.Ticker.DoForEach(s => SetTargetHoldingsToZeroAfterEarnings(Securities[s].Symbol)));  // patch PEP
            
            Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + TimeSpan.FromMinutes(2)), FetchTargetPortfolios);
        }

        private MarketDataSnapByUnderlyingPb GetMarketDataSnapUnderlyingOnly(Symbol underlying, bool excludeStaleData = true)
        {
            MarketDataSnapByUnderlyingPb marketDataSnap = new();
            
            marketDataSnap.Underlying = underlying;
            marketDataSnap.Ts = Time.ToString(DatetTmeFmtProto, CultureInfo.InvariantCulture);

            // Mid first, last trade as the fallback: the stress test is surface-driven and consumes this
            // one number as s0, so a zero here silently kills the request on the mind side.
            decimal spot = MidPrice(underlying);
            if (spot <= 0)
            {
                spot = Securities[underlying].Price;
            }
            marketDataSnap.UnderlyingPrice = (float)spot;

            return marketDataSnap;
        }

        public override void OnData(Slice slice)
        {
            base.OnData(slice);

            if (IsWarmingUp) return;

            // Reprice live sweep orders from the clock (mutation, throttled per equity inside).
            RepriceSweepOrders();
        }

        private void RepriceSweepOrders()
        {
            foreach (string s in Cfg.Ticker)
            {
                Equity equity = ToEquity(Securities[s].Symbol);
                RiskScenarioHandler.RepriceLaggingSweepOrders(equity);
            }
        }

        public override void OnOrderEvent(OrderEvent orderEvent)
        {
            if (orderEvent == null) return;
            if (!Cfg.Ticker.Contains(Underlying(orderEvent.Symbol).Value))
            {
                Log($"{Time} OnOrderEvent(): OrderEvent {orderEvent}. Not in Ticker for this job. Ignoring...");
                return;
            }
            OnOrderEventDelayed(orderEvent);
        }


        /// <summary>
        /// 2 Assumptions: Cannot quote on both sides of the spread and only 1 ticket per Symbol.
        /// </summary>
        /// <param name="orderEvent"></param>
        private void HandleSpreadBuffers(OrderEvent orderEvent, bool conditionCancel = false)
        {
            OrderTicket ticket = orderEvent.Ticket ?? Transactions.GetOrderTicket(orderEvent.OrderId);
            if (ticket == null) return;
            if (ticket.OrderType is OrderType.ComboLimit or OrderType.ComboLegLimit) return;
            Symbol symbol = ticket.Symbol;
            if (symbol.SecurityType != SecurityType.Option) return;


            OrderDirection direction = Num2Direction(ticket.Quantity);
            var buffers = SpreadBuffers[direction];

            // Instantiate if missing
            if (!buffers.TryGetValue(symbol, out SpreadBuffer spreadBuffer))
            {
                spreadBuffer = new(this, (Option)Securities[symbol], direction);
                buffers[symbol] = spreadBuffer;
            }

            if (conditionCancel)
            {
                // A condition cancel keeps the contract off-market for a wait and then resumes the
                // same sweep; keep the intra-spread buffer position instead of resetting to the touch.
                spreadBuffer.ParkForConditionCancel();
            }
            else
            {
                spreadBuffer.Update(ticket);
            }
        }

        /// <summary>
        /// True when a Canceled option order was taken out by the IB conditional cancel band rather
        /// than by a Lean-side cancel (OFI, OCA, target change, EOD). In backtest the band is
        /// simulated by SimulateOptionCancelBand, which cancels locally with an "IBCancelBand hit"
        /// tag; in live IB cancels broker-side and there is no local cancel request.
        /// </summary>
        private bool IsConditionCanceledOptionOrder(OrderEvent orderEvent, OrderTicket ticket)
        {
            if (orderEvent.Status is not (OrderStatus.Canceled or OrderStatus.Invalid)) return false;
            if (ticket == null || ticket.Symbol.SecurityType != SecurityType.Option) return false;
            var conditions = ticket.Conditions;
            if (conditions == null || conditions.Count == 0) return false;
            if (!string.IsNullOrEmpty(orderEvent.Message) &&
                orderEvent.Message.IndexOf("Conditional", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
            if (orderEvent.Status != OrderStatus.Canceled) return false;
            CancelOrderRequest cancelRequest = ticket.CancelRequest;
            if (cancelRequest != null)
            {
                string tag = cancelRequest.Tag ?? string.Empty;
                return tag.IndexOf("IBCancelBand", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            // In backtest, SimulateOptionCancelBand cancels locally and sets the tag above; a
            // Canceled conditioned order with no local CancelRequest is an OCA sibling cancelled by
            // BacktestingBrokerage when another leg filled, not a condition cancel. In live, IB
            // cancels broker-side on the condition and there is no local cancel request.
            return LiveMode;
        }

        /// <summary>
        /// Became a tad too complicated. refactor into more fine-grained event handlers...
        /// </summary>
        /// <param name="orderEvent"></param>
        private void OnOrderEventDelayed(OrderEvent orderEvent)
        {
            ConsumeSignal();
            OrderEvents.Add(orderEvent);

            OrderTicket canceledTicket = null;
            bool conditionCancel = false;
            if (orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
            {
                canceledTicket = orderEvent.Ticket ?? Transactions.GetOrderTicket(orderEvent.OrderId);
                conditionCancel = IsConditionCanceledOptionOrder(orderEvent, canceledTicket);
                var canceledConditions = canceledTicket?.Conditions;
                if (canceledConditions != null && canceledConditions.Count > 0)
                {
                    Log($"{Time} IBCancelBand ORDER {orderEvent.Status.ToString().ToUpperInvariant()} {orderEvent.Symbol} " +
                        $"LeanID={orderEvent.OrderId} message={orderEvent.Message} conditions=[{string.Join(" | ", canceledConditions)}]");
                }
            }

            (OrderEventWriters.TryGetValue(Underlying(orderEvent.Symbol), out OrderEventWriter writer)
                    ? writer
                    : OrderEventWriters[orderEvent.Symbol] =
                        new(this, (Equity)Securities[Underlying(orderEvent.Symbol)]))
                .Write(orderEvent);

            lock (orderTickets)
            {
                if (orderTickets.ContainsKey(orderEvent.Symbol))
                {
                    orderTickets[orderEvent.Symbol].RemoveAll(t => orderFilledCanceledInvalid.Contains(t.Status));
                }
            }

            Symbol underlying = Underlying(orderEvent.Symbol);

            if (orderEvent.Status is OrderStatus.Filled or OrderStatus.PartiallyFilled)
            {
                UpdateOrderFillData(orderEvent);

                // Fill-latency analytics: option fills anchor the hedge-lag clock; equity fills
                // (the hedge) are measured against the last option fill of the same underlying.
                try
                {
                    Symbol uL = Underlying(orderEvent.Symbol);
                    double spotL = uL != null && Securities.ContainsKey(uL) ? (double)Securities[uL].Price : 0.0;
                    double qtyL = (double)orderEvent.FillQuantity;
                    if (orderEvent.Symbol.SecurityType == SecurityType.Option)
                    {
                        Security secL = Securities[orderEvent.Symbol];
                        Latency.OnOptionFill(orderEvent.Symbol, orderEvent.UtcTime,
                            Math.Sign(qtyL), Math.Abs(qtyL), (double)orderEvent.FillPrice, spotL,
                            (double)(secL.Symbol.SecurityType == SecurityType.Option ? 100 : 1));
                    }
                    else if (orderEvent.Symbol.SecurityType == SecurityType.Equity && uL != null)
                    {
                        Latency.OnHedgeFill(uL, orderEvent.UtcTime, qtyL, (double)orderEvent.FillPrice);
                    }
                }
                catch (Exception latencyError)
                {
                    Log($"{Time} LatencyTracker: {latencyError.Message}");
                }

                // Urgent first. Cancel other tickets. Hedge delta.
                CancelOcaGroup(orderEvent);
                CancelOptionTicketsWithSameDeltaSign(orderEvent.Symbol);

                // Only an OPTION fill invalidates the option scenario set - its holdings, entry IVs and
                // utilities were computed against the option book. An EQUITY hedge fill used to wipe
                // BestOrder and the sweep clock as well, and the delta hedge fills constantly, so every
                // option quote after a hedge fill lost its sweep and silently fell back to the model
                // price (visible as "no sweep IV ... bestOrder=none" right after the hedge fill).
                if (orderEvent.Symbol.SecurityType == SecurityType.Option)
                {
                    RiskScenarioHandler.ClearScenarios(ToEquity(Underlying(orderEvent.Symbol)));
                }

                var trades = WrapToTrade(orderEvent);
                ApplyToPosition(trades);

                PfRisk.CheckHandleDeltaRiskExceedingBand(orderEvent.Symbol);
                RiskProfiles[Underlying(orderEvent.Symbol)].Update();

                // Not urgent
                LogOrderEvent(orderEvent);

                Publish(new TradeEventArgs(trades));

                LogOnEventOrderFill(orderEvent);

                InternalAudit(orderEvent);
                
                LogPositions();
                
                TaskHandler.Add("RunSignals", new Task(() => RunSignals(orderEvent.Symbol)));
                TaskHandler.Add("RequestStressTestDs", new Task(() =>
                {
                    SnapPositions();
                    RequestStressTestDs(underlying);
                }));


                // Earnings algo specific. On Option fills, want to rerun the target portfolio
                if (orderEvent.Symbol.SecurityType == SecurityType.Option)
                {
                    TaskHandler.Add("OnOptionFill", new Task(() =>
                    {
                        LastDeltaAcrossDsOptionsOnly.Remove(Underlying(orderEvent.Symbol));

                        // The theta rebuild replaces the whole target map (book ∪ holdings), so
                        // wiping it here first only erases the exit targets of every held contract
                        // the cached book no longer names. The earnings path still merges into the
                        // existing map (Math.Min/Max across books) and needs the clean slate.
                        bool thetaProfile = UseThetaProfile(underlying);
                        if (!thetaProfile)
                        {
                            ClearTargetHoldings(underlying);
                        }
                        ReduceTargetPortfolios(underlying, orderEvent.Symbol, orderEvent.FillQuantity);
                        SetTargetHoldingsFromTargetPortfolios(underlying); // After earnings
                        CancelOrdersNotAlignedWithTargetPortfolio();

                        // Theta capture (post-earnings carry book) takes its target from the schedule
                        // (RequestTargetPortfolioOnMinAfterOpen) and from the configured UnderlyingMovedX jumps only.
                        if (!thetaProfile || Cfg.ThetaRequestPortfolioOnFill)
                        {
                            RequestTargetPortfolios(underlying); // Before earnings
                        }
                        else
                        {
                            LogOncePerDay($"ThetaRequestOnFillOff:{underlying.Value}",
                                $"{Time} OnOptionFill: {underlying} fill — per-fill target-portfolio request suppressed " +
                                $"(ThetaRequestPortfolioOnFill=false); the book is taken from the schedule and " +
                                $"UnderlyingMovedX jumps only.");
                        }

                        RequestPfRiskScenarios(underlying);
                        if (!LiveMode)
                        {
                            (_snapWriter ??= new SnapWriter(this)).Write(underlying);
                            (_observationWriter ??= new ObservationWriter(this)).Write(underlying);
                        }
                    }));
                }
            }
            // if canceled and pre-earnings release before market , enqueue pfrisk fetch 
            else if (
                (orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
                && ActiveRegimes.TryGetValue(ToEquity(Underlying(orderEvent.Symbol)), out HashSet<MarketRegime> regimes) && regimes.Contains(MarketRegime.PreEarningsReleaseBeforeMarketClose)
            )
            {
                LogOrderEvent(orderEvent);
                TaskHandler.Add("RequestPfRiskScenarios", new Task(() =>
                {
                    LastDeltaAcrossDsOptionsOnly.Remove(Underlying(orderEvent.Symbol));
                    RequestPfRiskScenarios(underlying);
                }));
            }

            // A terminal ticket ends that contract's sweep clock: the next submission for the same
            // contract freezes fresh anchors from the then-current book and surface. A condition
            // cancel is the exception: the contract is only temporarily off-market and resumes the
            // same sweep walk (anchors, clock and frontier membership) after the wait.
            if (orderFilledCanceledInvalid.Contains(orderEvent.Status))
            {
                if (conditionCancel)
                {
                    NoteOptionConditionCanceled(canceledTicket);
                }
                else
                {
                    RiskScenarioHandler.ClearSweep(orderEvent.Symbol);
                }
            }

            Combos?.OnOrderEvent(orderEvent);
            HandleSpreadBuffers(orderEvent, conditionCancel);
        }

        private void LogDifferenceTargetHoldingsOrderTickets()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            foreach (var kvp in TargetHoldings)
            {
              try
              {
                Symbol symbol = kvp.Key;
                decimal quantityToOrder = kvp.Value - Portfolio[symbol].Quantity;
                if (quantityToOrder == 0) continue;
                if (!orderTickets.TryGetValue(symbol, out List<OrderTicket> _))
                {
                    var option = (Option)Securities[symbol];
                    IUtilityOrder util = UtilityOrderFactory.Create(this, option,
                        SignalQuantity(symbol, Num2Direction(quantityToOrder)), MidPrice(option.Symbol));
                    Core.Holding holding = new(symbol, Math.Sign(quantityToOrder));
                    double marginalUtility = MarginalUtility.TryGetValue(holding, out marginalUtility) ? marginalUtility : 0;
                    Error($"{Time} No order ticket present for {symbol}. Remaining Quantity to fill: {quantityToOrder}. Marginal utility: {marginalUtility:0.00}, Util: {util:0.00} UUtil: {util.Utility:0.00} UEquity: {util.UtilityEquityPosition:0.00} UGamma: {util.UtilityGamma:0.00}");
                }
              }
              catch (Exception error)
              {
                  // Diagnostic-only event: a failing utility must not end the run.
                  Error($"{Time} LogDifferenceTargetHoldingsOrderTickets: {kvp.Key} skipped — {error.Message}");
              }
            }
        }

        private static string Portfolio2String(TargetPortfolioPb portfolio)
        {
            return portfolio == null ? "" : string.Join(", ", portfolio.Holdings.Values.Select(v => $"{v.Symbol}: {v.Quantity}"));
        }

        private void SetTargetHoldingsFromTargetPortfolios()
        {
            equities.DoForEach(SetTargetHoldingsFromTargetPortfolios);
        }

        private void SetTargetHoldingsFromTargetPortfolios(Symbol underlying)
        {
            // These 2 conditions are weird. Funtion names says set it equal to target, but then it's not done. Rather move these conditions up the stack or rename the function.
            bool thetaProfile = UseThetaProfile(underlying);
            if (IsAfterEarningsRelease(underlying) && !thetaProfile)
            {
                SetTargetHoldingsToZeroAfterEarnings(underlying);
                return;
            }
            if (
                (!thetaProfile && !IsPreparingEarningsRelease(underlying))
                || !TargetPortfolios.ContainsKey(underlying)
            )
            {
                return;
            }

            var nextReleaseDate = NextReleaseDate(underlying);
            List<TargetPortfolioPb> books = TargetPortfolios[underlying].ToList();

            // Theta profile: the surviving books are the viable near-optimal alternatives. Quote the
            // union of their books (once the fill sequence identifies one winner this is exactly
            // its map) and ACTIVELY FLATTEN: every option of this underlying we still hold that no
            // surviving book wants is targeted at 0. Building the whole map and swapping it in
            // keeps TargetHoldings a function of (books, holdings) — no caller has to hand this
            // function an empty map, and a held contract the books drop cannot fall out of the
            // order path (CaptureScope admits only contracts ContractScopedForNewPosition finds).
            if (thetaProfile)
            {
                var next = new Dictionary<Symbol, decimal>();
                foreach (TargetPortfolioPb portfolio in books.OrderByDescending(pf => pf.Objective))
                {
                    Log(
                        $"{Time} {underlying} WeightedAvgDNLV: {portfolio.ResultStressTestDs.WeightedDnlv:0.00}, Obj: {portfolio.Objective:0.00}, TargetPortfolio: {Portfolio2String(portfolio)}");
                    foreach (var holding in portfolio.Holdings.Values)
                    {
                        // Resolved WITHOUT requiring a subscription: TargetHoldings is what the
                        // subscription sync diffs against, so a first-time contract must land here
                        // before it is carried.
                        Symbol option = ResolveOptionContract(underlying, holding.Symbol);
                        if (option == null || option.SecurityType != SecurityType.Option)
                        {
                            Log($"{Time} SetTargetHoldingsFromTargetPortfolios: {underlying} cannot resolve '{holding.Symbol}' from SymbolCache or the session chain. Skipping.");
                            continue;
                        }
                        decimal quantity = (int)holding.Quantity;
                        if (next.TryGetValue(option, out decimal currentQuantity))
                        {
                            if (quantity == 0 || currentQuantity * quantity < -0.5m)
                            {
                                // Alternatives disagree on side: the best-objective book was added first.
                                Log($"{Time} SetTargetHoldingsFromTargetPortfolios: {underlying} conflicting quantities for {option} across books ({currentQuantity} vs {quantity}); keeping {currentQuantity}.");
                                continue;
                            }
                            // Same side across books: quote the SMALLEST magnitude so the union
                            // never exceeds any agreeing book's target (e.g. -1 and -2 -> -1).
                            next[option] = quantity < 0
                                ? Math.Max(currentQuantity, quantity)
                                : Math.Min(currentQuantity, quantity);
                        }
                        else
                        {
                            next[option] = quantity;
                        }
                    }
                }

                try
                {
                    foreach (Security security in Securities.Values)
                    {
                        if (security.Type != SecurityType.Option) continue;
                        Symbol symbol = security.Symbol;
                        if (symbol.IsCanonical()) continue;
                        if (security.Holdings.Quantity == 0) continue;
                        if (Underlying(symbol) != underlying) continue;
                        if (next.ContainsKey(symbol)) continue;
                        next[symbol] = 0m;
                    }
                }
                catch (Exception error)
                {
                    Error($"{Time} SetTargetHoldingsFromTargetPortfolios: held-option scan for {underlying} failed — {error.Message}");
                }

                foreach (Symbol stale in TargetHoldings.Keys.Where(k => Underlying(k) == underlying).ToList())
                {
                    TargetHoldings.TryRemove(stale, out _);
                }
                foreach (var kvp in next)
                {
                    TargetHoldings[kvp.Key] = kvp.Value;
                }
            }
            else
            {
                foreach (TargetPortfolioPb portfolio in books)
                {
                    Log(
                        $"{Time} {underlying} WeightedAvgDNLV: {portfolio.ResultStressTestDs.WeightedDnlv:0.00}, Obj: {portfolio.Objective:0.00}, TargetPortfolio: {Portfolio2String(portfolio)}");
                    foreach (var holding in portfolio.Holdings.Values)
                    {
                        // Resolved WITHOUT requiring a subscription: TargetHoldings is what the subscription
                        // sync diffs against, so a first-time contract must land here before it is carried.
                        Symbol option = ResolveOptionContract(underlying, holding.Symbol);
                        if (option == null || option.SecurityType != SecurityType.Option)
                        {
                            Log($"{Time} SetTargetHoldingsFromTargetPortfolios: {underlying} cannot resolve '{holding.Symbol}' from SymbolCache or the session chain. Skipping.");
                            continue;
                        }
                        decimal quantity = (int)holding.Quantity;

                        // Delaying adding highly liquid options to target portfolio until last trading session before release to allow room for spot moves.
                        // Liquidity is only knowable for a carried contract; one we have not subscribed yet is not delayed.
                        bool skipToday =
                                         Securities.TryGetValue(option, out Security optionSecurity) &&
                                         optionSecurity is Option security &&
                                         IsPresumablyLiquid(security) && Time.Date < nextReleaseDate && quantity < 0;
                        if (skipToday)
                            Log($"{Time} {underlying} Skipping {option} from target portfolio because liquid and today is not release day.");

                        quantity = (skipToday) ? 0 : quantity;

                        if (TargetHoldings.TryGetValue(option, out decimal currentQuantity))
                        {
                            // To be removed if reduction of abs position comes in.
                            if (currentQuantity * quantity < -0.5m)
                            {
                                Error(
                                    $"{Time} TargetPortfolio quantities have oppposite sides. {option} TargetHoldingQuantity:{currentQuantity}. PortfolioQuantity: {quantity} Fix API to not send contradicting instructions");
                                // Simulate this whole pf first, ensure it's valid.
                                break;
                            }

                            TargetHoldings[option] = quantity < 0
                                ? Math.Min(currentQuantity, quantity)
                                : Math.Max(currentQuantity, quantity);
                        }
                        else
                        {
                            TargetHoldings[option] = quantity;
                        }
                    }
                }
            }

            Log(
                $"{Time} SetTargetHoldingsFromTargetPortfolios: Underlying={underlying}, TargetHoldings={string.Join(", ", TargetHoldings.Where(kvp => Underlying(kvp.Key) == underlying).Select(kvp => $"{kvp.Key}:{kvp.Value}"))}");
        }

        /// <summary>
        /// Resolve every contract string a target-portfolio response carries into a Symbol and leave it
        /// in the cache, before any filter or state update reads one. Nothing is subscribed here:
        /// TargetHoldings (holdings ∪ target != 0) decides that, and SyncOptionSubscriptions does the
        /// AddOptionContract for the contracts we can act on.
        /// </summary>
        private void PrimeContractSymbols(IEnumerable<TargetPortfolioPb> portfolios, Symbol underlying)
        {
            int resolved = 0;
            int unresolved = 0;
            foreach (TargetPortfolioPb portfolio in portfolios)
            {
                foreach (var holding in portfolio.Holdings.Values)
                {
                    if (ResolveOptionContract(underlying, holding.Symbol) == null)
                    {
                        unresolved++;
                    }
                    else
                    {
                        resolved++;
                    }
                }
            }
            Log($"{Time} PrimeContractSymbols: {underlying} {resolved} contract symbol(s) cached from the response ({unresolved} unresolved).");
        }

        private IEnumerable<TargetPortfolioPb> TargetPortfoliosWithoutOppositeQuantities(
            IEnumerable<TargetPortfolioPb> portfolios,
            Symbol underlying
            )
        {
            List<TargetPortfolioPb> result = new();
            Dictionary<Symbol, decimal> simulatedTargetHoldings = new();
            foreach (TargetPortfolioPb portfolio in portfolios.ToList())
            {
                if (portfolio.Objective <= Cfg.MinTargetPortfolioObjective)
                {
                    continue;
                }

                bool introducesOppositeQuantities = false;
                foreach (var holding in portfolio.Holdings.Values)
                {
                    Symbol symbol = ResolveOptionContract(underlying, holding.Symbol);
                    if (symbol != null)
                    {
                        decimal quantity = (int)holding.Quantity;

                        if (simulatedTargetHoldings.TryGetValue(symbol, out decimal currentQuantity))
                        {
                            if (currentQuantity * quantity < -0.5m)
                            {
                                Error(
                                    $"{Time} TargetPortfolio quantities have oppposite sides. {symbol} TargetHoldingQuantity:{currentQuantity}. PortfolioQuantity: {quantity}. Removing Portfolio: {Portfolio2String(portfolio)}");
                                introducesOppositeQuantities = true;
                                break;
                            }

                            simulatedTargetHoldings[symbol] = quantity < 0
                                ? Math.Min(currentQuantity, quantity)
                                : Math.Max(currentQuantity, quantity);
                        }
                    }
                }

                if (!introducesOppositeQuantities)
                {
                    result.Add(portfolio);
                }
            }

            return result;
        }

        private record TradeUtility(
            Symbol Underlying,
            Symbol Symbol,
            decimal Quantity,
            double Utility,
            double IvEnter
            );

        /// <summary>
        /// SetRiskScenario as a handler for sweeping across all target holdings respective equiUtilityBoundary.
        /// </summary>
        private void SetEquiUtilitySweeperFromTargetPortfolios(List<TargetPortfolioPb> TargetPortfolios, Symbol underlying)
        {
            // For each entry, pick the <symbol, quantity> and maximum utility.
            List<TradeUtility> tradeUtilities = new();

            foreach (TargetPortfolioPb targetPortfolio in TargetPortfolios)
            {
                foreach (var kvp in targetPortfolio.Holdings)
                {
                    Symbol symbol = ResolveOptionContract(underlying, kvp.Key);
                    if (symbol == null || !Securities.ContainsKey(symbol))
                    {
                        Log($"{Time} SetEquiUtilitySweeperFromTargetPortfolios: Holding symbol '{kvp.Key}' not subscribed. Skipping.");
                        continue;
                    }
                    decimal quantity = (int)kvp.Value.Quantity;
                    double utility = targetPortfolio.MarginalUtility.Count > 0
                        ? CollectionExtensions.GetValueOrDefault(targetPortfolio.MarginalUtility, kvp.Key, 0)
                        : CollectionExtensions.GetValueOrDefault(targetPortfolio.ResultStressTestDs.MarginalUtilityByHolding, kvp.Key, 0);
                    // The IV map is keyed by the wire string, which need not match Symbol.Value spacing.
                    double entryIv = CollectionExtensions.GetValueOrDefault(targetPortfolio.Ivs, symbol.Value,
                        CollectionExtensions.GetValueOrDefault(targetPortfolio.Ivs, kvp.Key, 0));
                    tradeUtilities.Add(new TradeUtility(underlying, symbol, quantity, utility, entryIv));
                }
            }

            // Group by underlying and symbol, then select the record with the highest utility
            tradeUtilities = tradeUtilities
                .GroupBy(tu => (tu.Symbol))
                .Select(g => g.OrderByDescending(tu => tu.Utility).First())
                .ToList();

            // Create risk scenarios for each symbol
            // and set the holdings hedge to that symbol and quantity.
            List<PfRiskScenarioPb> riskScenarios = new();

            foreach (TradeUtility tradeUtility in tradeUtilities)
            {
                PfRiskScenarioPb scenario = new()
                {
                    Underlying = tradeUtility.Underlying,
                    HoldingsHedge =
                    {
                        [tradeUtility.Symbol.Value] = new HoldingPb()
                        {
                            Symbol = tradeUtility.Symbol, Quantity = (float)tradeUtility.Quantity,
                            SecurityType = SecurityTypePb.Option
                        }
                    },
                    DPL = tradeUtility.Utility,
                    Score = tradeUtility.Utility,
                    DPLEqHedged = tradeUtility.Utility,
                    IvEnter = { [tradeUtility.Symbol.Value] = tradeUtility.IvEnter },
                    HoldingsCurrent = { }
                };
                riskScenarios.Add(scenario);
            }

            RiskScenarioHandler.SetScenarios(riskScenarios.ToArray());
        }

        private void OnResponseTargetPortfolios(object sender, TargetPortfoliosEventArgs e)
        {
            if (e.ResponseTargetPortfolios == null)
            {
                Log($"{Time} OnTargetPortfolios: ResponseTargetPortfolios is null. Ignore.");
                return;
            }

            string underlyingTicker = e.ResponseTargetPortfolios.Underlying;
            if (string.IsNullOrEmpty(underlyingTicker) || !Securities.ContainsKey(underlyingTicker))
            {
                Log($"{Time} OnTargetPortfolios: Underlying '{underlyingTicker}' not subscribed. Ignore.");
                return;
            }

            if (!IsMyMarketOpen(underlyingTicker))
            {
                Log($"{Time} OnTargetPortfolios: Underlying '{underlyingTicker}'. Market closed. Ignore.");
                return; // Avoids Running Signals after warmup has finished and a test fetch is scheduled.
            }

            Symbol underlying = Securities[underlyingTicker].Symbol;

            // Anchor the UnderlyingMovedX2RequestTargetPortfolio jump on the spot this response's
            // request was made at (null until the first answer arrives).
            if (e.ResponseTargetPortfolios.IsLastTransmission)
            {
                SetTargetPortfolioSpotAnchor(underlying, e.ResponseTargetPortfolios);
            }

            // Every contract this response names goes into the Symbol cache BEFORE any filter reads it.
            // The response is strings only, and an unresolved string is what sent the lookup into
            // SymbolCache's SID-parse fallback (see ResolveOptionContract) — that path both spams an
            // ERROR per contract and, for ~4% of values, throws NullReferenceException and takes the
            // whole response down with it.
            PrimeContractSymbols(e.ResponseTargetPortfolios.TargetPortfolios, underlying);

            // Theta capture returns near-optimal ALTERNATIVES (all within the request's objective
            // floor), so they may legitimately disagree on a leg; the cross-book opposite-quantity
            // filter is for the earnings candidate stream (where every book is an adjustment of
            // the same target) and would silently drop theta alternatives.
            var receivedPfs = e.ResponseTargetPortfolios.TargetPortfolios;
            var targetPfs = (UseThetaProfile(underlying)
                ? receivedPfs.Where(pf => pf.Objective > Cfg.MinTargetPortfolioObjective).ToArray()
                : TargetPortfoliosWithoutOppositeQuantities(receivedPfs, underlying).ToArray());
            Log($"{Time} OnTargetPortfolios: {targetPfs.Length} portfolios received. IsLastTransmission: {e.ResponseTargetPortfolios.IsLastTransmission}");
            if (!targetPfs.Any())
            {
                // Mind's RebalanceMonitor trigger gate answers with an empty/no-op
                // ResponseTargetPortfoliosPb when no trigger fired. Hold the current book untouched:
                // no liquidation, no error, and no retry loop — simply close any in-flight
                // transmission so the next non-empty answer starts a fresh book.
                if (e.ResponseTargetPortfolios.IsLastTransmission)
                {
                    TargetPortfoliosInTransmission[underlying] = false;
                }
                Log($"{Time} OnTargetPortfolios: {underlying} last transmission contained zero portfolios — no-op/hold; keeping current book.");
                return;
            }

            // Resolve the set of underlyings this response covers ONCE, and start a fresh book set
            // only when no transmission is in flight for that underlying. Doing the in-flight check
            // per portfolio made a single-message response (IsLastTransmission=true) clear the list
            // on every iteration, so only the LAST portfolio survived; multi-portfolio theta
            // responses then behaved like a single-book response.
            foreach (string pfUnderlying in targetPfs.Select((p) => p.Underlying).Distinct())
            {
                if (string.IsNullOrEmpty(pfUnderlying) || !Securities.ContainsKey(pfUnderlying))
                {
                    Log($"{Time} OnTargetPortfolios: Underlying '{pfUnderlying}' not subscribed. Skipping.");
                    continue;
                }
                Symbol pfUnderlyingSymbol = Securities[pfUnderlying].Symbol;
                if (!TargetPortfoliosInTransmission.TryGetValue(pfUnderlyingSymbol, out bool inFlight) || !inFlight)
                {
                    TargetPortfolios[pfUnderlyingSymbol] = new List<TargetPortfolioPb>();
                    TargetPortfoliosInTransmission[pfUnderlyingSymbol] = true;
                }
            }

            var utilityRecorded = new HashSet<Symbol>();
            foreach (TargetPortfolioPb pf in targetPfs.OrderBy(pf => pf.Objective).Reverse())
            {
                Symbol pfSymbol = string.IsNullOrEmpty(pf.Underlying) || !Securities.ContainsKey(pf.Underlying)
                    ? underlying
                    : Securities[pf.Underlying].Symbol;

                if (string.IsNullOrEmpty(pf.Underlying) || !Securities.ContainsKey(pf.Underlying))
                {
                    Log($"{Time} OnTargetPortfolios: Underlying '{pf.Underlying}' not subscribed. Skipping portfolio: {Portfolio2String(pf)}");
                    continue;
                }
                underlying = pfSymbol;
                // Utility decomposition of the best-objective book (the loop is objective-descending):
                // the observation writer reports it on every observation of this underlying.
                if (utilityRecorded.Add(underlying))
                {
                    PortfolioTotalUtility[underlying] = pf.TotalUtility;
                    var terms = new ConcurrentDictionary<string, double>();
                    foreach (var kvp in pf.PortfolioUtilities) terms[kvp.Key] = kvp.Value;
                    PortfolioUtilityTerms[underlying] = terms;
                }
                if (TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> list))
                {
                    list.Add(pf);
                }
                else
                {
                    TargetPortfolios[underlying] = new List<TargetPortfolioPb> { pf };
                }

                Log($"{Time} TargetPortfolio {pf.Underlying}: objective={pf.Objective:0.00} " +
                    $"totalUtility={pf.TotalUtility:0.00} equity={pf.Equity:0} " +
                    $"marginalUtilities={pf.MarginalUtility.Count} utilities={pf.PortfolioUtilities.Count}");
                // Per-order utility the response returned (Mind's marginal_utility, fallback to the
                // nested stress map): this is what evaluates/ranks the order, so a bad/missing value
                // is why an order would not be placed.
                var orderUtilitySource = pf.MarginalUtility.Count > 0
                    ? pf.MarginalUtility
                    : pf.ResultStressTestDs?.MarginalUtilityByHolding;
                foreach (var holding in pf.Holdings.Values)
                {
                    double marginalUtility = 0;
                    orderUtilitySource?.TryGetValue(holding.Symbol, out marginalUtility);
                    Log($"{Time} TargetPortfolio {pf.Underlying} orderUtility {holding.Symbol} " +
                        $"qty={holding.Quantity:0} marginalUtility={marginalUtility:0.0000}");
                }
                if (pf.PortfolioUtilities.Count > 0)
                {
                    string utilities = string.Join(", ", pf.PortfolioUtilities
                        .OrderBy(kvp => kvp.Key)
                        .Select(kvp => $"{kvp.Key}={kvp.Value:0.0000}"));
                    Log($"{Time} TargetPortfolio {pf.Underlying} portfolioUtilities [{utilities}]");
                }
            }

            // Final part of this response's transmission: the next response starts a fresh book set
            // for every underlying that participated here.
            if (e.ResponseTargetPortfolios.IsLastTransmission)
            {
                foreach (TargetPortfolioPb pf in targetPfs)
                {
                    if (!string.IsNullOrEmpty(pf.Underlying) && Securities.ContainsKey(pf.Underlying))
                    {
                        TargetPortfoliosInTransmission[Securities[pf.Underlying].Symbol] = false;
                    }
                }
            }

            // Best objective first, cap at MaxTargetPortfolios; theta alternatives are then
            // whittled by the holdings they already agree with (matched holdings). Derived state
            // (marginal utility, sweeper, target map, presumed fill IVs) is rebuilt once from the
            // surviving books so no stale or disagreeing path keeps a dropped portfolio alive.
            foreach (var kvp in TargetPortfolios)
            {
                var books = kvp.Value
                    .OrderByDescending(pf => pf.Objective)
                    .Take(Math.Max(1, Cfg.MaxTargetPortfolios))
                    .ToList();
                if (UseThetaProfile(kvp.Key))
                {
                    books = WhittleTargetPortfoliosByHoldings(kvp.Key, books);
                }
                TargetPortfolios[kvp.Key] = books;
                Log($"{Time} OnTargetPortfolios: {kvp.Key} viable={books.Count}" +
                    (books.Count > 0 ? $" maxObjective={books.Max(pf => pf.Objective):0.00}" : ""));
            }

            SetTargetHoldingsFromTargetPortfolios();

            // Subscriptions follow the decision state, so this runs AFTER TargetHoldings was rebuilt:
            // holdings ∪ {target != 0}, diffed against what is already subscribed.
            foreach (var kvp in TargetPortfolios)
            {
                SyncOptionSubscriptions(kvp.Key, "target portfolios");
                ApplyPresumedFillIVsFromTargetPortfolios(kvp.Key);
                RebuildMarginalUtilityFromTargetPortfolios(kvp.Key, kvp.Value);
                SetEquiUtilitySweeperFromTargetPortfolios(kvp.Value, kvp.Key);
            }

            Log($"{Time} OnResponseTargetPortfolios(): Schedule RunSignals {underlying}");
            Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + TimeSpan.FromSeconds(1)),
                () => RunSignals(underlying));
        }

        public void OnResultStressTestDs(object sender, ResultStressTestDsEventArgs e)
        {
            if (e.ResultStressTestDs == null)
            {
                Log($"{Time} OnResultStressTestDs: resultStressTestDs is null. Ignoring.");
                return;
            }

            if (!Securities.ContainsKey(e.ResultStressTestDs.Underlying))
            {
                Log($"{Time} OnResultStressTestDs: {e.ResultStressTestDs.Underlying} not subscribed. Ignoring.");
                return;
            }

            Symbol underlying = Securities[e.ResultStressTestDs.Underlying].Symbol;
            string dsString = string.Join("\n",
                e.ResultStressTestDs.DsDnlv.OrderBy(kvp => kvp.Key).Select(kvp =>
                    $"{double.Parse(kvp.Key, CultureInfo.InvariantCulture):+0.00;-0.00}:{kvp.Value:0.0}USD"));

            float holdingUnderlyingQuantity =
                e.ResultStressTestDs.Holdings.TryGetValue(e.ResultStressTestDs.Underlying, out HoldingPb holdingUnderlying) ? holdingUnderlying.Quantity : 0;

            double deltaAcrossDs = e.ResultStressTestDs.DeltaTotalAcrossDs;   // weighted across the dS curve
            double deltaSpot = e.ResultStressTestDs.DeltaTotal;               // tangent to the current spot

            LastDeltaAcrossDsOptionsOnly[underlying] = e.ResultStressTestDs.DeltaTotalAcrossDs - holdingUnderlyingQuantity;
            decimal deltaTotalOptions = PfRisk.RiskByUnderlying(underlying, Metric.DeltaTotal) - Portfolio[underlying].Quantity;

            // Hedge that would flatten the across-Ds measure (linear in delta: one share moves it by 1).
            int hedgeQuantity = (int)Math.Round(-deltaAcrossDs, MidpointRounding.AwayFromZero);
            double residualAcrossDs = deltaAcrossDs + hedgeQuantity;
            double deltaSpotAfter = deltaSpot + hedgeQuantity;
            string action = hedgeQuantity == 0
                ? "HOLD"
                : $"{(hedgeQuantity > 0 ? "BUY" : "SELL")} {Math.Abs(hedgeQuantity)} {underlying.Value}";
            decimal spot = MidPrice(Securities[underlying].Symbol);

            Log(
                $"{Time} STRESS {e.ResultStressTestDs.Underlying} @ {e.ResultStressTestDs.Ts}  S={spot:0.00}  " +
                $"underlyingPos={holdingUnderlyingQuantity:0}\n" +
                $"  RISK NOW     delta_spot={deltaSpot:0.0} (tangent to S)   " +
                $"delta_across_ds={deltaAcrossDs:0.0} (weighted across dS)   " +
                $"delta_options_only_algo={deltaTotalOptions:0.0}\n" +
                $"  AFTER HEDGE  {action} {Math.Abs(hedgeQuantity)} {underlying.Value} at market → " +
                $"delta_across_ds={residualAcrossDs:0.0}   delta_spot={deltaSpotAfter:0.0}\n" +
                $"  ACTION       {(hedgeQuantity == 0 ? "nothing to do — across-Ds delta is already ~0" : $"{action} to bring the across-Ds stress test to ~0 (residual {residualAcrossDs:0.0})")}\n" +
                $"  DS CURVE     \n{dsString}");
        }

        public void OnCmdCancelOID(object sender, CmdCancelOID cmdCancelOID)
        {
            if (cmdCancelOID == null)
            {
                Log($"{Time} OnCmdCancelOID: cmdCancelOID is null. Ignoring.");
                return;
            }

            OrderTicket ticket = orderTickets.Values.SelectMany(tickets => tickets)
                .FirstOrDefault(t => t.OrderId == cmdCancelOID.Oid);
            Cancel(ticket, $"CmdCancelOID: {cmdCancelOID}");
        }

        /// <summary>
        /// Builds the state-vector -> params mapping for a GIVEN tenor list.
        /// </summary>
        internal static Func<IReadOnlyList<DateTime>, Func<Vector<double>, SSVIParamsDictionary>> VecToSsviParamsDictionary()
        {
            return (IReadOnlyList<DateTime> tenors) =>
            {
                return (Vector<double> vec) =>
                {
                    SSVIParamsDictionary result = new();
                    for (int i = 0; i < tenors.Count; i++)
                    {
                        result[tenors[i]] = new SSVIParamsRecord(vec[i * 3 + 0], vec[i * 3 + 1], vec[i * 3 + 2]);
                    }

                    return result;
                };
            };
        }

        internal void OnCmdCfgOverride(object sender, CmdCfgOverrideEventArgs e)
        {
            try
            {
                string cfgName = e.CmdCfgOverride.CfgName;
                //object cfg = type.GetMember(cfgName, BindingFlags.NonPublic | BindingFlags.Instance)[0];
                //this.GetPropertyValue("CfgAlgo", BindingFlags.NonPublic)
                object cfg = cfgName == "CfgAlgo" ? CfgAlgo : Cfg;

                string cfgKey = e.CmdCfgOverride.Key;
                string cfgValue = e.CmdCfgOverride.Value;

                PropertyInfo attr = cfg.GetType().GetProperty(cfgKey);

                if (attr != null)
                {
                    if (attr.PropertyType == typeof(List<string>))
                    {
                        List<string> convertedValue = cfgValue.Split(",").ToList();
                        attr.SetValue(cfg, convertedValue);
                    }
                    else if (attr.PropertyType == typeof(HashSet<string>))
                    {
                        HashSet<string> convertedValue = cfgValue.Split(",").ToHashSet();
                        attr.SetValue(cfg, convertedValue);
                    }
                    else if (attr.PropertyType.GenericTypeArguments.Length > 0 &&
                             attr.PropertyType?.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                    {
                        object convertedValue = JsonConvert.DeserializeObject(cfgValue, attr.PropertyType);
                        //convertedValue = Convert.ChangeType(convertedValue, attr.PropertyType);
                        attr.SetValue(cfg, convertedValue);
                    }
                    else
                    {
                        object convertedValue = Convert.ChangeType(cfgValue, attr.PropertyType);
                        attr.SetValue(cfg, convertedValue);
                    }

                    Log($"{Time} OnCmdCfgOverride: {cfgName}.{cfgKey} set to {cfgValue}");
                }
                else
                {
                    Error($"{Time} OnCmdCfgOverride: {cfgName}.{cfgKey} not found. Ignoring.");
                }
            }
            catch (Exception ex)
            {
                Error($"{Time} OnCmdCfgOverride: {ex.Message}");
            }
        }

        private void OnWSConnected(object sender, object obj)
        {
            if (!IsWarmingUp && !IsMyMarketOpen(symbolSubscribed))
            {
                Log($"{Time} OnWSConnected: Fetching target portfolios.");
                FetchTargetPortfolios();
            }
        }

        public void OnCmdFetchTargetPortfolio(object sender, CmdFetchTargetPortfolio cmdFetchTargetPortfolio)
        {
            if (cmdFetchTargetPortfolio == null)
            {
                Log($"{Time} OnCmdFetchTargetPortfolio: cmdFetchTargetPortfolio is null. Ignoring.");
                return;
            }

            if (Securities.TryGetValue(cmdFetchTargetPortfolio.Symbol, out Security security))
            {
                RequestTargetPortfolios(Underlying(security.Symbol), force:true);
            }
        }

        internal bool IsPresumablyLiquid(Option option)
        {
            OptionContractWrap ocw = OptionContractWrap.E(this, option, Time.Date);
            double absDelta = Math.Abs(ocw.Delta(MidIVSsviRisk(option.Symbol)));
            return ocw.DaysToExpiration() / 365 < 0.1 && absDelta < 0.8 && absDelta > 0.2;
        }

        /// <summary>
        /// Portfolio holdings resolved to Symbols and signed integer quantities. The wire keys are
        /// contract strings; resolve through the session chain once per portfolio.
        /// </summary>
        private Dictionary<Symbol, decimal> PortfolioHoldingsBySymbol(TargetPortfolioPb portfolio, Symbol underlying)
        {
            var bySymbol = new Dictionary<Symbol, decimal>();
            foreach (var kvp in portfolio.Holdings)
            {
                Symbol symbol = ResolveOptionContract(underlying, kvp.Key);
                if (symbol != null)
                {
                    bySymbol[symbol] = (int)kvp.Value.Quantity;
                }
            }
            return bySymbol;
        }

        /// <summary>
        /// A held option AGREES with a target portfolio when the portfolio names that contract on
        /// the same side with at least the held size (the remainder is the order the book still
        /// wants). Missing, zero, opposite side or smaller size contradicts the holding.
        /// </summary>
        private static bool PortfolioAgreesWithHolding(Dictionary<Symbol, decimal> target, decimal algoQuantity, Symbol symbol)
        {
            if (!target.TryGetValue(symbol, out decimal targetQuantity) || targetQuantity == 0m)
            {
                return false;
            }
            if (Math.Sign(targetQuantity) != Math.Sign(algoQuantity))
            {
                return false;
            }
            return Math.Abs(targetQuantity) >= Math.Abs(algoQuantity);
        }

        /// <summary>
        /// Theta profile: whittle the candidate target portfolios by the holdings they already
        /// agree with ("matched holdings"). For every option the account holds that appears in at
        /// least one candidate, keep only the candidates that still agree with it. A fill therefore
        /// removes the alternatives that contradict the book the account is actually building.
        /// </summary>
        private List<TargetPortfolioPb> WhittleTargetPortfoliosByHoldings(Symbol underlying, List<TargetPortfolioPb> books)
        {
            if (books.Count <= 1)
            {
                return books;
            }

            var held = Portfolio
                .Where(kvp => kvp.Key.SecurityType == SecurityType.Option
                              && Underlying(kvp.Key) == underlying
                              && kvp.Value.Quantity != 0)
                .Select(kvp => (Symbol: kvp.Key, Quantity: kvp.Value.Quantity))
                .ToList();
            if (held.Count == 0)
            {
                return books;
            }

            var maps = books.ToDictionary(pf => pf, pf => PortfolioHoldingsBySymbol(pf, underlying));
            bool Agrees(TargetPortfolioPb pf, (Symbol Symbol, decimal Quantity) h) =>
                PortfolioAgreesWithHolding(maps[pf], h.Quantity, h.Symbol);

            var matched = held.Where(h => books.Any(pf => Agrees(pf, h))).ToList();
            if (matched.Count == 0)
            {
                return books;
            }

            var kept = books.Where(pf => matched.All(m => Agrees(pf, m))).ToList();
            if (kept.Count == 0)
            {
                // Matched legs came from different alternatives (no single book contains them all):
                // keep the alternatives agreeing with the most matched holdings instead of dropping
                // every candidate.
                var scored = books.Select(pf => (Portfolio: pf, Score: matched.Count(m => Agrees(pf, m)))).ToList();
                int bestScore = scored.Max(x => x.Score);
                kept = scored.Where(x => x.Score == bestScore).Select(x => x.Portfolio).ToList();
                Log($"{Time} WhittleTargetPortfolios({underlying}): no candidate agrees with all " +
                    $"{matched.Count} matched holding(s); keeping {kept.Count} with best agreement ({bestScore}).");
            }

            if (kept.Count != books.Count)
            {
                string matchedText = string.Join(", ", matched.Select(m => $"{m.Symbol.Value}:{m.Quantity:0}"));
                Log($"{Time} WhittleTargetPortfolios({underlying}): {books.Count} -> {kept.Count} viable " +
                    $"targets; matched=[{matchedText}]");
            }
            return kept;
        }

        /// <summary>
        /// Rebuild Lean's per-contract marginal utility dictionary for one underlying from the
        /// surviving target portfolios. The values are Mind's solver marginal utilities
        /// (<c>TargetPortfolioPb.marginal_utility</c>), never recomputed here; when alternatives
        /// disagree on a contract the highest marginal wins, matching the sweeper's ranking.
        /// </summary>
        private void RebuildMarginalUtilityFromTargetPortfolios(Symbol underlying, List<TargetPortfolioPb> books)
        {
            foreach (var key in MarginalUtility.Keys.Where(h => Underlying(h.Symbol) == underlying).ToList())
            {
                MarginalUtility.TryRemove(key, out _);
            }

            int count = 0;
            foreach (TargetPortfolioPb pf in books.OrderByDescending(p => p.Objective))
            {
                var source = pf.MarginalUtility.Count > 0
                    ? pf.MarginalUtility
                    : pf.ResultStressTestDs?.MarginalUtilityByHolding;
                if (source == null || source.Count == 0)
                {
                    continue;
                }

                foreach (var kvp in source)
                {
                    Symbol symbol = ResolveOptionContract(underlying, kvp.Key);
                    if (symbol == null || symbol.SecurityType != SecurityType.Option)
                    {
                        continue;
                    }

                    decimal quantity;
                    bool haveQuantity = false;
                    if (pf.Holdings.TryGetValue(kvp.Key, out HoldingPb portfolioHolding))
                    {
                        quantity = (decimal)portfolioHolding.Quantity;
                        haveQuantity = true;
                    }
                    else if (pf.ResultStressTestDs != null &&
                             pf.ResultStressTestDs.Holdings.TryGetValue(kvp.Key, out HoldingPb stressHolding))
                    {
                        quantity = (decimal)stressHolding.Quantity;
                        haveQuantity = true;
                    }
                    else
                    {
                        quantity = 0m;
                        foreach (var candidate in pf.Holdings)
                        {
                            if (ResolveOptionContract(underlying, candidate.Key) == symbol)
                            {
                                quantity = (decimal)candidate.Value.Quantity;
                                haveQuantity = true;
                                break;
                            }
                        }
                    }
                    if (!haveQuantity || quantity == 0m)
                    {
                        continue;
                    }

                    Core.Holding holding = new(symbol, Math.Sign(quantity));
                    if (!MarginalUtility.TryGetValue(holding, out double existing) || kvp.Value > existing)
                    {
                        MarginalUtility[holding] = kvp.Value;
                        count++;
                    }
                }
            }
        }

        /// <summary>
        /// Immediately after a response, copy the presumed-fill IVs of every surviving portfolio
        /// into <c>PresumedFillIV</c>, best objective first (first writer wins). All contracts a
        /// surviving portfolio names must be capped by their own solver fill IV, not just the best
        /// book's legs.
        /// </summary>
        private void ApplyPresumedFillIVsFromTargetPortfolios(Symbol underlying)
        {
            if (!TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> books) || books.Count == 0)
            {
                return;
            }

            foreach (Option stale in PresumedFillIV.Keys.Where(o => Underlying(o.Symbol) == underlying).ToList())
            {
                PresumedFillIV.TryRemove(stale, out _);
            }

            var applied = new HashSet<Option>();
            foreach (TargetPortfolioPb pf in books.OrderByDescending(p => p.Objective))
            {
                foreach (var kvp in pf.Ivs)
                {
                    Symbol symbol = ResolveOptionContract(underlying, kvp.Key);
                    if (symbol == null || !Securities.TryGetValue(symbol, out Security security) || security is not Option option)
                    {
                        continue;
                    }
                    if (applied.Add(option))
                    {
                        PresumedFillIV[option] = kvp.Value;
                    }
                }
            }
        }

        /// <summary>
        /// Keeps only the cached target portfolios still reachable from the current holdings, then
        /// re-derives everything that depends on the set (marginal utility, utility sweeper, target
        /// holdings). Used after a fill or a cancellation, where the previous code cleared the whole
        /// cache and left the algorithm unquoted until a fresh solve arrived.
        /// </summary>
        public void ReduceTargetPortfolios(Symbol underlying, Symbol fillSymbol = null, decimal fillQuantity = 0)
        {
            if (!TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> cached) || cached.Count == 0)
            {
                return;
            }

            // Theta alternatives are whittled to the books that still agree with the actual
            // holdings ("matched holdings"); the earnings/vega candidate set keeps its old
            // reduce-not-clear behaviour.
            var kept = UseThetaProfile(underlying)
                ? WhittleTargetPortfoliosByHoldings(underlying, cached)
                : cached;
            TargetPortfolios[underlying] = kept;

            RebuildMarginalUtilityFromTargetPortfolios(underlying, kept);
            ApplyPresumedFillIVsFromTargetPortfolios(underlying);
            if (UseThetaProfile(underlying))
            {
                SetEquiUtilitySweeperFromTargetPortfolios(kept, underlying);
            }

            // Anything a live ticket is resting on that no surviving portfolio wants has to go:
            // a fill narrows the target set, and an order for a dropped contract would otherwise sit
            // there forever (CancelOrdersNotAlignedWithTargetPortfolio only looks at TargetHoldings,
            // which no longer contains it).
            var heldBySurvivors = new HashSet<Symbol>();
            foreach (var portfolio in kept)
            {
                foreach (var holding in portfolio.Holdings.Values)
                {
                    Symbol held = ResolveOptionContract(underlying, holding.Symbol);
                    if (held != null)
                    {
                        heldBySurvivors.Add(held);
                    }
                }
            }

            var orphans = new List<(Symbol Symbol, OrderTicket Ticket)>();
            foreach (var kvp in orderTickets)
            {
                if (kvp.Key.SecurityType != SecurityType.Option || kvp.Key.Underlying != underlying)
                {
                    continue;
                }
                foreach (var ticket in kvp.Value)
                {
                    if (IsLiveTicket(ticket) && !heldBySurvivors.Contains(kvp.Key))
                    {
                        orphans.Add((kvp.Key, ticket));
                    }
                }
            }

            foreach (var (orphanSymbol, ticket) in orphans)
            {
                Cancel(ticket, $"ReduceTargetPortfolios: {orphanSymbol} not in any surviving target portfolio");
            }

            var fillText = fillSymbol == null ? string.Empty : $" after fill {fillSymbol} qty={fillQuantity}";
            Log($"{Time} ReduceTargetPortfolios({underlying}){fillText}: {cached.Count} -> {kept.Count} targets viable, " +
                $"{orphans.Count} orphan ticket(s) cancelled.");
        }

        private DateTime SubtractBusinessDays(DateTime dt, int days)
        {
            DateTime startIteratingFrom = dt.AddDays(-(days + 7));
            SecurityExchangeHours = MarketHoursDatabase.FromDataFolder()
                .GetExchangeHours(Market.USA, symbolSubscribed, SecurityType.Equity);
            // first digit ensure looking beyond past holidays. Second digit is days of trading days to warm up.
            int i = 0;
            foreach (DateTime day in QuantConnect.Time.EachTradeableDay(SecurityExchangeHours, startIteratingFrom, dt)
                         .Reverse())
            {
                if (i == days)
                {
                    return day;
                }

                i++;
            }

            Error($"SubtractBusinessDays: Could not find {days} trading days before {dt}");
            return (dt - TimeSpan.FromDays(days)) + dt.TimeOfDay;
        }

        private Dictionary<string, HoldingPb> PortfolioOptionHoldings(Symbol underlying)
        {
            var holdings = Portfolio
                .Where(kvp =>
                    kvp.Value.Quantity != 0 && kvp.Key.SecurityType == SecurityType.Option &&
                    ((Option)Securities[kvp.Key]).Expiry >= Time.Date &&
                    kvp.Key.Underlying == underlying).ToDictionary(kvp => kvp.Key.Value, kvp => new HoldingPb()
                {
                    Symbol = kvp.Key.Value,
                    Quantity = (float)kvp.Value.Quantity,
                    SecurityType = SecurityType2SecurityTypePb(kvp.Value.Type)
                });
            return holdings;
        }

        public Dictionary<string, HoldingPb> PortfolioUnderlyingHoldings(Symbol underlying)
        {
            //var holdings = Portfolio.Where(kvp => kvp.Value.Quantity != 0 && kvp.Key.SecurityType == SecurityType.Option && kvp.Key.Underlying == underlying).ToDictionary(kvp => kvp.Key.Value, kvp => new Core.IO.Holding()
            var holdings = Portfolio.Where(kvp => kvp.Value.Quantity != 0 && Underlying(kvp.Key) == underlying)
                .ToDictionary(kvp => kvp.Key.Value, kvp => new HoldingPb()
                {
                    Symbol = kvp.Key.Value,
                    Quantity = (float)kvp.Value.Quantity,
                    SecurityType = SecurityType2SecurityTypePb(kvp.Value.Type)
                });
            return holdings;
        }

        /// <summary>
        /// Option contracts held for this underlying, as an absolute contract count — the same unit
        /// RequestContractsHandler reports for the target portfolio.
        /// </summary>
        private int HeldOptionContracts(Symbol underlying) =>
            Portfolio
                .Where(kvp => kvp.Key.SecurityType == SecurityType.Option && Underlying(kvp.Key) == underlying)
                .Sum(kvp => (int)Math.Abs(kvp.Value.Quantity));

        /// <summary>Underlyings whose suppression has been logged once (see the backtest request rule).</summary>
        private readonly HashSet<Symbol> TargetPortfolioSkipLogged = new();

        /// <summary>
        /// The stress methodology that matches the book being requested. Theta capture owns its
        /// corner widths, so its stress delta is measured at those nodes; the earnings path keeps
        /// the dense gap-weighted methodology.
        /// </summary>
        private StressTestMethodPb StressTestMethodFor(Symbol underlying) =>
            UseThetaProfile(underlying) ? StressTestMethodPb.ThetaTarget : StressTestMethodPb.Earnings;

        private void RequestTargetPortfolios(Symbol underlying, bool force = false, bool scheduled = false)
        {
            try
            {
                if (IsInNoThetaQuotingPeriod(underlying))
                {
                    LogOncePerDay($"NoThetaQuoting:RequestTargetPortfolios:{underlying.Value}",
                        $"{Time} RequestTargetPortfolios: {underlying} blocked — NoThetaQuotingPeriods blackout " +
                        "(theta option quoting offline).");
                    return;
                }

                // Backtest request rule: ask Mind at most until a book exists, and only from the
                // schedule. The fill path used to request one portfolio per option fill (OnOptionFill),
                // and the 0.5%-move path per move; in a backtest the solver has nothing new to say
                // after the first answer, so those rows were pure round-trip and pacing time.
                // Force calls (algorithm start, external command) still go through: they are explicit.
                if (!LiveMode && !force &&
                    (Cfg.BacktestRequestPortfolioOnScheduleOnly ||
                     Cfg.BacktestRequestPortfolioOnEmptyTargetPortfolioAndScheduleOnly))
                {
                    bool havePortfolios = TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> existingBook)
                                          && existingBook.Count > 0;
                    // Schedule-only: every scheduled fetch gets through (SOD and pre-close) even when
                    // a book exists — that IS the recalibration. The older empty-book rule additionally
                    // stops once a book is present, which left the whole run with a single solve.
                    bool blocked = !scheduled ||
                                   (!Cfg.BacktestRequestPortfolioOnScheduleOnly && havePortfolios);
                    if (blocked)
                    {
                        if (TargetPortfolioSkipLogged.Add(underlying))
                        {
                            Log($"{Time} RequestTargetPortfolios(): backtest rule — {(scheduled ? "target book already present (empty-book mode)" : "not a scheduled request")} " +
                                $"for {underlying}; scheduled re-solves are {(Cfg.BacktestRequestPortfolioOnScheduleOnly ? "enabled" : "disabled")}. " +
                                $"Suppressing this request (logged once per underlying).");
                        }
                        return;
                    }
                }

                HashSet<MarketRegime> regimes = ActiveRegimes.TryGetValue(ToEquity(underlying), out regimes)
                    ? regimes
                    : new HashSet<MarketRegime>();

                // Contracts the solver would be asked for, needed by the gate below. Theta capture
                // is a post-earnings book with its own size; it must not inherit the earnings
                // schedule, whose windows are anchored to the NEXT release and are empty here.
                bool thetaProfile = UseThetaProfile(underlying);

                int requestNContracts = thetaProfile
                    ? Math.Max(1, Cfg.ThetaTargetContracts)
                    : RequestContractsHandlers.TryGetValue(underlying, out RequestContractsHandler contractsHandler)
                        ? contractsHandler.GetContractsRequested()
                        : 0;
                int heldContracts = HeldOptionContracts(underlying);

                if (!LiveMode && !thetaProfile && requestNContracts <= heldContracts)  // refactor contractsLimit to UsedMarginLimit
                {
                    Log($"{Time} RequestTargetPortfolios(): Backtest mode. Already reached backtest limit of {Cfg.RequestContractsSchedulesBacktestNMaximum} for contracts. heldContracts={heldContracts}");
                    // The key only exists once a portfolio has been received. Indexing it threw
                    // KeyNotFoundException('AMAT') straight into the catch below, so the request was
                    // never sent and the sync on the next line never ran - the algo then kept trading
                    // against whatever target map it already had.
                    if (TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> cachedPortfolios))
                    {
                        cachedPortfolios.Clear();
                    }
                    SetTargetHoldingsFromTargetPortfolios();
                    return;
                }

                if (!force)
                {
                    // Each of these terms used to return silently. With 50 UnderlyingMovedX triggers
                    // and not a single request in the log there was no way to tell which one blocked,
                    // so name the reason on the way out.
                    string skip = null;
                    if (IsWarmingUp) skip = "warming up";
                    else if (!thetaProfile && !regimes.Contains(MarketRegime.PreEarningsRelease))
                        skip = $"regime=[{string.Join(",", regimes)}] has no PreEarningsRelease";
                    else if (!IsMyMarketOpen(symbolSubscribed)) skip = "market closed";
                    else if (!thetaProfile && !IsPreparingEarningsRelease(underlying))
                        skip = $"release={NextReleaseDate(underlying):yyyy-MM-dd} is outside the preparation window";
                    else if (!thetaProfile && !IsPastEarningsEntryStartTime(underlying))
                        skip = "before the earnings entry start time";
                    else if (!thetaProfile && requestNContracts == heldContracts)
                        skip = $"nothing to solve — the request would ask for {requestNContracts} contracts and the book already holds " +
                               $"{heldContracts}; the solver cannot produce a different portfolio from the same size";
                    if (skip != null)
                    {
                        Log($"{Time} RequestTargetPortfolios: {underlying} skipped — {skip}. force=False");
                        return;
                    }
                }

                Equity equity = ToEquity(underlying);

                if (!IvSurfaceSsviExecution.ContainsKey(equity) && !force)
                {
                    Log($"{Time} RequestTargetPortfolios: {underlying} skipped — SSVI not initialized yet. force=False");
                    return;
                }

                // Build request (requestNContracts was resolved above, before the gate).

                RequestTargetPortfoliosPb requestTargetPortfolios = new()
                {
                    Ts = Time.ToString(DatetTmeFmtProto, CultureInfo.InvariantCulture),
                    Underlying = underlying,
                    NContracts = requestNContracts,
                    // Mind returns at most this many portfolios; the proto field is the single
                    // source of truth (0 would fall back to the server env cap).
                    NPortfolios = Math.Max(1, Cfg.MaxTargetPortfolios),
                    AlgoMode = LiveMode ? AlgoModePb.Live : AlgoModePb.Backtest,
                    // Post-earnings carry book vs pre-earnings event book. Old servers ignore the
                    // field (proto3 default 0), so this is wire-compatible in both directions.
                    Profile = UseThetaProfile(underlying) ? ProfilePb.ThetaCapture : ProfilePb.VegaCapture,
                    // Theta capture measures its stress delta at the solver's own corner nodes;
                    // the pre-earnings book keeps the dense earnings methodology.
                    StressTestMethod = StressTestMethodFor(underlying),
                    ThetaMarginBudget = Cfg.ThetaMarginBudget.TryGetValue(underlying.Value, out double marginBudget) ? marginBudget : Cfg.ThetaMarginBudget[CfgDefault],
                    // ThetaMarginScan (proto field 11) is RETIRED. The server ignores it; margin is
                    // the IBKR/OCC TIMS scan only: each underlying at the worst of ten spot points
                    // (±15 % in 3 % steps, sticky strike), class requirements summed, initial =
                    // 110 % of maintenance. The scan kind is a server setting
                    // (THETA_MARGIN_SCAN_KIND), never a request input. Do not send the BUDGET in
                    // this slot again — that is what the old fallback did.
                    // Corner/wing as quantiles of the gap distribution — the same three numbers the
                    // stress-test request carries, so both planes describe the same shock width.
                    CornerSigma = Cfg.ThetaCornerSigma,
                    WingSigma = Cfg.ThetaWingSigma,
                    GapWindowDays = Cfg.ThetaGapWindowDays,
                    // Theta profile: Mind returns every near-optimal portfolio whose objective is
                    // at least this fraction of the best book. 0 keeps the old single-book reply.
                    PortfolioObjectiveFrac = UseThetaProfile(underlying) ? Cfg.ThetaPortfolioObjectiveFrac : 0.0,
                };
                // Theta profile: the day's rebalance schedule (HH:MM ET list). Empty = server
                // default (THETA_SCHEDULED_REBALANCES or ThetaConfig.scheduled_rebalances).
                if (UseThetaProfile(underlying) && Cfg.ScheduledRebalances != null)
                {
                    requestTargetPortfolios.ScheduledRebalances.AddRange(Cfg.ScheduledRebalances);
                }
                requestTargetPortfolios.ForceBootstrap = force;
                requestTargetPortfolios.Holdings.Add(PortfolioOptionHoldings(underlying));
                
                SSVIParamsDictionary surfaceParams = CurrentSurfaceParams(equity);
                if (surfaceParams != null && surfaceParams.Count > 0)
                {
                    requestTargetPortfolios.Params.AddRange(IVSSSVIParamsToPb(underlying, surfaceParams.ToDictionary()));
                }
                else
                {
                    Log($"{Time} FetchTargetPortfolios: {underlying}, force={force}. No valid SSVI parameters found. Not fetching target portfolios. Scheduling next try in 1min");
                    Schedule.On(DateRules.Today, TimeRules.At(Time.TimeOfDay + TimeSpan.FromMinutes(1)), () => RequestTargetPortfolios(underlying, scheduled: true));
                    return;
                }

                // The spot this request is made at rides the request snapshot and is remembered
                // against the request timestamp: the response echoes ts and (newer mind builds)
                // also spot, and OnResponseTargetPortfolios sets the jump anchor from it.
                MarketDataSnapByUnderlyingPb requestSnap = GetMarketDataSnapUnderlyingOnly(underlying);
                requestTargetPortfolios.MarketDataSnaps.Add(requestSnap);
                if (float.IsFinite(requestSnap.UnderlyingPrice) && requestSnap.UnderlyingPrice > 0)
                {
                    _targetPortfolioRequestSpot[(underlying.Value, requestTargetPortfolios.Ts)] = (decimal)requestSnap.UnderlyingPrice;
                }

                Log($"{Time} RequestTargetPortfolios: {underlying} sending {requestTargetPortfolios.Params.Count} surface " +
                    $"params, force={force}.");
                _ = rMQClient.SendMessageAsync(requestTargetPortfolios);
            }
            catch (Exception e)
            {
                Error($"{Time} RequestTargetPortfolios: {underlying}. {e.Message}.");
            }
        }

        /// <summary>
        /// The SSVI state consumers are using right now
        /// </summary>
        private SSVIParamsDictionary CurrentSurfaceParams(Equity equity)
        {
            // The EXECUTION surface: this is the surface0 Mind prices the book off. The risk surface exists
            // to damp Lean-side greeks; it is not the optimisation input.
            if (IvSurfaceSsviExecution.TryGetValue(equity, out IIVSurface surface) && surface is IVSurfaceSSVI ssvi)
            {
                return ssvi.ModelParams;
            }
            return null;
        }

        private void RequestPfRiskScenarios(Symbol underlying)
        {
            HashSet<MarketRegime> regimes = ActiveRegimes.TryGetValue(ToEquity(underlying), out regimes)
                ? regimes
                : new HashSet<MarketRegime>();
            if (IsWarmingUp || !regimes.Contains(MarketRegime.PreEarningsReleaseBeforeMarketClose) ||
                !IsMyMarketOpen(symbolSubscribed) || !IsPreparingEarningsRelease(underlying)) return;

            Equity equity = ToEquity(underlying);

            // if LastDeltaAcrossDsOptionsOnly from riskService and locally calculatedd delta total is lower than 5, skip requesting risk scenarios.
            decimal deltaOptions =
                PfRisk.RiskByUnderlying(underlying, Metric.DeltaTotal) - Portfolio[underlying].Quantity;
            // double deltaAcrossDs LastDeltaAcrossDsOptionsOnly.TryGetValue(underlying, out double deltaAcrossDs);
            if (Math.Abs(deltaOptions) < 10)
            {
                Log($"{Time} RequestPfRiskScenarios: {underlying} Delta across Ds is too low ({deltaOptions:0.00}). Not requesting risk scenarios.");
                return;
            }

            RequestPfRiskScenariosPb request = new()
            {
                Ts = Time.ToString(DatetTmeFmtProto, CultureInfo.InvariantCulture),
                Underlying = underlying
            };
            request.Holdings.Add(PortfolioOptionHoldings(underlying));
            
            // A regime change can fire before the IVSurface exists for this underlying, and indexing the dictionary threw
            SSVIParamsDictionary riskParams = CurrentSurfaceParams(equity);
            if (riskParams == null || riskParams.Count == 0)
            {
                Log($"{Time} RequestPfRiskScenarios: no SSVI state for {underlying} yet — not requesting risk scenarios.");
                return;
            }
            request.Params.AddRange(IVSSSVIParamsToPb(underlying, riskParams.ToDictionary()));

            var snap = GetMarketDataSnapUnderlyingOnly(underlying);
            request.MarketDataSnaps.Add(snap);

            // Send request - response is handled in WsClient.ResponseReceived -> EventHandlers
            Log($"{Time} RequestPfRiskScenarios: {underlying}");

            _ = rMQClient.SendMessageAsync(request);
        }

        private void RequestStressTestDs()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            Cfg.Ticker.DoForEach(s => RequestStressTestDs(Securities[s].Symbol));
        }

        private void ScheduleRegularRequestStressTestDs(TimeSpan startTime, TimeSpan endTime, int intervalSeconds = 60)
        {
            TimeSpan currentTime = startTime;
            while (currentTime <= endTime)
            {
                Schedule.On("RequestStressTestDs", DateRules.EveryDay(symbolSubscribed), TimeRules.At(currentTime), RequestStressTestDs);
                currentTime = currentTime.Add(new TimeSpan(0, 0, intervalSeconds));
            }
        }

        private void RequestStressTestDs(Symbol underlying)
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed) || !IsPreparingEarningsRelease(underlying)) return;

            // The SSVI filter is built lazily once calibration params arrive; until then there is
            // nothing to send (this is what threw KeyNotFound for a contract with no filter yet).
            var equity = ToEquity(underlying);
            if (CurrentSurfaceParams(equity) is null) return;

            Log($"{Time} RequestStressTestDs: {underlying}");

            // Build request
            RequestStressTestDsPb requestStressTestDs = new()
            {
                Ts = Time.ToString(DatetTmeFmtProto, CultureInfo.InvariantCulture),
                Underlying = underlying,
                AlgoMode = LiveMode ? AlgoModePb.Live : AlgoModePb.Backtest,
                // Same shock distance as the target-portfolio request: the EOD hedge reads this
                // grid, so a mismatch would size the hedge off a different profile than the book.
                CornerSigma = Cfg.ThetaCornerSigma,
                WingSigma = Cfg.ThetaWingSigma,
                GapWindowDays = Cfg.ThetaGapWindowDays,
                StressTestMethod = StressTestMethodFor(underlying)
            };
            requestStressTestDs.Params.AddRange(IVSSSVIParamsToPb(underlying,
                CurrentSurfaceParams(equity)));
            requestStressTestDs.Holdings.Add(PortfolioUnderlyingHoldings(underlying));

            // Stress Test only uses SSVI surface and underlying spot price.
            var snap = GetMarketDataSnapUnderlyingOnly(underlying);
            requestStressTestDs.MarketDataSnaps.Add(snap);
            _ = rMQClient.SendMessageAsync(requestStressTestDs);
        }

        /// <summary>
        /// Start the live surface stream consumer. One stream per underlying; both the execution and
        /// the risk surface id arrive on it and are routed by id.
        /// </summary>
        private void StartSurfaceStream(IEnumerable<string> underlyings)
        {
            var options = new SurfaceStreamOptions
            {
                Host = CfgAlgo.MQHost,
                Port = CfgAlgo.MQPort,
                User = CfgAlgo.MQUser,
                Pass = CfgAlgo.MQPass,
                VirtualHost = CfgAlgo.MQVirtualHost,
                Exchange = Config.Get("surface-stream-exchange", "surfaces"),
                QueuePrefix = Config.Get("surface-stream-prefix", "surface."),
                Offset = Config.Get("surface-stream-offset", "first"),
                Prefetch = (ushort)Math.Max(1, Config.GetInt("surface-stream-prefetch", 200)),
            };
            _surfaceStreamClient = new SurfaceStreamClient(options, msg => Log(msg));
            _ = _surfaceStreamClient.StartAsync(underlyings, OnSurfaceStreamEvent);
        }

        /// <summary>
        /// One live surface event from the stream. `surface_id` selects the destination: the execution
        /// id prices resting orders, the risk id feeds greeks/hedging. Replayed overlaps after a
        /// reconnect are dropped by (symbol, id, ts_snap).
        /// </summary>
        private void OnSurfaceStreamEvent(SurfaceEventPb e)
        {
            if (string.IsNullOrEmpty(e.Underlying) ||
                !Securities.TryGetValue(e.Underlying, out Security security) ||
                security is not Equity equity)
            {
                return;
            }

            if (string.Equals(e.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                LogOncePerDay($"SurfaceStreamFailed:{e.Underlying}:{e.SurfaceId}",
                    $"{Time} OnSurfaceStreamEvent: {e.Underlying} {e.SurfaceId} status=failed; ignored.");
                return;
            }

            bool forExecution = SurfaceIdMatches(e.SurfaceId, ExecutionSurfaceId);
            bool forRisk = SurfaceIdMatches(e.SurfaceId, RiskSurfaceId);
            if (!forExecution && !forRisk)
            {
                LogOncePerDay($"SurfaceStreamUnexpected:{e.SurfaceId}",
                    $"{Time} OnSurfaceStreamEvent: {e.Underlying} {e.SurfaceId} ignored — neither " +
                    $"the execution ({ExecutionSurfaceId}) nor the risk ({RiskSurfaceId}) surface id.");
                return;
            }

            if (!DateTime.TryParseExact(e.TsSnap, DatetTmeFmtProto, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime ts))
            {
                return;
            }

            var key = (equity.Symbol, e.SurfaceId);
            lock (_surfaceStreamGate)
            {
                if (_lastSurfaceStreamTs.TryGetValue(key, out DateTime last) && ts <= last)
                {
                    return;
                }
                _lastSurfaceStreamTs[key] = ts;
            }

            SSVIParamsDictionary parameters = SurfaceStreamClient.ToParams(e);
            if (parameters.Count == 0)
            {
                return;
            }

            ApplySurface(equity, parameters, $"stream {e.SurfaceId}", raw: e.Kind == "raw",
                execution: forExecution, risk: forRisk, eventTime: ts);
            Log($"{Time} OnSurfaceStreamEvent: {equity} {e.SurfaceId} {e.Kind} {e.Status} " +
                $"snap={e.TsSnap} tenors={parameters.Count} spot={e.Spot} -> " +
                $"{(forExecution ? "execution" : "")}{(forExecution && forRisk ? "+" : "")}{(forRisk ? "risk" : "")}");
        }

        /// <summary>
        /// Only used in LiveMode - Backtests receive surfaces through OnData from warehouse.
        /// </summary>
        /// <param name="underlying"></param>
        private void RequestSSVICalibration(Equity underlying)
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;
            
            // Build request
            RequestSSVICalibrationPb requestSsviCalibration = new()
            {
                Ts = Time.ToString(DatetTmeFmtProto, CultureInfo.InvariantCulture),
                Underlying = underlying.Symbol.Value,
                AlgoMode = LiveMode ? AlgoModePb.Live : AlgoModePb.Backtest
            };

            _ = rMQClient.SendMessageAsync(requestSsviCalibration);

            LastSSVICalibrationRequestTime[underlying.Symbol] = Time;
        }

        private void OnResponseSSVICalibration(object source, ResponseSSVICalibrationEventArgs e)
        {
            if (UseSurfaceStream)
            {
                return;   // live push path: no calibration responses are requested
            }

            Equity underlying = (Equity)Securities[e.ResponseSSVICalibration.Request.Underlying];
            SSVIParamsDictionary responseParams = new(e.ResponseSSVICalibration.Params.ToArray());
            if (responseParams.Count == 0)
            {
                Log($"{Time} OnResponseSSVICalibration: {underlying} empty calibration. Ignoring.");
                return;
            }

            // One entry point with the warehouse rows: the calibration is the product.
            // A calibration response carries ONE surface and no id, so it is the EXECUTION product. Mirror
            // it into the risk store only while both roles share an id — with a distinct risk-surface-id
            // the risk state must come from its own feed, never from the execution stream.
            bool alsoRisk = !RiskSurfaceIsDistinct;
            DateTime? responseTs = DateTime.TryParseExact(e.ResponseSSVICalibration.Ts, DatetTmeFmtProto,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedTs) ? parsedTs : null;
            ApplySurface(underlying, responseParams, "ssvi calibration", raw: true, execution: true, risk: alsoRisk,
                eventTime: responseTs);
            if (!alsoRisk)
            {
                LogOncePerDay($"RiskSurfaceSourceMissing:{underlying.Symbol.Value}",
                    $"{Time} OnResponseSSVICalibration: {underlying} risk surface ({RiskSurfaceId}) has no live source yet — " +
                    $"only the execution surface ({ExecutionSurfaceId}) is being updated from calibration responses.");
            }
        }

        protected override void OnSurfaceUpdated(object sender, IVSurfaceSSVIOnUpdateEventArgs<SSVIParamsDictionary> e)
        {
            if (!ActiveRegimes.TryGetValue(e.Equity, out var regimes)) return;
            // if (!ActiveRegimes.TryGetValue(e.Equity, out var regimes) || !regimes.Contains(MarketRegime.PostEarningsRelease)) return;
            
            Log($"{Time} OnSSVISurfaceUpdated(): ...");
                
            if (!IvSurfaceSsviExecution.TryGetValue(e.Equity, out IIVSurface executionSurface))
            {
                LogOncePerDay($"OnSurfaceUpdated:NoExecutionSurface:{e.Equity.Symbol.Value}",
                    $"{Time} OnSurfaceUpdated(): {e.Equity} has no execution surface yet — scenario refresh skipped.");
                return;
            }

            List<PfRiskScenarioPb> scenarios = new();
            // Only need scenarios for the targetHoldings
            foreach ((Symbol symbol, decimal targetQ) in TargetHoldings.Where(kvp => kvp.Key.SecurityType == SecurityType.Option))
            {
                // A target can name a contract we never subscribed: the book is resolved against the
                // session chain and the subscription sync may not have carried it yet (or the resolved
                // symbol and the subscribed one differ by SID). Indexing Portfolio/Securities there
                // killed the run with KeyNotFoundException('AMAT 280121C00600000'), so skip and say so.
                if (!Securities.TryGetValue(symbol, out Security security) || security is not Option option)
                {
                    LogOncePerDay($"OnSurfaceUpdated:NotSubscribed:{symbol.Value}",
                        $"{Time} OnSurfaceUpdated(): target holding {symbol.Value} has no subscription — excluded from the scenario refresh.");
                    continue;
                }

                decimal orderQ = targetQ - Portfolio[symbol].Quantity;
                if (orderQ == 0) continue;

                // A target can name an expiry the execution surface does not fit (expired today, or a
                // tenor the request's params omitted). Throwing here killed the run; skip the leg for
                // this scenario refresh and say so once per contract per day.
                if (!executionSurface.HasParams(option))
                {
                    LogOncePerDay($"OnSurfaceUpdated:NoTenor:{symbol.Value}",
                        $"{Time} OnSurfaceUpdated(): execution surface has no tenor for {symbol.Value} " +
                        $"(expiry {option.Expiry:yyyy-MM-dd}) — excluded from the scenario refresh.");
                    continue;
                }
                double midIv = executionSurface.IV(option);
                float ivSpread = (float)(IvAsk(symbol) - IvBid(symbol));
                float entryIvSsvi = (float)midIv - Math.Sign(orderQ) * ivSpread / 2;
                decimal midPriceUnderlying = MidPrice(e.Equity.Symbol);
                double npvEntry = OptionContractWrap.E(this, option, Time.Date).NPV(entryIvSsvi, midPriceUnderlying);
                double currentMid = (double)MidPrice(option.Symbol);
                        
                PfRiskScenarioPb scenario = new()
                {
                    Underlying = e.Equity.Symbol.Value,
                    DPL = 0,
                    Score = 100*(currentMid - npvEntry) * Math.Sign(orderQ),  // Half the spread in USD
                    DPLEqHedged = 0,
                };
                scenario.HoldingsHedge.Add(symbol.Value, new HoldingPb
                {
                    Symbol = symbol.Value,
                    Quantity = (float)orderQ,
                    SecurityType = SecurityTypePb.Option
                });
                scenario.IvEnter.Add(symbol.Value, entryIvSsvi);
                scenarios.Add(scenario);
            }
                
            RiskScenarioHandler.SetScenarios(scenarios.ToArray());
        }

        private void OnResponsePfRiskScenarios(object source, ResponsePfRiskScenariosEventArgs e)
        {
            // When the risk scenario was requested, likely not delta neutral hedged. In order to filter for scenarios
            // that reduce the final absolute equity position, need to filter for those where requested equity position + hedge equity quantity is lower than current deltaTotalOptions.

            string underlyingStr = e.ResponsePfRiskScenarios.Underlying;
            Symbol underlying = Securities[underlyingStr].Symbol;
            float deltaTotalOptions = (float)(PfRisk.RiskByUnderlying(underlying, Metric.DeltaTotal) -
                Portfolio[underlying].Quantity);
            float eodDeltaToHedge = LastDeltaAcrossDsOptionsOnly.TryGetValue(underlying, out double v) ? (float)v : deltaTotalOptions;
            HoldingPb h;
            List<PfRiskScenarioPb> validScenarios = new();
            foreach (var scenario in e.ResponsePfRiskScenarios.PfRiskScenarios)
            {
                float holdingsCurrentQty = scenario.HoldingsCurrent.TryGetValue(underlyingStr, out h) ? h.Quantity : 0;
                float holdingsHedgeQty = scenario.HoldingsHedge.TryGetValue(underlyingStr, out h) ? h.Quantity : 0;
                float netUnderlyingPosition = holdingsCurrentQty + holdingsHedgeQty;

                if (Math.Abs(netUnderlyingPosition) < Math.Abs(eodDeltaToHedge) && Math.Abs(eodDeltaToHedge) > 5 && scenario.Score > 0)
                {
                    validScenarios.Add(scenario);
                }
            }
            // Only the first 10 scnearios with highest score
            validScenarios = validScenarios.OrderByDescending(s => s.Score).Take(10).ToList();

            RiskScenarioHandler.SetScenarios(validScenarios.ToArray());
            Log($"{Time} OnResponsePfRiskScenarios: updated {validScenarios.Count} scenarios.");

            // Log for all scenarios the option, direction and utility. Log each option only once. That is, if already picked in previous scenario, skip it. Combine all into a single log message.
            HashSet<string> loggedOptions = new();
            List<string> logMessages = new();
            foreach (var scenario in validScenarios)
            {
                float holdingsCurrentQty = scenario.HoldingsCurrent.TryGetValue(underlyingStr, out h) ? h.Quantity : 0;
                float holdingsHedgeQty = scenario.HoldingsHedge.TryGetValue(underlyingStr, out h) ? h.Quantity : 0;

                foreach (var kvp in scenario.HoldingsHedge)
                {
                    if (scenario.Score < 0 || kvp.Value.Quantity == 0 || !loggedOptions.Add(kvp.Key)) continue;
                    logMessages.Add($"{kvp.Key}, " +
                        $"Direction={Num2Direction(kvp.Value.Quantity)}, " +
                        $"Utility={scenario.Score:0.00}, " +
                        $"QPfRequest={holdingsCurrentQty:0.0}, " +
                        $"QPfHedge={holdingsHedgeQty:0.0}"
                    );
                }
            }

            Log($"{Time} OnResponsePfRiskScenarios: {underlyingStr}, eodDeltaToHedge={eodDeltaToHedge}, deltaTotalOptions={deltaTotalOptions:0.00}, positionUnderlying={Portfolio[underlying].Quantity}\n{string.Join("\n", logMessages)}");

            TaskHandler.Add("RunSignals", new Task(() => RunSignals(underlying)));
        }

        public bool IsPastEarningsEntryStartTime(Symbol underlying)
        {
            if (!CfgAlgo.EarningsEntryStartTime.TryGetValue(underlying.Value, out List<int> hourMin))
            {
                if (!CfgAlgo.EarningsEntryStartTime.TryGetValue(CfgDefault, out hourMin))
                {
                    Error($"{Time} IsPastEarningsEntryStartTime: No entry for '{underlying.Value}' or default '{CfgDefault}'");
                    return false; // or true, depending on desired default behavior
                }
            }
            return Time.TimeOfDay >= new TimeSpan(hourMin[0], hourMin[1], 0);
        }

        private void FetchTargetPortfolios()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            Cfg.Ticker.DoForEach(s => RequestTargetPortfolios(Securities[s].Symbol, scheduled: true));
        }

        /// <summary>
        /// The minutes after the session open at which target-portfolio requests are scheduled.
        /// The earliest one is the SOD request; the restart watchdog is gated on it.
        /// </summary>
        private List<int> TargetPortfolioRequestMinutes(Symbol underlying) =>
            Cfg.RequestTargetPortfolioOnMinAfterOpen.TryGetValue(underlying, out List<int> mins)
                ? mins
                : Cfg.RequestTargetPortfolioOnMinAfterOpen[CfgDefault];

        /// <summary>
        /// Union of session-open-offset request times and (theta profile only) the configured
        /// HH:MM ET ScheduledRebalances clock times, deduplicated and sorted. Both live and
        /// backtest schedule the same set so Mind sees the same request cadence.
        /// </summary>
        private List<TimeSpan> ScheduledTargetPortfolioTimes(Symbol underlying)
        {
            var times = new SortedSet<TimeSpan>();
            foreach (int m in TargetPortfolioRequestMinutes(underlying))
            {
                times.Add(TimeSpan.FromMinutes(9 * 60 + 30 + m));
            }
            if (UseThetaProfile(underlying) && Cfg.ScheduledRebalances != null)
            {
                foreach (string raw in Cfg.ScheduledRebalances)
                {
                    string s = raw?.Trim();
                    if (string.IsNullOrEmpty(s)) continue;
                    if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out TimeSpan t) &&
                        t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                    {
                        times.Add(t);
                    }
                    else
                    {
                        Log($"{Time} ScheduledTargetPortfolioTimes: ignoring invalid ScheduledRebalances entry '{raw}' for {underlying}");
                    }
                }
            }
            return times.ToList();
        }

        /// <summary>
        /// Sets the target-portfolio jump anchor from a response's spot (echo of the request's
        /// snapshot spot), falling back to the spot remembered when the request was sent. The
        /// anchor is what the 3% UnderlyingMovedX2RequestTargetPortfolio trigger measures from.
        /// </summary>
        private void SetTargetPortfolioSpotAnchor(Symbol underlying, ResponseTargetPortfoliosPb response)
        {
            try
            {
                decimal spot = 0;
                double protoSpot = response.Spot;
                if (double.IsFinite(protoSpot) && protoSpot > 0)
                {
                    spot = (decimal)protoSpot;
                }
                else
                {
                    // Older mind builds do not echo the spot: recover it from the snapshot sent
                    // with the request, matched on the echoed request timestamp.
                    _targetPortfolioRequestSpot.TryRemove((underlying.Value, response.Ts), out spot);
                }
                // The response answers this underlying's request; drop any other remembered spots
                // (dropped / expired requests that will never be answered).
                foreach (var key in _targetPortfolioRequestSpot.Keys
                             .Where(k => k.Underlying == underlying.Value)
                             .ToList())
                {
                    _targetPortfolioRequestSpot.TryRemove(key, out _);
                }

                if (spot <= 0)
                {
                    Log($"{Time} SetTargetPortfolioSpotAnchor: {underlying} response ts={response.Ts} carries no spot and no matching request spot — anchor unchanged.");
                    return;
                }

                if (TargetPortfolioMoveTriggers.TryGetValue(underlying, out TargetPortfolioMoveTrigger trigger))
                {
                    trigger.SetAnchor(spot);
                    Log($"{Time} SetTargetPortfolioSpotAnchor: {underlying} anchor={spot:0.00##} rate={trigger.ChangeToAlert} requestTs={response.Ts}.");
                }
                else
                {
                    Log($"{Time} SetTargetPortfolioSpotAnchor: {underlying} no TargetPortfolioMoveTrigger registered — anchor not set.");
                }
            }
            catch (Exception ex)
            {
                Error($"{Time} SetTargetPortfolioSpotAnchor: {underlying}. {ex.Message}.");
            }
        }

        /// <summary>
        /// Restart recovery for the target portfolio. Lean does not replay a daily event whose time
        /// has already passed, so a process started after the SOD request time would otherwise run
        /// without a book — and therefore without orders — until the next scheduled fetch. Runs
        /// every minute and asks Mind for a book once all three conditions hold: none is present for
        /// the underlying, the SOD request time is behind us, and the execution surface is here
        /// (Mind prices the request off it). The request is FORCED, like the mid-day restart call in
        /// <see cref="AfterInitializeAlgo"/>: the ordinary gates (regime set, entry-start time) are
        /// exactly what has just failed to produce a book. At most one request in flight, and at
        /// most one attempt per <see cref="TargetPortfolioRecoveryInterval"/> per underlying.
        /// </summary>
        private void EnsureTargetPortfolioRequested()
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            foreach (string tickerStr in Cfg.Ticker.Where(t => !string.IsNullOrWhiteSpace(t)))
            {
                Equity equity = Securities[tickerStr] as Equity;
                if (equity == null) continue;
                Symbol underlying = equity.Symbol;

                if (TargetPortfolios.TryGetValue(underlying, out List<TargetPortfolioPb> book) && book.Count > 0)
                {
                    continue;
                }

                List<int> mins = TargetPortfolioRequestMinutes(underlying);
                if (mins.Count == 0) continue;   // nothing scheduled for this name, so nothing was missed
                int sodMinute = mins.Min();
                // Before the SOD request the scheduled fetch is still to come; doing nothing is correct.
                if (!IsMyMarketOpen(symbolSubscribed, TimeSpan.FromMinutes(sodMinute))) continue;

                if (CurrentSurfaceParams(equity) is not { Count: > 0 })
                {
                    LogOncePerDay($"EnsureTargetPortfolioRequested:NoSurface:{underlying.Value}",
                        $"{Time} EnsureTargetPortfolioRequested: {underlying} has no target portfolio and the " +
                        $"SOD request time ({sodMinute} min after open) has passed, but the execution surface " +
                        "is not here yet — waiting for it.");
                    continue;
                }

                // A request already in flight will answer (or expire) on its own; a second send
                // would be conflated away by the client.
                if (HasPendingDecisionRequest()) return;

                if (_lastTargetPortfolioRecoveryRequest.TryGetValue(underlying, out DateTime last) &&
                    Time - last < TargetPortfolioRecoveryInterval)
                {
                    continue;
                }

                Log($"{Time} EnsureTargetPortfolioRequested: {underlying} has no target portfolio, the SOD " +
                    $"request time ({sodMinute} min after open) has passed and the execution surface is " +
                    "present — requesting one.");
                _lastTargetPortfolioRecoveryRequest[underlying] = Time;
                RequestTargetPortfolios(underlying, force: true);
            }
        }

        private void FetchPfRiskScenarios()
        {
            // Scheduled every 15 minutes; skipped during warm-up (see OnWarmupFinished, which calls it once).
            if (IsWarmingUp) return;
            Cfg.Ticker.DoForEach(s => RequestPfRiskScenarios(Securities[s].Symbol));
        }

        private void SetTargetHoldingsToZeroAfterEarnings(Symbol underlying)
        {
            // A theta-capture book IS the post-earnings position: flattening it here would undo
            // every target the profile just produced.
            if (UseThetaProfile(underlying)) return;
            if (IsAfterEarningsRelease(underlying))
            {
                string pfBeforeStr = string.Join(", ",
                    TargetHoldings.Where(h => Underlying(h.Key) == underlying).Select(kvp => $"{kvp.Key}={kvp.Value}"));
                foreach (var kvp in Portfolio.Where(kvp =>
                             kvp.Key.SecurityType == SecurityType.Option && kvp.Key.Underlying == underlying))
                {
                    TargetHoldings[kvp.Key] = 0;
                }

                string pfAfterStr = string.Join(", ",
                    TargetHoldings.Where(h => Underlying(h.Key) == underlying).Select(kvp => $"{kvp.Key}={kvp.Value}"));
                Log($"{Time} SetTargetHoldingsToZeroAfterEarnings: {underlying} {pfBeforeStr} -> {pfAfterStr}");
                SyncOptionSubscriptions(underlying, "SetTargetHoldingsToZeroAfterEarnings");
            }
        }

        public override void OnEndOfAlgorithm()
        {
            base.OnEndOfAlgorithm();
            _surfaceStreamClient?.Dispose();
            pricer?.Dispose();
            rMQClient.Dispose();
        }
    }
}
