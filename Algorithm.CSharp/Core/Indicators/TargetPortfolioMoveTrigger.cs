using System;
using QuantConnect.Indicators;
using QuantConnect.Securities.Equity;

namespace QuantConnect.Algorithm.CSharp.Core.Indicators
{
    /// <summary>
    /// Spot-move trigger for the theta target-portfolio recalibration jump
    /// (UnderlyingMovedX2RequestTargetPortfolio). Deliberately separate from UnderlyingMovedX:
    /// <list type="bullet">
    /// <item>the anchor is the spot price the last TargetPortfolio was requested at (set from
    /// OnResponseTargetPortfolios via <see cref="SetAnchor"/>), not the price of the bar that
    /// triggered; the anchor starts null and a trigger never moves it;</item>
    /// <item>it fires once per anchor, re-armed only when a response sets a new anchor;</item>
    /// <item>it is fed the 1-second quote-bar mid rather than the trade-bar close, so a lone
    /// extreme trade print cannot fire it.</item>
    /// </list>
    /// </summary>
    public class TargetPortfolioMoveTrigger : IndicatorBase<IndicatorDataPoint>, IIndicatorWarmUpPeriodProvider
    {
        public delegate void TargetPortfolioMoveEventHandler(object sender, Symbol symbol);
        public event TargetPortfolioMoveEventHandler TargetPortfolioMoveEvent;

        public Symbol Symbol { get; }
        public Equity Equity { get; }
        public decimal ReferencePrice { get; private set; }
        public decimal ChangeToAlert { get; }

        public int WarmUpPeriod => 0;
        public override bool IsReady => true;

        private bool _firedSinceAnchor;
        private readonly object _anchorLock = new();

        public TargetPortfolioMoveTrigger(Equity equity, decimal changeToAlert = 0.03m) : base($"TargetPortfolioMoveTrigger {equity.Symbol}")
        {
            Symbol = equity.Symbol;
            Equity = equity;
            ChangeToAlert = changeToAlert;
        }

        /// <summary>
        /// Sets the anchor to <paramref name="price"/> (the spot the TargetPortfolio was requested
        /// at) and re-arms the trigger. Safe to call from the MQ response thread while ticks are
        /// evaluating the indicator.
        /// </summary>
        public void SetAnchor(decimal price)
        {
            lock (_anchorLock)
            {
                ReferencePrice = price;
                _firedSinceAnchor = false;
            }
        }

        protected override decimal ComputeNextValue(IndicatorDataPoint input)
        {
            if (input.Value == 0) return 0;

            bool fire = false;
            decimal r;
            lock (_anchorLock)
            {
                // Anchor is null until the first TargetPortfolio response lands.
                if (ReferencePrice == 0) return 0;
                r = input.Value / ReferencePrice;
                if (Math.Abs(r - 1) > ChangeToAlert && !_firedSinceAnchor)
                {
                    _firedSinceAnchor = true;
                    fire = true;
                }
            }

            if (fire)
            {
                TargetPortfolioMoveEvent?.Invoke(this, Symbol);
            }
            return r;
        }
    }
}
