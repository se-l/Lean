using System;
using System.Collections.Generic;
using QuantConnect.Securities;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    /// <summary>
    /// Fill-latency analytics for the observation spine: how long a hedged decision takes to hedge
    /// (the option fill → equity fill lag, and how far spot moved in between), and the adverse
    /// markout ("sniped") on option fills.
    ///
    /// Cost: one small record per option fill and two doubles per hedge fill — no quote history,
    /// no timers, no allocations on the book path. Safe to keep on in live trading as well.
    /// </summary>
    public sealed class LatencyTracker
    {
        private sealed class OptionFill
        {
            public Symbol Symbol;
            public DateTime Time;
            public double Spot;
            public double Side;      // +1 buy, -1 sell
            public double Qty;
            public double FillPrice;
            public double Mult;
        }

        private readonly List<OptionFill> _optionFills = new();
        // Keyed by the underlying TICKER, not the option Symbol: OnHedgeFill is called with the
        // underlying (equity) symbol while option fills arrive as option symbols, so a Symbol-keyed
        // dictionary never matched and latency_hedge_usd/ms were structurally zero.
        private readonly Dictionary<string, OptionFill> _lastOptionFill = new();
        private double _hedgeMsSum;
        private int _hedgeCount;
        private double _hedgeLagUsd;

        /// <summary>Record an option fill — the anchor the hedge lag is measured from.</summary>
        public void OnOptionFill(Symbol symbol, DateTime time, double side, double qty,
                                 double fillPrice, double spot, double mult)
        {
            var rec = new OptionFill
            {
                Symbol = symbol, Time = time, Spot = spot, Side = side,
                Qty = qty, FillPrice = fillPrice, Mult = mult,
            };
            _optionFills.Add(rec);
            _lastOptionFill[UnderlyingKey(symbol)] = rec;
        }

        /// <summary>Record an equity (hedge) fill against the most recent option fill of the underlying.</summary>
        public void OnHedgeFill(Symbol underlying, DateTime time, double qty, double spot)
        {
            if (!_lastOptionFill.TryGetValue(UnderlyingKey(underlying), out OptionFill anchor)) return;
            double ms = Math.Max(0.0, (time - anchor.Time).TotalMilliseconds);
            _hedgeMsSum += ms;
            _hedgeCount++;
            // Hedging at `spot` instead of the option fill's spot: qty × Δspot.
            _hedgeLagUsd += qty * (spot - anchor.Spot);
        }

        /// <summary>The underlying ticker shared by an option symbol and its equity hedge symbol.</summary>
        private static string UnderlyingKey(Symbol symbol)
        {
            try
            {
                if (symbol.SecurityType == SecurityType.Option && symbol.Underlying != null)
                {
                    return symbol.Underlying.ID.Symbol;
                }
                return symbol.ID.Symbol;
            }
            catch
            {
                return symbol.Value;
            }
        }

        /// <summary>
        /// Interval aggregates and reset. <paramref name="midOf"/> returns the option's current
        /// mid (per share) for the adverse-markout ("sniped") term: for every option fill in the
        /// interval, how far the mid has moved against the side we traded.
        /// </summary>
        public (double HedgeMs, double HedgeUsd, double SnipeUsd) Snapshot(Func<Symbol, double> midOf)
        {
            double snipe = 0.0;
            foreach (OptionFill f in _optionFills)
            {
                double mid = midOf(f.Symbol);
                if (double.IsNaN(mid) || mid <= 0) continue;
                // adverse move against the side we traded: buy → mid fell, sell → mid rose.
                snipe += -f.Side * f.Qty * (mid - f.FillPrice) * f.Mult;
            }
            double hedgeMs = _hedgeCount > 0 ? _hedgeMsSum / _hedgeCount : 0.0;
            var result = (HedgeMs: hedgeMs, HedgeUsd: _hedgeLagUsd, SnipeUsd: snipe);
            _optionFills.Clear();
            _hedgeMsSum = 0.0;
            _hedgeCount = 0;
            _hedgeLagUsd = 0.0;
            return result;
        }
    }
}
