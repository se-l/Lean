using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Securities.Option;

namespace QuantConnect.Algorithm.CSharp.Earnings
{
    /// <summary>
    /// Utility for the post-earnings THETA carry book.
    ///
    /// The base <see cref="UtilityOrderEarnings"/> encodes vega-capture semantics: it sells longs after
    /// the release, refuses to buy back anything with fewer than MinDteClosePosition days (default 7)
    /// and only relaxes that for deep-ITM sells. A theta book trades INSIDE that window by
    /// construction - a 4-day condor leg is normal - so every buy came back as UtilNo and nothing
    /// traded (AMAT NoHoldings 2026-08-17: target +3, UtilityTargetHoldings=-2000, utility -2024).
    ///
    /// Here the target book IS the instruction: trade toward it, in either direction, at any tenor.
    /// Only "no target" and "away from target" veto. Everything else (gamma, capital, transaction
    /// costs, equity position) is inherited unchanged, so the ranking is still the earnings ranking
    /// and can be specialised later.
    /// </summary>
    public class UtilityOrderTheta : UtilityOrderEarnings
    {
        public UtilityOrderTheta(Foundations algo, Option option, decimal quantity, decimal? price = null)
            : base(algo, option, quantity, price)
        {
        }

        public override double UtilityTargetHoldings
        {
            get
            {
                if (_utilityTargetHoldings.HasValue)
                {
                    return _utilityTargetHoldings.Value;
                }

                decimal orderQuantity = _algo.QuantityToTargetHolding(Symbol);
                _utilityTargetHoldings = orderQuantity == 0 || Quantity * orderQuantity < 0 ? UtilNo : 200;
                return _utilityTargetHoldings.Value;
            }
        }
    }
}
