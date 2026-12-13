using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Securities;
using QuantConnect.Securities.Interfaces;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Equity tick filter: accept a quote tick only when its bid or ask differs from the last
    /// accepted one. Trade ticks always pass — the 1-second trade-bar consolidators behind the
    /// UnderlyingMovedX indicators are fed from them, and they carry no BBO.
    ///
    /// Installed per security (<see cref="Security.SetDataFilter"/>), so the previous BBO is a
    /// plain field: one instance sees exactly one subscription's stream.
    /// </summary>
    public class EquityQuoteChangeFilter : ISecurityDataFilter
    {
        private decimal _bid;
        private decimal _ask;
        private bool _hasQuote;

        public bool Filter(Security asset, BaseData data)
        {
            if (data is not Tick tick)
            {
                return true;
            }

            if (tick.TickType != TickType.Quote)
            {
                return true;
            }

            if (tick.BidPrice <= 0 || tick.AskPrice <= 0)
            {
                return false;
            }

            if (_hasQuote && tick.BidPrice == _bid && tick.AskPrice == _ask)
            {
                return false;
            }

            _bid = tick.BidPrice;
            _ask = tick.AskPrice;
            _hasQuote = true;
            return true;
        }
    }
}
