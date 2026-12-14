using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Util;
using System;
using System.Collections.Generic;
using System.Linq;
using static QuantConnect.Algorithm.CSharp.Core.Statics;


namespace QuantConnect.Algorithm.CSharp.Core
{
    public partial class Foundations : QCAlgorithm
    {
        public event EventHandler<MarketRegimesChangeEventArgs> MarketRegimesChangeEventHandler;
        public event EventHandler<NewBidAskEventArgs> NewBidAskEventHandler;
        public event EventHandler<RiskLimitExceededEventArgs> RiskLimitExceededEventHandler;
        public event EventHandler<TradeEventArgs> TradeEventHandler;
        public void Publish(NewBidAskEventArgs e) => NewBidAskEventHandler?.Invoke(this, e);
        public void Publish(RiskLimitExceededEventArgs e) => RiskLimitExceededEventHandler?.Invoke(this, e);
        public void Publish(TradeEventArgs e) => TradeEventHandler?.Invoke(this, e);
        public void OnNewBidAskEventUpdateLimitPrices(object? sender, NewBidAskEventArgs newBidAsk)
        {
            if (newBidAsk.Symbol.SecurityType == SecurityType.Option)
            {
                UpdateLimitPrice(newBidAsk.Symbol);
            }
            else if (newBidAsk.Symbol.SecurityType == SecurityType.Equity)
            {
                // Tick equity: hedge pricing only. Option repricing stays on the option quote bars
                // (second); repricing the chain on every equity tick would be O(chain) per tick.
                if (Securities[newBidAsk.Symbol].Resolution == Resolution.Tick)
                {
                    UpdateLimitPrice(newBidAsk.Symbol);
                    return;
                }
                var scopedTickets = orderTickets.Keys.ToList().Where(k => k.SecurityType == SecurityType.Option && k.Underlying == newBidAsk.Symbol && orderTickets[k].Count > 0).ToHashSet();  // ToHashSet(): ToList, avoid concurrent modification error
                scopedTickets.Add(newBidAsk.Symbol);
                scopedTickets.DoForEach(UpdateLimitPrice);
            }
        }
        public void OnNewBidAskEventCheckRiskLimits(object? sender, NewBidAskEventArgs newBidAsk)
        {
            if (newBidAsk.Symbol.SecurityType != SecurityType.Equity) return;
            // Only the tick path: second-resolution equities are checked by the UnderlyingMovedX
            // threshold, as before.
            if (Securities[newBidAsk.Symbol].Resolution != Resolution.Tick) return;
            PfRisk.CheckHandleDeltaRiskExceedingBand(newBidAsk.Symbol);
        }
        public void OnMarketRegimesChange(object? sender, MarketRegimesChangeEventArgs e)
        {
            Log($"{Time} SetActiveRegimes: Switched to {string.Join(", ", e?.MarketRegimes ?? new HashSet<MarketRegime> ())}");
            if (e.MarketRegimes.Contains(MarketRegime.PreEarningsReleaseBeforeMarketClose))
            {
                ClearTargetHoldings(e.Symbol);
                ClearTargetPortfolios(e.Symbol);
                CancelOrdersNotAlignedWithTargetPortfolio();
            }
        }

        public void OnRiskLimitExceededEventHedge(object? sender, RiskLimitExceededEventArgs e)
        {
            if (GammaScalpers[Underlying(e.Symbol)].IsScalping)
            {
                return;
            }
            switch (e.LimitType)
            {
                case RiskLimitType.Delta:
                    HedgeOptionWithUnderlying(e.Symbol);
                    break;
            }
        }
    }
}
