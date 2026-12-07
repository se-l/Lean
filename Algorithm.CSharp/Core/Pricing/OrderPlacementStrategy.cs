using System;
using QuantConnect.Orders;
using QuantConnect.Securities.Option;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// How a limit price is chosen for an option order.
    ///
    /// Forked once, at the top of <c>GetQuote</c>, so the whole placement pipeline — which pricing
    /// strategy runs, whether the sweep walks the price, whether the buffer widens it, whether an IV is
    /// solved for the quote — is a single replaceable decision rather than a set of flags scattered
    /// through the pricer. A study that does not need those mechanics can drop them entirely instead of
    /// paying for them and then ignoring the result.
    /// </summary>
    public interface IOrderPlacementStrategy
    {
        /// <summary>Name used in the config and in the one-line log at selection time.</summary>
        string Name { get; }

        /// <summary>Limit price in option price units, before tick rounding. 0 means "do not quote".</summary>
        decimal Price(QuoteRequest<Option> qr);

        /// <summary>IV recorded on the quote. NaN/0 when the strategy does not need one solved.</summary>
        double Iv(QuoteRequest<Option> qr, decimal priceRounded);
    }

    /// <summary>
    /// Production placement: the per-regime pricing strategy (surface model + sweep + buffer) and the
    /// IV inversion that attribution and the logs expect.
    /// </summary>
    public sealed class SweepOrderPlacement : IOrderPlacementStrategy
    {
        private readonly Foundations _algo;

        public SweepOrderPlacement(Foundations algo)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
        }

        public string Name => "sweep";

        public decimal Price(QuoteRequest<Option> qr) => _algo.PriceViaPricingStrategy(qr);

        public double Iv(QuoteRequest<Option> qr, decimal priceRounded) => _algo.QuoteIv(qr, priceRounded);
    }

    /// <summary>
    /// Fixed-fraction-of-spread placement for fast studies: a buy rests at <c>bid + fBuy·spread</c> and a
    /// sell at <c>bid + fSell·spread</c>. No surface, no sweep, no buffer, and no IV inversion — the quote
    /// costs one arithmetic expression instead of an FD solve, and fills are produced by
    /// <c>FillModelThetaTest</c> at the same price.
    ///
    /// It is intentionally not a fill model: placement decides WHERE the order rests, the fill model
    /// decides WHEN it trades. Keeping them separate is what lets a study vary one without the other.
    /// </summary>
    public sealed class TestSpreadOrderPlacement : IOrderPlacementStrategy
    {
        private readonly double _buyFraction;
        private readonly double _sellFraction;

        public TestSpreadOrderPlacement(double buyFraction, double sellFraction)
        {
            _buyFraction = buyFraction;
            _sellFraction = sellFraction;
        }

        public string Name => "test";

        public decimal Price(QuoteRequest<Option> qr)
        {
            decimal bid = qr.Option.BidPrice;
            decimal ask = qr.Option.AskPrice;
            decimal spread = ask - bid;

            // No two-sided quote means no reference price. 0 is the "do not quote" answer the callers
            // already understand; inventing a price here would silently trade on a stale touch.
            if (bid <= 0 || spread <= 0) return 0m;

            double fraction = qr.OrderDirection == OrderDirection.Buy ? _buyFraction : _sellFraction;
            decimal price = bid + (decimal)fraction * spread;
            return Math.Min(Math.Max(price, bid), ask);
        }

        /// <summary>No inversion: nothing in the study consumes a quote IV, and each one costs ~10 ms.</summary>
        public double Iv(QuoteRequest<Option> qr, decimal priceRounded) => 0d;
    }
}
