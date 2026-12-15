using QuantConnect.Orders.Fills;
using QuantConnect.Orders;
using System;
using QuantConnect.Logging;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;
using QuantConnect.Securities.Option;
using QuantConnect.Data.Market;
using System.Collections.Generic;

namespace QuantConnect.Algorithm.CSharp.Core.RealityModeling
{
    public class FillModelMine : ImmediateFillModel
    {
        public FillModelMine() { }

        /// <summary>
        /// A market order must never fill at a non-positive price.
        ///
        /// The expiry path queues a market order and THEN clears the security cache:
        /// Foundations.ApplyToPosition -> RemoveSecurity -> Liquidate() (tag "Liquidated") ->
        /// security.Cache.Reset(). The order is processed after the reset, so asset.Price (and
        /// GetPrices' fallback) is 0 and the base ImmediateFillModel fills it at 0. Closing a SHORT
        /// deep-ITM option at 0 books its entire value as PnL — CRWD 2026-06-12 booked +52,945 on
        /// 3x 865-strike puts (worth 176.5), and the 16 zero-price fills that session account for
        /// the whole +69k of the run's PnLClose. A limit order is safe here (its price is the
        /// limit); only market orders hit this.
        ///
        /// An option at or past its expiry settles at intrinsic value — 0 for an OTM, which is the
        /// correct settlement, not an invented price. Anything else with no price is left unfilled
        /// rather than filled at a price we made up.
        /// </summary>
        public override OrderEvent MarketFill(Security asset, MarketOrder order)
        {
            OrderEvent fill = base.MarketFill(asset, order);
            if (fill.Status != OrderStatus.Filled || fill.FillPrice > 0) return fill;

            decimal settlement = ExpirySettlementPrice(asset);
            if (settlement < 0)
            {
                Log.Trace($"{asset.LocalTime} FillModelMine.MarketFill: no price for {order.Direction} " +
                    $"{order.Quantity} {asset.Symbol} (Price={asset.Price}); not filled rather than filled at 0.");
                fill.Status = OrderStatus.None;
                fill.FillQuantity = 0;
                return fill;
            }

            Log.Trace($"{asset.LocalTime} FillModelMine.MarketFill: {asset.Symbol} has no price " +
                $"(cache reset on expiry), settling {order.Direction} {order.Quantity} at intrinsic " +
                $"{settlement} instead of 0.");
            fill.FillPrice = settlement;
            return fill;
        }

        /// <summary>
        /// Intrinsic settlement value of an option at or past its expiry, or -1 when the asset is
        /// not an expiring option and the caller must not invent a price.
        /// </summary>
        private static decimal ExpirySettlementPrice(Security asset)
        {
            if (!(asset is Option option)) return -1;
            if (option.Symbol.ID.Date.Date > option.LocalTime.Date) return -1;

            decimal underlying = option.Underlying.Price;
            if (underlying <= 0) return -1;

            return option.GetIntrinsicValue(underlying);
        }

        public override OrderEvent LimitFill(Security asset, LimitOrder order)
        {
            return InternalLimitFill(asset, order, order.LimitPrice, order.Quantity);
        }

        /// <summary>
        /// Default limit order fill model in the base security class.
        /// </summary>
        protected virtual OrderEvent InternalLimitFill(Security asset, Order order, decimal limitPrice, decimal quantity)
        {
            //Initialise;
            var utcTime = asset.LocalTime.ConvertToUtc(asset.Exchange.TimeZone);
            //bool aggressive = order.Time == utcTime;
            var fill = new OrderEvent(order, utcTime, OrderFee.Zero);

            //If its cancelled don't need anymore checks:
            if (order.Status == OrderStatus.Canceled) return fill;
            //if (order.Status == OrderStatus.UpdateSubmitted && order.CreatedTime == fill.UtcTime) return fill;  // Assume we dont hit the market directly. Significant speed up.

            // make sure the exchange is open before filling -- allow pre/post market fills to occur
            //if (!IsExchangeOpen(asset))
            //{
            //    return fill;
            //}
            //Get the range of prices in the last bar:
            var orderDirection = order.Direction;
            // Not anymore interested in profiting from trades crossing the spread. Useful for Equity, unrealistic for options.
            var prices = GetPrices(asset, orderDirection);
            var pricesEndTime = prices.EndTime.ConvertToUtc(asset.Exchange.TimeZone);

            // do not fill on stale data
            if (pricesEndTime <= order.Time)
            {
                if (asset.Type == SecurityType.Equity)
                {
                    LogEquityLimitNoFill(asset, order, limitPrice, "stale",
                        $"pricesEndUtc={pricesEndTime:O} pricesEnd={prices.EndTime:O}");
                }
                return fill;
            }

            // ── equities: reaching the mid is a fill ─────────────────────────────
            // The equity hedge is a marketable limit; waiting for the touch meant the order was
            // re-priced every couple of seconds ("Price not good 493.19 -> 493.20 -> 493.35 ...")
            // while the 222-share hedge sat unfilled, and every update is latency and noise with no
            // economic content. A limit at or through mid fills at mid, immediately.
            if (asset.Type == SecurityType.Equity)
            {
                decimal mid = (asset.BidPrice + asset.AskPrice) / 2m;
                bool crossed = orderDirection == OrderDirection.Buy ? limitPrice >= mid
                                                                    : limitPrice <= mid;
                if (mid > 0 && crossed)
                {
                    fill.Status = OrderStatus.Filled;
                    fill.FillPrice = mid;
                    fill.FillQuantity = quantity;
                    return fill;
                }
                LogEquityLimitNoFill(asset, order, limitPrice, mid <= 0 ? "no-mid" : "not-crossed",
                    $"crossed={crossed}");
            }

            //-> Valid Live/Model Order:
            switch (orderDirection)
            {
                case OrderDirection.Buy:

                    if (
                        // prices.Low <= limitPrice || //Dont trigger on backtest trades anymore. 
                        (asset.AskPrice <= limitPrice)
                        )
                    {
                        //Set order fill:
                        fill.Status = OrderStatus.Filled;
                        // fill at the worse price this bar or the limit price, this allows far out of the money limits
                        // to be executed properly
                        //fill.FillPrice = Math.Min(prices.High, limitPrice);
                        // Fill at the TOUCH, never worse: a buy limit at or through the ask executes at
                        // the ask, not at its own limit. Filling at limitPrice paid 2.16 against an ask of
                        // 2.11 (Delta2Mid -0.25) — beyond NBBO, and a systematic P&L leak on every rebalance.
                        fill.FillPrice = asset.AskPrice > 0 ? asset.AskPrice : limitPrice;
                        // assume the order completely filled
                        fill.FillQuantity = quantity;
                    }
                    break;
                case OrderDirection.Sell:

                    if (
                        // prices.High > limitPrice || //Dont trigger on backtest trades anymore. 
                        // (prices.High == limitPrice && asset.AskPrice > limitPrice) ||  // better: if AskPrice was lowered after my limitPrice, I should be filled, first in order book.
                        (asset.BidPrice >= limitPrice)
                        )
                    {
                        fill.Status = OrderStatus.Filled;
                        // fill at the worse price this bar or the limit price, this allows far out of the money limits
                        // to be executed properly
                        //fill.FillPrice = Math.Max(prices.Low, limitPrice);
                        // Symmetric: a sell limit at or through the bid executes at the bid.
                        fill.FillPrice = asset.BidPrice > 0 ? asset.BidPrice : limitPrice;
                        // assume the order completely filled
                        fill.FillQuantity = quantity;
                    }
                    break;
            }

            return fill;
        }


        private readonly Dictionary<int, (string Key, DateTime At)> _equityLimitNoFillLog = new();

        /// <summary>
        /// Throttled explanation for an equity limit order that did not fill: one TRACE line when the
        /// reason, limit price or order status changes, and at most one per minute otherwise. Makes a
        /// stuck hedge diagnosable without logging every tick.
        /// </summary>
        private void LogEquityLimitNoFill(Security asset, Order order, decimal limitPrice, string reason, string detail)
        {
            var now = asset.LocalTime;
            string key = $"{reason}|limit={limitPrice}|status={order.Status}";
            if (_equityLimitNoFillLog.TryGetValue(order.Id, out var last)
                && last.Key == key && now - last.At < TimeSpan.FromSeconds(60))
            {
                return;
            }
            _equityLimitNoFillLog[order.Id] = (key, now);
            var lastData = asset.Cache.GetData();
            Log.Trace($"{now} FillModelMine.InternalLimitFill equity no-fill: order={order.Id} reason={reason} " +
                $"limit={limitPrice} dir={order.Direction} bid={asset.BidPrice} ask={asset.AskPrice} mid={(asset.BidPrice + asset.AskPrice) / 2m} " +
                $"orderTime={order.Time:O} lastData={lastData?.GetType().Name}@{lastData?.EndTime:O} {detail}");
        }

        protected override Prices GetPrices(Security asset, OrderDirection direction)
        {
            var low = asset.Low;
            var high = asset.High;
            var open = asset.Open;
            var close = asset.Close;
            var current = asset.Price;
            var endTime = asset.Cache.GetData()?.EndTime ?? DateTime.MinValue;

            if (direction == OrderDirection.Hold)
            {
                return new Prices(endTime, current, open, high, low, close);
            }

            // Only fill with data types we are subscribed to
            //var subscriptionTypes = GetSubscribedTypes(asset);
            // Tick equity (hedge path): the cache still holds the seeded/backfilled TradeBar, and with
            // only QuoteBar/TradeBar listed here GetPrices returned that stale bar's EndTime. The stale
            // gate in InternalLimitFill (pricesEndTime <= order.Time) then rejected every equity limit
            // order as stale and no hedge ever filled. Prefer the live tick stream when on Tick.
            HashSet<Type> subscriptionTypes = asset.Type switch
            {
                SecurityType.Equity when asset.Resolution == Resolution.Tick => new() { typeof(Tick) },
                SecurityType.Option => new() { typeof(QuoteBar), typeof(TradeBar) },
                SecurityType.Equity => new() { typeof(QuoteBar), typeof(TradeBar) },
            };

            // Tick
            var tick = asset.Cache.GetData<Tick>();
            if (tick != null && subscriptionTypes.Contains(typeof(Tick)))
            {
                var price = direction == OrderDirection.Sell ? tick.BidPrice : tick.AskPrice;
                if (price != 0m)
                {
                    return new Prices(tick.EndTime, price, 0, 0, 0, 0);
                }

                // If the ask/bid spreads are not available for ticks, try the price
                price = tick.Price;
                if (price != 0m)
                {
                    return new Prices(tick.EndTime, price, 0, 0, 0, 0);
                }
            }

            // Quote
            var quoteBar = asset.Cache.GetData<QuoteBar>();
            var tradeBar = asset.Cache.GetData<TradeBar>();

            if (tradeBar != null && quoteBar != null && tradeBar.EndTime == quoteBar.EndTime && subscriptionTypes.Contains(typeof(TradeBar)) && subscriptionTypes.Contains(typeof(QuoteBar)))
            {
                var bar = direction == OrderDirection.Sell ? quoteBar.Bid : quoteBar.Ask;
                if (bar != null)
                {
                    open = bar.Open;
                    high = Math.Max(bar.High, tradeBar.High);  // no mention whether it's a sell or buy trade. Needs better logic.
                    low = Math.Min(bar.Low, tradeBar.Low);
                    close = bar.Close;
                }
            }

            else if (quoteBar != null && subscriptionTypes.Contains(typeof(QuoteBar)))
            {
                var bar = direction == OrderDirection.Sell ? quoteBar.Bid : quoteBar.Ask;
                if (bar != null)
                {
                    return new Prices(quoteBar.EndTime, bar);
                }
            }

            // Trade
            else if (tradeBar != null && subscriptionTypes.Contains(typeof(TradeBar)))
            {
                return new Prices(tradeBar);  // getting trade ticks that are better fills than quote bar. unrealistically good fills.
            }

            return new Prices(endTime, current, open, high, low, close);
        }
    }
}
