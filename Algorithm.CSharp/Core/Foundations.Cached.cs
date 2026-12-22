using System;
using System.Linq;
using System.Collections.Generic;
using Accord.Statistics;
using QuantConnect.Data.Market;
using QuantConnect.Securities.Equity;
using QuantConnect.Orders;
using static QuantConnect.Algorithm.CSharp.Core.Statics;
using QuantConnect.Algorithm.CSharp.Core.Indicators;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public partial class Foundations : QCAlgorithm
    {
        // Cached Methods
        /// <summary>Symbols with a hedge submission between the ticket check and the order call.</summary>
        private readonly HashSet<Symbol> hedgeSubmitting = new();
        /// <summary>High-water spread fraction per resting equity hedge ticket (aggressiveness achieved).</summary>
        private readonly Dictionary<int, decimal> _hedgeBestSpreadFraction = new();

        public VoidArg1Function<Symbol> HedgeOptionWithUnderlying;
        public Func<Symbol, int, Resolution, IEnumerable<TradeBar>> HistoryWrap;
        public Func<Symbol, decimal> TickSize;
        public Func<Symbol, double> AtmIVCached;
        public Func<Symbol, bool> IsDeltaHedgeInProgress;

        public void AssignCachedFunctions()
        {
            //HedgeWithIndex = Cache(GetHedgeWithIndex, () => Time, maxKeys: 1);
            HedgeOptionWithUnderlying = Cache(GetHedgeOptionWithUnderlying, (Symbol symbol) => (Time.Trim(TimeSpan.TicksPerSecond), Underlying(symbol)));
            HistoryWrap = Cache(GetHistoryWrap, (Symbol symbol, int window, Resolution resolution) => (Time.Date, symbol, window, resolution));  // not correct for resolution < daily
            TickSize = Cache(GetTickSize, (Symbol symbol) => symbol, maxKeys: 1);
            AtmIVCached = Cache(GetAtmIV, (Symbol symbol) => (Time.Trim(TimeSpan.TicksPerSecond), symbol));
            IsDeltaHedgeInProgress = Cache(GetIsDeltaHedgeInProgress, (Symbol symbol) => (Time.Trim(TimeSpan.TicksPerSecond), symbol));
        }
        public double AtmIV(Symbol symbol) => AtmIVCached(symbol);
        /// <summary>
        /// Ask IV strongly slopes up close to expiration (1-3 days), therefore rendering midIV not a good indicator. Would wanna use contracts expiring later. This will lead to a
        /// jump in AtmIV when referenced contracts are switched. How to make it smooth?
        /// </summary>
        public double GetAtmIV(Symbol symbol)
        {
            return IvSurfaceSsviRisk.TryGetValue(ToEquity(Underlying(symbol)), out IIVSurface ivs) ? ivs.AtmIv() : 0;
        }

        private double GetBeta(Symbol index, Symbol asset, int periods, Resolution resolution = Resolution.Daily)
        {
            // needs caching as multiple option contracts will run this method for the same underlying.
            var logReturnsAsset = LogReturns(HistoryWrap(asset, periods, resolution).Select(tb => (double)tb.Close).ToArray());
            var logReturnsIndex = LogReturns(HistoryWrap(index, periods, resolution).Select(tb => (double)tb.Close).ToArray());
            int minSize = Math.Min(logReturnsAsset.Length, logReturnsIndex.Length);

            if (minSize != periods - 1)  // Log returns removes 1.
            {
                Debug($"Beta() Error: The received periods are smaller than the requested periods, likely due to missing historical data for request. Returning 0 beta. {index}. {asset} {periods} {resolution}");
            }
            if (minSize == 0)
            {
                return 0;
            }
            return Covariance(logReturnsAsset, logReturnsIndex, periods) / logReturnsIndex.Variance(unbiased: true);
        }

        private bool GetIsDeltaHedgeInProgress(Symbol underlying)
        {
            return orderTickets.ContainsKey(underlying) && orderTickets[underlying].Any(t => orderSubmittedPartialFilledUpdated.Contains(t.Status));
        }

        /// <summary>
        /// Closely related to GedHedgeWithIndex, but hedges with the underlying instead of the index.
        /// To avoid dynamic over hedging, best used rarely. For example once per fill only.
        /// To be refactored with a more generic hedging function searching for the best hedge given the current portfolio.
        /// </summary>
        private void GetHedgeOptionWithUnderlying(Symbol symbol)
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return;

            Symbol underlying = Underlying(symbol);

            // Special case scenario
            if (IsEODAcrossDsHedge(underlying))
            {
                decimal quantity = -(decimal)LastDeltaAcrossDsOptionsOnly[underlying] - Portfolio[underlying].Quantity;
                Log($"{Time} {underlying} GetHedgeOptionWithUnderlying with LastDeltaAcrossDsOptionsOnly: {LastDeltaAcrossDsOptionsOnly[underlying]}, quantity: {quantity}, Position: {Portfolio[underlying].Quantity}");
                if (Math.Abs(quantity) > 1)
                {
                    ExecuteHedge(underlying, quantity);
                }
                return;
            }
            
            decimal deltaTotal = PfRisk.RiskByUnderlying(underlying, HedgeMetric(underlying));
            if (PfRisk.IsUnderlyingDeltaExceedingBand(symbol, deltaTotal))
            {
                ExecuteHedge(underlying, EquityHedgeQuantity(underlying));
            }
            else
            {
                Log($"{Time} GetHedgeOptionWithUnderlying. underlying={underlying} Not hedging because deltaTotal={deltaTotal}.");
            }
        }

        public bool IsEODAcrossDsHedge(Symbol underlying)
        {
            if (IsWarmingUp || !IsMyMarketOpen(symbolSubscribed)) return false;

            DateTime nextReleaseDate = NextReleaseDate(underlying);
            DateTime nextMarketClose = NextMarketClose.TryGetValue(underlying, out nextMarketClose) ? nextMarketClose : GetNextMarketClose(underlying);            
            TimeSpan hedgeToAcrossDs = nextMarketClose.TimeOfDay - TimeSpan.FromMinutes(Cfg.MinutesBeforeCloseHedgeToAcrossDs);
            
            return LastDeltaAcrossDsOptionsOnly.ContainsKey(underlying)
                && Time.TimeOfDay  >= hedgeToAcrossDs
                && nextReleaseDate == Time.Date;
        }
        
        /// <summary>
        /// Adjusting Heding Frequency by adjusting volatilty. Not making sense to me how adjust vola helps with hedging frequency, but can adjust the threhold...
        /// Vola Bias (Vola up -> All Deltas closer to 0.5 (C) / -0.5 (P))
        ///      Short Gamma + Trending    -> Hedge often (defensively)
        ///      Short Gamma + Range Bound -> Hedge less  (hedges are losers)
        ///      Long  Gamma + Trending    -> Hedge less  (let delta run)
        ///      Long  Gamma + Range Bound -> Hedge often (hedges are winners)
        /// </summary>
        /// <param name="symbol"></param>
        /// <param name="quantity"></param>
        /// <param name="orderType"></param>
        /// <summary>
        /// The schedules matching `underlying` right now, classified by their Direction attribute.
        ///
        /// A schedule matches when its underlying key (ticker, falling back to `_`), its
        /// MarketRegime (one of the active regimes) and its [Start, End] window all fit the current
        /// cycle. Direction decides what it means:
        ///   "Hold"      — restrictive: do not hedge while this window is in force
        ///   "Buy"/"Sell"— permissive: hedge in that direction, priced with EquityHedgeMode
        /// No matching schedule at all means neither style applies and hedging proceeds normally.
        /// </summary>
        private (HedgeScheduleCfg Hold, HedgeScheduleCfg Buy, HedgeScheduleCfg Sell) MatchHedgeSchedules(Symbol underlying)
        {
            if (Cfg.HedgeSchedules == null || Cfg.HedgeSchedules.Count == 0) return (null, null, null);

            Symbol equitySymbol = underlying.SecurityType == SecurityType.Equity ? underlying : Underlying(underlying);
            if (!Securities.ContainsKey(equitySymbol)) return (null, null, null);

            string key = equitySymbol.Value;
            if (!Cfg.HedgeSchedules.TryGetValue(key, out List<HedgeScheduleCfg> schedules) || schedules == null)
            {
                if (!Cfg.HedgeSchedules.TryGetValue(CfgDefault, out schedules) || schedules == null) return (null, null, null);
            }

            // COMPUTE the regime, do not read the dictionary. ActiveRegimes is refreshed by a 1-minute
            // schedule and only while IsMyMarketOpen is true, so at 09:30:00 it still holds the PRE-OPEN
            // set: a "Hold" window starting at the open matched nothing and the algo hedged into it.
            HashSet<MarketRegime> regimes;
            try
            {
                regimes = GetMarketRegimes(equitySymbol);
            }
            catch
            {
                regimes = ActiveRegimes.TryGetValue((Equity)Securities[equitySymbol], out HashSet<MarketRegime> active)
                    ? active
                    : new HashSet<MarketRegime>();
            }

            TimeSpan now = Time.TimeOfDay;
            HedgeScheduleCfg hold = null, buy = null, sell = null;
            foreach (HedgeScheduleCfg schedule in schedules)
            {
                if (!Enum.TryParse(schedule.MarketRegime, out MarketRegime regime) || !regimes.Contains(regime)) continue;
                TimeSpan scheduleStart = AlgoConfig.GetTimeSpan(schedule.Start);
                TimeSpan scheduleEnd = AlgoConfig.GetTimeSpan(schedule.End);
                if (now < scheduleStart || now > scheduleEnd) continue;

                switch ((schedule.Direction ?? string.Empty).Trim().ToUpperInvariant())
                {
                    case "HOLD": hold ??= schedule; break;
                    case "BUY": buy ??= schedule; break;
                    case "SELL": sell ??= schedule; break;
                }
            }
            return (hold, buy, sell);
        }

        /// <summary>True when a matching schedule says "Hold" — hedging is suppressed for the window.</summary>
        public bool IsHedgeOnHold(Symbol underlying) => MatchHedgeSchedules(underlying).Hold != null;

        // Delta basis imposed by a matching schedule, memoized per underlying per minute: GetHedgingMode
        // is on the hot path (every utility/greek) and MatchHedgeSchedules recomputes the regime set.
        private readonly Dictionary<Symbol, (DateTime Minute, byte? Mode)> _scheduledHedgeModeCache = new();

        /// <summary>
        /// Delta basis (0..4) imposed by an active hedge schedule for this underlying, or null when no
        /// schedule sets one (inherit the global EquityHedgeMode). Direction-agnostic: the basis is a
        /// property of the underlying, not of the side being hedged.
        /// </summary>
        public byte? ScheduledHedgeMode(Symbol underlying)
        {
            if (Cfg.HedgeSchedules == null || Cfg.HedgeSchedules.Count == 0) return null;

            Symbol equity = Underlying(underlying);
            DateTime minute = Time.Date.AddMinutes(Math.Floor(Time.TimeOfDay.TotalMinutes));
            if (_scheduledHedgeModeCache.TryGetValue(equity, out (DateTime Minute, byte? Mode) cached) && cached.Minute == minute)
            {
                return cached.Mode;
            }

            (HedgeScheduleCfg hold, HedgeScheduleCfg buy, HedgeScheduleCfg sell) = MatchHedgeSchedules(equity);
            byte? mode = (buy ?? sell ?? hold)?.EquityHedgeMode;
            _scheduledHedgeModeCache[equity] = (minute, mode);
            return mode;
        }

        /// <summary>The permissive Buy/Sell schedule for this direction, or null when none matches.</summary>
        public HedgeScheduleCfg GetActiveHedgeSchedule(Symbol underlying, OrderDirection direction)
        {
            (HedgeScheduleCfg _, HedgeScheduleCfg buy, HedgeScheduleCfg sell) = MatchHedgeSchedules(underlying);
            return direction == OrderDirection.Buy ? buy : sell;
        }

        /// <summary>
        /// Delta-hedge band width in SHARES for the requested shape. Both shapes are cheap, so every
        /// caller names the shape it wants; <see cref="PortfolioRisk.IsUnderlyingDeltaExceedingBand"/>
        /// evaluates BOTH on every check to log them side by side and gates only on the configured one.
        ///   Intercept = intercept + |gammaFactor * GammaTotal| (the historical linear rule).
        ///   Gamma     = |S * Gamma| * sigma * sqrt(horizonMinutes / 390): the delta drift expected over
        ///               the rehedge horizon. NO intercept / floor / cap here — the intercept is a
        ///               share count calibrated at one price level, and the gamma band must stay a pure
        ///               function of dollar gamma and vol (scale-free w.r.t. the stock price).
        /// </summary>
        public decimal GammaBandThreshold(Symbol underlying, HedgeBandShape shape)
        {
            if (shape == HedgeBandShape.Gamma)
            {
                double sigma = Convert.ToDouble(Securities[underlying].VolatilityModel.Volatility);
                if (!(sigma > 0) || !double.IsFinite(sigma)) return 0m;

                double horizonMinutes = Cfg.HedgeBandHorizonMinutesFor(underlying.Value);
                double drift = sigma * Math.Sqrt(Math.Max(horizonMinutes, 0) / (390.0 * 60.0));   // sqrt(fraction of session)
                double dollarGamma = Convert.ToDouble(PfRisk.RiskByUnderlying(underlying, Metric.GammaTotal)) * Convert.ToDouble(MidPrice(underlying));
                return (decimal)(Math.Abs(dollarGamma) * drift);
            }

            decimal intercept = Cfg.TotalDeltaHedgeThresholdIntercept.TryGetValue(underlying.Value, out decimal i) ? i : Cfg.TotalDeltaHedgeThresholdIntercept[CfgDefault];
            decimal gammaFactor = Cfg.TotalDeltaHedgeThresholdGammaFactor.TryGetValue(underlying.Value, out decimal g) ? g : Cfg.TotalDeltaHedgeThresholdGammaFactor[CfgDefault];
            return intercept + Math.Abs(gammaFactor * PfRisk.RiskByUnderlying(underlying, Metric.GammaTotal));
        }

        public void ExecuteHedge(Symbol symbol, decimal quantity, OrderType? orderType = null)
        {
            Equity equity = (Equity)Securities[symbol];

            if (!Cfg.Ticker.Contains(equity.ToString()))
            {
                Log($"{Time} ExecuteHedge: Not hedging because {equity} is not in Ticker: {string.Join(",", Cfg.Ticker)}");
                return;
            }
            if (quantity == 0)
            {
                Log($"{Time} ExecuteHedge: Not hedging {equity} because quantity={quantity}.");
                return;
            }
            if (!HasSsviSurface(symbol, out string reason))
            {
                // Greeks need the surface. Without it the delta that produced `quantity` is the equity
                // leg plus zeros — hedging on that is what put a wrong hedge out on the first second of
                // live, before the first calibration arrived.
                Log($"{Time} ExecuteHedge: Not hedging {equity}: {reason} (requested quantity={quantity}).");
                return;
            }

            // Hedge schedules: a matching "Hold" schedule suppresses hedging for its window (that is
            // what keeps the algo out of the market for the first minutes after a release). Buy/Sell
            // schedules are permissive and only set the pricing mode; when nothing matches, hedging
            // proceeds as before.
            OrderDirection hedgeDirection = quantity > 0 ? OrderDirection.Buy : OrderDirection.Sell;
            if (IsHedgeOnHold(equity.Symbol))
            {
                Log($"{Time} ExecuteHedge: {equity} qty={quantity} ({hedgeDirection}) skipped — HedgeSchedule Direction=Hold.");
                return;
            }

            decimal price;
            List<OrderTicket> liveTickets = new();
            bool isLiveTickets = false;

            if (orderTickets.TryGetValue(symbol, out List<OrderTicket> tickets))
            {
                // Cancel any tickets ordering the opposite quantity
                tickets.Where(t => t.Quantity * quantity < 0).ToList().ForEach(t => Cancel(t, $"Opposite direction to requested hedge quantity"));

                if (orderType == OrderType.Market)
                {
                    tickets.Where(t => t.OrderType == OrderType.Limit).ToList().ForEach(t => Cancel(t, $"Requested a market order on {equity}"));
                }

                // ANY non-terminal ticket blocks a new hedge. The status filter used to require
                // New/Submitted/Partial/UpdateSubmitted, but a ticket returned by LimitOrder() in LIVE
                // sits in OrderStatus.None until the brokerage transaction handler acknowledges it —
                // and that window is exactly how a second hedge order went out a second later: the
                // first ticket existed, was stored, and still did not count as "live".
                liveTickets = tickets
                    .Where(t => t != null && orderTypeMarketLimit.Contains(t.OrderType) && !orderFilledCanceledInvalid.Contains(t.Status))
                    .ToList();
                isLiveTickets = liveTickets.Any();

                if (liveTickets.Where(t => t.OrderType == OrderType.Limit).Any() && orderType == OrderType.Market)
                {
                    Error($"{Time} ExecuteHedge: {equity}. A market order hedge was requested despite existing limit order tickets. Shouldn't happen, rather make the existing limit orders aggressive.");
                }
            }

            if (!isLiveTickets)
            {
                // The ticket list is read, then order submission happens: without this lease two
                // triggers interleaved on different threads (fill handler + scheduled hedge) both saw an
                // empty list and both submitted.
                lock (hedgeSubmitting)
                {
                    if (!hedgeSubmitting.Add(symbol))
                    {
                        Log($"{Time} ExecuteHedge: {equity} qty={quantity} skipped — another hedge submission for this symbol is in flight.");
                        return;
                    }
                }

                try
                {
                    OrderType _orderType = orderType ?? GetEquityHedgeOrderType(equity);
                    price = GetEquityHedgePrice(equity, _orderType, quantity);

                    QuickLog(new Dictionary<string, string>() { { "topic", "HEDGE" }, { "action", "New OrderEquity" }, 
                        { "f", $"ExecuteHedge" }, { "Symbol", symbol}, { "riskDeltaTotal", quantity.ToString() }, 
                        { "OrderQuantity", quantity.ToString() }, { "Position", Portfolio[symbol].Quantity.ToString() } });
                    OrderEquity(symbol, quantity, price, _orderType);
                }
                finally
                {
                    lock (hedgeSubmitting)
                    {
                        hedgeSubmitting.Remove(symbol);
                    }
                }
            }
            else
            {
                string msg = $"{Time} ExecuteHedge: Not hedging {equity} because quantity={quantity}, isLiveTickets={isLiveTickets}, " +
                             $"pending=[{string.Join(", ", liveTickets.Select(t => $"id={t.OrderId} status={t.Status} qty={t.Quantity}"))}].";
                Log(msg);
            }
        }

        /// <summary>
        /// Default order type for hedging is limit. If spread is tiny, use market order.
        /// </summary>
        /// <param name="equity"></param>
        /// <returns></returns>
        public OrderType GetEquityHedgeOrderType(Equity equity)
        {
            // Hedges are ALWAYS limit orders. A tight spread used to become a market order; instead the
            // limit price is placed at the touch (ask to buy, bid to sell) in GetEquityHedgePrice, which
            // pays the same spread but keeps the order cancellable and its price visible.
            return OrderType.Limit;
        }

        enum EquityHedgeMode {
            Agressive,
            MidPrice,
            Passive,
            // Size-weighted mid (MicroPrice). Starts there and only ever ratchets toward the touch:
            // the resting ticket price is the high-water mark (buy) / low-water mark (sell), so a
            // quote moving away never relaxes an order that already became more aggressive.
            MicroPrice,
            // Learned execution model (FillRace): all passive levels are scored by a GBT ensemble
            // and the cheapest expected-cost level is chosen, or the touch is crossed if none beats it.
            FillRace,
        }

        /// <summary>
        /// Gamma long - trailing limit orders.
        /// Gamma short - hedge more tightly - midPrice Limit Orders.
        /// </summary>
        public decimal GetEquityHedgePrice(Equity equity, OrderType orderType, decimal quantity, OrderTicket? ticket = null)
        {
            OrderDirection direction = quantity > 0 ? OrderDirection.Buy : OrderDirection.Sell;

            bool isPriceMovingAway = (ticket != null && ticket.UpdateRequests.Count > Cfg.LimitOrderUpdateBeforeMarketOrderConversion);
            // A spread tight enough that we would previously have crossed it with a market order is paid
            // with a limit AT the touch instead — same fill odds, no market order in the book.
            bool isTinySpread = Spread(equity) <= Cfg.MaxSpreadForMarketOrderHedging;
            // Pricing only. The delta basis lives on Cfg.EquityHedgeMode; the two used to share this
            // key, so a value that meant "MvDelta" here was silently clamped to Passive.
            int modeInt = Cfg.EquityHedgePricingMode.TryGetValue(equity.Symbol.Value, out modeInt) ? modeInt : Cfg.EquityHedgePricingMode[CfgDefault];
            // An active hedge schedule dictates the mode for its window (byte in the config, the same
            // 0/1/2 encoding as EquityHedgeMode); otherwise the per-underlying setting applies.
            // A schedule now carries the DELTA basis in EquityHedgeMode and, optionally, the pricing in
            // EquityHedgePricingMode. Pricing is overridden only when the schedule sets it.
            HedgeScheduleCfg activeSchedule = GetActiveHedgeSchedule(equity.Symbol, direction);
            if (activeSchedule?.EquityHedgePricingMode is byte schedulePricing) modeInt = schedulePricing;
            int maxMode = Enum.GetValues(typeof(EquityHedgeMode)).Length - 1;
            modeInt = Math.Min(Math.Max(modeInt, 0), maxMode);
            EquityHedgeMode mode = (EquityHedgeMode)Enum.GetValues(typeof(EquityHedgeMode)).GetValue(modeInt);

            // Escalation ladder: Passive -> Mid. It used to jump straight to Agressive (price at the
            // touch, paying the whole spread) as soon as the ticket had been updated more than
            // LimitOrderUpdateBeforeMarketOrderConversion times, which made every chased hedge the most
            // expensive fill we do. Crossing is kept only for spreads so tight that a mid price is not
            // representable; an explicitly configured Agressive (or Mid) is never downgraded.
            if (isTinySpread && mode != EquityHedgeMode.MicroPrice && mode != EquityHedgeMode.FillRace)
            {
                mode = EquityHedgeMode.Agressive;
            }
            else if (isPriceMovingAway && mode == EquityHedgeMode.Passive)
            {
                mode = EquityHedgeMode.MidPrice;
            }

            decimal price;
            switch (orderType)
            {
                case OrderType.Market:
                    return MidPrice(equity.Symbol);

                case OrderType.Limit:
                    price = (mode, direction) switch
                    {
                        //// Aggressively limit order at worst price like a market order.
                        (EquityHedgeMode.Agressive, OrderDirection.Buy) => equity.AskPrice,
                        (EquityHedgeMode.Agressive, OrderDirection.Sell) => equity.BidPrice,

                        // Earn the spread.
                        (EquityHedgeMode.Passive, OrderDirection.Buy) => equity.BidPrice + 0.01m,
                        (EquityHedgeMode.Passive, OrderDirection.Sell) => equity.AskPrice - 0.01m,

                        // Micro price: fair-value lean inside the spread. Monotonicity (never more
                        // passive than the resting ticket) is enforced centrally below.
                        (EquityHedgeMode.MicroPrice, _) => EquityHedgeMicroPriceLimit(equity, direction),

                        (EquityHedgeMode.FillRace, _) => EquityHedgeFillRaceLimit(equity, direction, ticket),

                        _ => MidPrice(equity.Symbol)  // During Simulation, above is good. During real trading, high-delta options appear to be typically filled just before a small jump in the opposite direction. Bad.
                    };
                    break;
                default:
                    return 0;
            }
            return ApplyEquityHedgePriceFloor(equity, direction, quantity, ticket, price);
        }

        /// <summary>
        /// Limit price for the micro-price hedge: anchors on the current micro price, clamped inside
        /// the quote. <paramref name="ticket"/> ratchet lives in <see cref="ApplyEquityHedgePriceFloor"/>.
        /// </summary>
        private decimal EquityHedgeMicroPriceLimit(Equity equity, OrderDirection direction)
        {
            decimal micro = MicroPrice(equity.Symbol);
            return direction == OrderDirection.Buy
                ? Math.Min(micro, equity.AskPrice)
                : Math.Max(micro, equity.BidPrice);
        }

        /// <summary>
        /// Make a resting equity hedge limit order monotone: it may only stay or become more
        /// aggressive. The order's spread fraction (0 = own touch, 0.5 = mid, 1 = crossing the far
        /// touch) is a per-ticket high-water mark, so when the quote moves away the order is
        /// re-priced to at least the best fraction it ever achieved. The resting price is also an
        /// absolute floor (buy) / ceiling (sell). This is applied to every pricing mode so neither
        /// MicroPrice nor FillRace (nor Mid/Passive) can hand back a more passive level or leave a
        /// stale price outside the spread. <paramref name="ticket"/> is null on first submission.
        /// </summary>
        private decimal ApplyEquityHedgePriceFloor(Equity equity, OrderDirection direction,
                                                   decimal quantity, OrderTicket? ticket, decimal price)
        {
            decimal tick = TickSize(equity.Symbol);
            if (tick > 0)
            {
                price = RoundTick(price, tick, ceil: direction == OrderDirection.Buy);
            }
            if (ticket == null) return price;

            bool sameSide = ticket.Quantity == 0 || Math.Sign(quantity) == Math.Sign(ticket.Quantity);
            if (!sameSide)
            {
                // Direction flip: the old side's floor does not apply; start fresh.
                _hedgeBestSpreadFraction.Remove(ticket.OrderId);
                RememberHedgeSpreadFraction(ticket, equity, direction, price);
                return price;
            }

            decimal resting = ticket.Get(OrderField.LimitPrice);
            if (resting > 0)
            {
                price = RatchetAggressive(price, resting, direction);
            }

            if (equity.BidPrice > 0 && equity.AskPrice > equity.BidPrice)
            {
                decimal fraction = SpreadFraction(equity.BidPrice, equity.AskPrice, direction, price);
                if (_hedgeBestSpreadFraction.TryGetValue(ticket.OrderId, out decimal best))
                {
                    fraction = Math.Max(fraction, best);
                }
                _hedgeBestSpreadFraction[ticket.OrderId] = fraction;
                decimal floorPrice = SpreadFractionPrice(equity.BidPrice, equity.AskPrice, direction, fraction, tick);
                price = direction == OrderDirection.Buy
                    ? Math.Max(price, floorPrice)
                    : Math.Min(price, floorPrice);
                price = direction == OrderDirection.Buy
                    ? Math.Min(price, equity.AskPrice)
                    : Math.Max(price, equity.BidPrice);
            }
            return price;
        }

        /// <summary>Record the initial spread fraction of a new hedge ticket.</summary>
        private void RememberHedgeSpreadFraction(OrderTicket ticket, Equity equity,
                                                 OrderDirection direction, decimal price)
        {
            if (ticket == null || equity == null) return;
            if (equity.BidPrice <= 0 || equity.AskPrice <= equity.BidPrice) return;
            _hedgeBestSpreadFraction[ticket.OrderId] =
                SpreadFraction(equity.BidPrice, equity.AskPrice, direction, price);
        }

        /// <summary>Spread fraction: 0 = own touch (bid buy / ask sell), 0.5 = mid, 1 = far touch.</summary>
        private static decimal SpreadFraction(decimal bid, decimal ask, OrderDirection direction, decimal price)
        {
            decimal spread = ask - bid;
            if (spread <= 0) return 0m;
            decimal fraction = direction == OrderDirection.Buy ? (price - bid) / spread : (ask - price) / spread;
            return Math.Min(Math.Max(fraction, 0m), 1m);
        }

        /// <summary>Price at a spread fraction, rounded to the aggressive side and clamped to the quote.</summary>
        private static decimal SpreadFractionPrice(decimal bid, decimal ask, OrderDirection direction,
                                                   decimal fraction, decimal tick)
        {
            decimal spread = ask - bid;
            decimal raw = direction == OrderDirection.Buy
                ? bid + fraction * spread
                : ask - fraction * spread;
            decimal price = tick > 0 ? RoundTick(raw, tick, ceil: direction == OrderDirection.Buy) : raw;
            return direction == OrderDirection.Buy ? Math.Min(price, ask) : Math.Max(price, bid);
        }

        private IEnumerable<TradeBar> GetHistoryWrap(Symbol symbol, int periods, Resolution resolution
            //, bool? fillForward = null, bool? extendedMarketHours = null, DataMappingMode? dataMappingMode = null, DataNormalizationMode? dataNormalizationMode = null, int? contractDepthOffset = null
            )
        {
            return History<TradeBar>(symbol, periods, resolution);
            //fillForward, extendedMarketHours, dataMappingMode, dataNormalizationMode, contractDepthOffset
        }

        private decimal GetTickSize(Symbol symbol)
        {
            //Log($"GetTickSize called {symbol}");
            var sec = Securities[symbol];
            return sec.SymbolProperties.MinimumPriceVariation;
        }
    }
}
