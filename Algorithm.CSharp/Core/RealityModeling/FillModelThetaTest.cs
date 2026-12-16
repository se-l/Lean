using System;
using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Orders;
using QuantConnect.Orders.Fees;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.CSharp.Core.RealityModeling
{
    /// <summary>
    /// Fixed-price, delayed-fill model for strategy studies (portfolio rolls, theta capture). base immediate fill first, then one
    /// probabilistic fill — with the two expensive parts replaced:
    ///
    /// Price: a buy fills at <c>bid + fBuy·spread</c>, a sell at <c>bid + fSell·spread</c>, clamped to the
    /// resting limit. No vega, so a fill check costs no pricer round trip.
    ///
    /// Probability: <c>pFill = 1 - exp(-crossed^exp / τ)</c> per quote, where <c>crossed</c> is the
    /// fraction of the spread the limit has crossed (the same gate FillModelVega applies: &gt; 0.5, i.e.
    /// the order must be past mid to compete). With τ = 30 s and exp = 1 an order resting past mid fills
    /// after ~30-50 quotes on average and never instantly — the placement rules above sit at crossed
    /// 0.6, so the base model's "market crossed my limit" branch cannot trigger.
    ///
    /// The draw is seeded from (order id, quote time): the sequence is delayed and random, but a rerun
    /// reproduces it exactly, which is what makes two roll policies comparable.
    /// </summary>
    public class FillModelThetaTest : FillModelMine
    {
        private readonly double _buyFraction;
        private readonly double _sellFraction;
        private readonly double _delaySeconds;
        private readonly double _spreadExponent;

        public FillModelThetaTest(double buyFraction, double sellFraction, double delaySeconds, double spreadExponent = 1.0)
        {
            _buyFraction = buyFraction;
            _sellFraction = sellFraction;
            _delaySeconds = Math.Max(0.001, delaySeconds);
            _spreadExponent = Math.Max(0d, spreadExponent);
        }

        public static FillModelThetaTest FromConfig(Foundations algo) =>
            new(algo.Cfg.TestPlacementBuySpreadFraction, algo.Cfg.TestPlacementSellSpreadFraction,
                algo.Cfg.FillDelaySeconds, algo.Cfg.FillSpreadExponent);

        protected override OrderEvent InternalLimitFill(Security asset, Order order, decimal limitPrice, decimal quantity)
        {
            // Same two-stage shape as FillModelVega: the base model keeps the immediate fill for an order
            // the market actually crosses, and everything below is the extra probabilistic fill. What is
            // dropped is the vega lookup — a pricer round trip per fill check — which is the whole point
            // of this model. What is kept is the spread-crossed gate, so a resting order that has not
            // reached the mid is never filled.
            OrderEvent fill = base.InternalLimitFill(asset, order, limitPrice, quantity);
            if (fill.Status == OrderStatus.Filled)
            {
                // Test mode fills at mid: apply it here as well. A marketable order takes this branch
                // and returns before the probabilistic pricing below, which is why setting the mid
                // price further down left marketable fills (every target rebalance) untouched.
                decimal midNow = (asset.BidPrice + asset.AskPrice) / 2m;
                if (midNow > 0) fill.FillPrice = midNow;
                return fill;
            }

            decimal bid = asset.BidPrice;
            decimal ask = asset.AskPrice;
            decimal spread = ask - bid;
            if (bid <= 0 || spread <= 0)
            {
                return fill;
            }

            double rawCrossed = (double)(order.Direction == OrderDirection.Buy
                ? (limitPrice - bid) / spread
                : (ask - limitPrice) / spread);
            double crossed = Math.Clamp(rawCrossed, 0d, 1d);
            if (crossed < 0.5)
            {
                return fill;
            }

            // Fixed price rule: buys at bid + fBuy·spread, sells at bid + fSell·spread, never outside
            // the resting limit. Deterministic, so a roll study is not reading fill-model noise.
            double fraction = order.Direction == OrderDirection.Buy ? _buyFraction : _sellFraction;
            decimal price = bid + (decimal)fraction * spread;
            price = order.Direction == OrderDirection.Buy ? Math.Min(price, limitPrice) : Math.Max(price, limitPrice);
            decimal tickSize = asset.SymbolProperties?.MinimumPriceVariation ?? 0.01m;
            if (tickSize > 0)
            {
                price = Statics.RoundTick(price, tickSize);
            }

            // Memoryless hazard per quote: with crossed = 1 and τ = 30 the chance is 3.3% per quote,
            // i.e. a mean wait of ~30 seconds, and a faster fill the deeper the order is in the spread.
            double lambda = Math.Pow(crossed, _spreadExponent) / _delaySeconds;
            double pFill = 1d - Math.Exp(-lambda);
            // Stable seed (NOT HashCode.Combine, whose seed is randomized per process in .NET).
            // Same order id + quote time must reproduce the same draw across reruns.
            unchecked
            {
                uint h = (uint)order.Id * 2654435761u;
                long ticks = fill.UtcTime.Ticks;
                h ^= (uint)(ticks & 0xFFFFFFFFL) * 2246822519u;
                h ^= (uint)(ticks >> 32) * 3266489917u;
                var random = new Random((int)h);
                if (random.NextDouble() < pFill)
                {
                    fill.Status = OrderStatus.Filled;
                    fill.FillPrice = (bid + ask) / 2;//price;  // enforce mid
                    fill.FillQuantity = quantity;
                }
            }

            return fill;
        }
    }
}
