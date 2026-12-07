using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Orders;
using QuantConnect.Securities.Option;
using System;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    class PresumedFillMetrics
    {
        public OrderDirection Direction { get; set; }
        public double IV { get; set; }
        public decimal PresumedFillPrice { get; set; }
        public decimal DiscountedPrice { get; set; }
        public decimal Discount { get; set; }

        public PresumedFillMetrics(QuoteRequest<Option> qr, Foundations algo)
        {
            Direction = qr.OrderDirection;
            IV = algo.PresumedFillIV[qr.Option];
            OptionContractWrap ocw = OptionContractWrap.E(algo, qr.Option, algo.Time.Date);
            // Decimal throws OverflowException on NaN/Inf/huge doubles. This ctor runs on the ORDER EVENT
            // path (via PriceModelPresumedFill), where an exception ends the run; "no presumed price" is
            // handled by the caller, so fall back to the quote itself.
            decimal presumed = Statics.SafeDecimal(ocw.NPV(IV, algo.MidPrice(qr.Underlying)));
            PresumedFillPrice = presumed > 0 ? presumed : (qr.Option.BidPrice + qr.Option.AskPrice) / 2m;
            Discount = 0; // Math.Abs((decimal)qr.UtilityOrder.Utility / qr.Quantity) / (4*100);  too untested
            DiscountedPrice = qr.OrderDirection switch
            {
                OrderDirection.Buy => PresumedFillPrice + Discount,
                OrderDirection.Sell => PresumedFillPrice - Discount,
                _ => throw new ArgumentException($"Unknown order direction {qr.OrderDirection}")
            };
            
        }
    }
}
