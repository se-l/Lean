using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Securities;
using QuantConnect.Util;
using System;
using System.Collections.Generic;
using System.Linq;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    public class PortfolioRisk
    {
        public DateTime TimeCreated { get; }
        public DateTime TimeLastUpdated { get; protected set; }

        //public double DeltaSPY { get => Positions.Sum(t => t.DeltaSPY); }
        //tex:
        //$$ID_i = \Delta_i * \beta_i * \frac{A_i}{I}$$
        //public decimal DeltaSPY100BpUSD { get => Positions.Sum(t => t.DeltaSPY100BpUSD); }
        // Need 2 risk measures. One excluding hedge instruments and one with to avoid increasing position in hedge instruments.
        //public decimal DeltaSPYUnhedged100BpUSD { get => Positions.Sum(t => t.DeltaSPY100BpUSD); }  // At first SPY, eventually something derived from option portfolio
        //private PortfolioProxyIndex ppi { get; set; }
        //public PortfolioProxyIndex Ppi => ppi ??= PortfolioProxyIndex.E(algo);

        private readonly Foundations _algo;
        private static PortfolioRisk instance;
        public Func<Symbol, Metric, IEnumerable<Position>, double?, double?, decimal> RiskByUnderlyingCached;

        public static PortfolioRisk E(Foundations algo)
        {
            return instance ??= new PortfolioRisk(algo);
        }

        public PortfolioRisk(Foundations algo)
        {
            _algo = algo;
            TimeCreated = _algo.Time;
            TimeLastUpdated = _algo.Time;
            ResetCache();
        }

        public void ResetCache()
        {
            RiskByUnderlyingCached = _algo.Cache(RiskByUnderlying, (Symbol symbol, Metric metric, IEnumerable<Position> positions, double? volatility, double? dX) => (Underlying(symbol), metric, positions.Select(p => (p.Symbol.Value, p.Quantity)).ToHashSet(), volatility, dX, _algo.Time));
        }

        private decimal RiskByUnderlying(Symbol symbol, Metric metric, IEnumerable<Position> positions, double? volatility = null, double? dX = null)
        {
            return metric switch
            {
                Metric.DeltaTotal => positions.Sum(p => p.DeltaTotal(volatility)),
                Metric.DeltaImpliedTotal => positions.Sum(p => p.DeltaImpliedTotal(_algo.MidIVSsviRisk(p.Symbol))),
                Metric.DeltaImpliedSSVITotal => positions.Sum(p => p.DeltaImpliedTotal(_algo.MidIVSsviRisk(symbol))),
                // MvDelta is exactly what the hedge targets and what DeltaMVSplit reports: the surface
                // sticky delta plus the skew term (vega * dSigma/dS), under the configured switch/scale.
                // It used to mix the quote/HV DeltaTotal with the skew, which made HedgeMetric() and the
                // band disagree about the same book.
                Metric.MvDeltaTotal => MvDelta(positions, symbol),

                Metric.DeltaXBpUSDTotal => positions.Sum(p => p.DeltaXBpUSDTotal(dX ?? 0)),
                Metric.Delta100BpUSDTotal => positions.Sum(p => p.DeltaXBpUSDTotal(100)),
                Metric.Delta500BpUSDTotal => positions.Sum(p => p.DeltaXBpUSDTotal(500)),
                Metric.EquityDeltaTotal => positions.Where(p => p.SecurityType == SecurityType.Equity).Sum(p => p.DeltaTotal()),
                Metric.EquityDPriceMidTotal => positions.Where(p => p.SecurityType == SecurityType.Equity).Sum(p => p.DPMidTotal),
                Metric.OptionDPriceMidTotal => positions.Where(p => p.SecurityType == SecurityType.Option).Sum(p => p.DPMidTotal),

                Metric.Gamma => SafeDecimal(positions.Sum(p => p.Gamma(volatility))),
                Metric.GammaTotal => positions.Sum(p => p.GammaTotal(volatility)),
                Metric.GammaXBpUSDTotal => positions.Sum(p => p.GammaXBpUSDTotal(dX ?? 0)),
                Metric.Gamma100BpUSDTotal => positions.Sum(p => p.GammaXBpUSDTotal(100)),
                Metric.Gamma500BpUSDTotal => positions.Sum(p => p.GammaXBpUSDTotal(500)),
                Metric.SpeedXBpUSDTotal => positions.Sum(p => p.SpeedXBpUSDTotal(dX ?? 0)),
                Metric.Vega => SafeDecimal(positions.Sum(p => p.Vega())),
                Metric.VegaTotal => positions.Sum(p => p.VegaTotal()),
                Metric.VegaXBpUSDTotal => positions.Sum(p => p.VegaXBpUSDTotal(dX ?? 0)),
                Metric.VannaTotal => positions.Sum(p => p.VannaTotal()),
                Metric.VannaXBpUSDTotal => positions.Sum(p => p.VannaXBpUSDTotal(SafeDecimal(dX ?? 0))),
                Metric.Vanna100BpUSDTotal => positions.Sum(p => p.VannaXBpUSDTotal(100)),
                Metric.BsmIVdSTotal => positions.Sum(p => p.BsmIVdSTotal()),
                Metric.DeltaIVdSTotal => positions.Sum(p => p.DeltaIVdSTotal()),
                Metric.DeltaIVdS100BpUSDTotal => positions.Sum(p => p.DeltaIVdSXBpUSDTotal(100)),
                Metric.VolgaXpUSDTotal => positions.Sum(p => p.VolgaXBpUSDTotal(dX ?? 0)),
                Metric.Volga100BpUSDTotal => positions.Sum(p => p.VolgaXBpUSDTotal(100)),
                Metric.ThetaTotal => positions.Sum(p => p.ThetaTotal()),
                Metric.PosWeightedIV => PositionWeightedIv(positions),

                _ => throw new NotImplementedException(metric.ToString()),
            };
        }

        /// <summary>
        /// Quantity-weighted average IV. A position whose IV was never computed carries NaN, and a plain
        /// (decimal) cast of that is a System.OverflowException — inside the ORDER EVENT handler, which
        /// takes the whole algorithm down. NaN/Inf count as 0 instead.
        /// </summary>
        private static decimal PositionWeightedIv(IEnumerable<Position> positions)
        {
            decimal weighted = 0m;
            decimal total = 0m;
            foreach (Position p in positions)
            {
                decimal weight = Math.Abs(p.Quantity);
                weighted += SafeDecimal(p.IVMid1) * weight;
                total += weight;
            }
            return total == 0m ? 0m : weighted / total;
        }

        private decimal MvDelta(IEnumerable<Position> positions, Symbol symbol)
        {
            List<Position> book = positions as List<Position> ?? positions.ToList();
            decimal sticky = book.Sum(p => p.DeltaImpliedTotal(_algo.MidIVSsvi(symbol)));
            if (!string.Equals(_algo.Cfg.DeltaHedgeSkewTerm?.Trim(), "surface", StringComparison.OrdinalIgnoreCase))
            {
                return sticky;
            }
            return sticky + book.Sum(p => p.DeltaIVdSTotal());
        }

        public decimal RiskByUnderlying(Symbol symbol, Metric metric, double? volatility = null, Func<IEnumerable<Position>, IEnumerable<Position>>? filter = null, double? dX = null, bool skipCache = false)
        {
            Symbol underlying = Underlying(symbol);
            IEnumerable<Position> positions;
            lock (_algo.Positions)
            {
                positions = _algo.Positions.Values.ToList();
            }
            positions = positions.Where(x => x.UnderlyingSymbol == underlying && x.Quantity != 0);

            if (metric == Metric.PosWeightedIV)
            {
                filter ??= positions => positions.Where(p => p.SecurityType == SecurityType.Option);
            }

            positions = filter == null ? positions : filter(positions);
            if (!positions.Any()) return 0;

            return skipCache ? RiskByUnderlying(symbol, metric, positions, volatility, dX) : RiskByUnderlyingCached(symbol, metric, positions, volatility, dX);
        }

        /// <summary>
        /// Excludes position of derivative's respective underlying
        /// </summary>
        public decimal DerivativesRiskByUnderlying(Symbol symbol, Metric metric, double? volatility=null)
        {
            return RiskByUnderlying(symbol, metric, volatility, positions => positions.Where(p => p.SecurityType == SecurityType.Option && p.Quantity != 0));
        }
        public decimal RiskBySymbol(Symbol symbol, Metric riskMetric)
        {
            return RiskByUnderlying(symbol, riskMetric, null, positions => positions.Where(p => p.Symbol == symbol && p.Quantity != 0));
        }

        public decimal RiskIfFilled(Symbol symbol, decimal quantity, Metric riskMetric, double? volatility = null)
        {
            Trade trade = new(_algo, symbol, quantity, _algo.MidPrice(symbol));
            Position position = new(_algo, trade);
            return RiskByUnderlyingCached(symbol, riskMetric, new List<Position>() { position }, volatility, null);
        }

        public decimal PortfolioValue(string method = "Mid")
        {
            if (method == "Mid")
            {
                return _algo.Positions.Values.Sum(t => t.ValueMid) + _algo.Portfolio.Cash;
            }
            else if (method == "Worst")
            {
                return _algo.Positions.Values.Sum(t => t.ValueWorst) + _algo.Portfolio.Cash;
            }
            else if (method == "UnrealizedProfit")
            {
                return _algo.Positions.Values.Sum(t => t.UnrealizedProfit);
            }
            else if (method == "AvgPositionPnLMid")
            {
                return _algo.Positions.Values.Any() ? (_algo.Portfolio.TotalPortfolioValue - _algo.TotalPortfolioValueSinceStart) / _algo.Positions.Values.Count() : 0;
            }
            else if (method == "PnlMidPerOptionAbsQuantity")
            {
                return (_algo.Positions.Values.Any() && _algo.Positions.Values.Where(p => p.SecurityType == SecurityType.Option).Select(p => Math.Abs(p.Quantity)).Sum() > 0) ? (_algo.Portfolio.TotalPortfolioValue - _algo.TotalPortfolioValueSinceStart) / _algo.Positions.Values.Where(p => p.SecurityType == SecurityType.Option).Select(p => Math.Abs(p.Quantity)).Sum() : 0;
            }
            else
            {
                return _algo.Portfolio.TotalPortfolioValue;
            }
        }

        // Refactor to a sigma / vola dependent move. not X %.
        public Dictionary<string, decimal> ToDict(Symbol symbol = null)
        {
            var underlyings = symbol == null ? _algo.equities : new HashSet<Symbol>() { Underlying(symbol) };

            return new Dictionary<string, decimal>()
            {
                { "EquityPosition", underlyings.Sum(x => _algo.Portfolio[x].Quantity) },
                { "DeltaTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.DeltaTotal)) },
                { "DeltaIVdSTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.DeltaIVdSTotal)) },
                { "Delta100BpUSDTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.Delta100BpUSDTotal)) },
                //{ "Delta500BpUSDTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.Delta500BpUSDTotal)) },
                { "GammaTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.GammaTotal)) },
                { "Gamma100BpUSDTotal", underlyings.Sum(x =>  RiskByUnderlying(x, Metric.Gamma100BpUSDTotal)) },
                { "Gamma500BpUSDTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.Gamma500BpUSDTotal)) },
                { "ThetaTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.ThetaTotal)) },
                // VegaTotal is per vol POINT; 1 bp of vol is 1/100 of a point.
                { "VegaPerPointTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.VegaTotal)) },
                { "Vega100BPTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.VegaTotal)) / 100 },
                // Vanna is not used by any decision path (the utility term is dead), and it is not in
                // PricerGreekMask, so asking for it here cost one single-greek pricer call per position
                // per log. Removed from the line rather than paid for.
                //{ "Vanna100BpUSDTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.Vanna100BpUSDTotal)) },
                { "PosWeightedIV", underlyings.Sum(x => RiskByUnderlying(x, Metric.PosWeightedIV)) },
                { "DeltaIVdS100BpUSDTotal", underlyings.Sum(x => RiskByUnderlying(x, Metric.DeltaIVdS100BpUSDTotal)) },
                { "MarginUsedQC", _algo.Portfolio.TotalMarginUsed },
                { "InitMargin", _algo.Portfolio.MarginMetrics.FullInitMarginReq },
                { "MaintenanceMargin", _algo.Portfolio.MarginMetrics.FullMaintMarginReq },
            };
        }
        /// <summary>
        /// While waiting for an equity hedge to fill, delta risk may have flipped in the meantime warranting a cancellation of the hedge order.
        /// </summary>
        public void CancelDeltaIncreasingEquityTickets(Symbol underlying, decimal riskDelta)
        {
            if (_algo.orderTickets.TryGetValue(underlying, out var tickets))
            {
                lock (tickets)
                {
                    foreach (var t in tickets.ToList().Where(t => !_algo.orderCanceledOrPending.Contains(t.Status) && t?.CancelRequest == null && t.Quantity * riskDelta > 0))
                    {
                        string tag = $"CancelDeltaIncreasingEquityTickets: Cancelling ticket {t.OrderId} for {t.Symbol} with quantity {t.Quantity} because riskDelta={riskDelta}.";
                        _algo.Cancel(t, tag);
                    }
                }
            }
        }
        public bool CheckHandleDeltaRiskExceedingBand(Symbol symbol)
        {
            if (_algo.IsWarmingUp || !_algo.IsMyMarketOpen(symbol)) return false;

            Symbol underlying = Underlying(symbol);
            
            decimal riskDeltaTotal = _algo.PfRisk.RiskByUnderlying(underlying, _algo.HedgeMetric(underlying));

            decimal riskPutCallRatio = 0;  // _algo.Risk100BpRisk2USDDelta(underlying, _algo.TargetRiskPutCallRatio(underlying));
            riskDeltaTotal += riskPutCallRatio;

            CancelDeltaIncreasingEquityTickets(underlying, riskDeltaTotal);
            bool exceeded = IsUnderlyingDeltaExceedingBand(symbol, riskDeltaTotal);
            if (exceeded)
            {
                _algo.Publish(new RiskLimitExceededEventArgs(symbol, RiskLimitType.Delta, RiskLimitScope.Underlying));
                return true;
            }            
            return false;
        }
        public bool IsUnderlyingDeltaExceedingBand(Symbol symbol, decimal riskDeltaTotal)
        {
            if (_algo.IsWarmingUp) return false;

            Symbol underlying = Underlying(symbol);
            if (!_algo.ticker.Contains(underlying)) return false;

            decimal gammaTotal = RiskByUnderlying(underlying, Metric.GammaTotal);

            // Band width: evaluate BOTH shapes every check (cheap — one cached gamma read and a vol
            // lookup) so the log carries intercept vs gamma side by side, but gate ONLY on the
            // configured shape. One function decides the width for both, so they cannot drift apart.
            HedgeBandShape hedgeBandMode = _algo.Cfg.HedgeBandModeFor(underlying.Value);
            decimal interceptThreshold = _algo.GammaBandThreshold(underlying, HedgeBandShape.Intercept);
            decimal gammaThreshold = _algo.GammaBandThreshold(underlying, HedgeBandShape.Gamma);
            decimal totalDeltaHedgeThreshold = hedgeBandMode == HedgeBandShape.Gamma ? gammaThreshold : interceptThreshold;

            if (Math.Abs(riskDeltaTotal) > totalDeltaHedgeThreshold)
            {
                decimal stickyDelta = _algo.PfRisk.RiskByUnderlying(symbol, Metric.DeltaTotal);
                decimal skewDelta = _algo.PfRisk.RiskByUnderlying(symbol, Metric.DeltaIVdSTotal);
                string gammaScalpingStatus = _algo.GammaScalpers.TryGetValue(underlying, out GammaScalper gs) ? gs.StatusShort() : "NoGammaScalper";
                _algo.Log($"{_algo.Time} IsPortfolioDeltExceedingBand: hedgeBandMode={hedgeBandMode}, " +
                          $"totalDeltaHedgeThreshold={totalDeltaHedgeThreshold}, " +
                          $"bandIntercept={interceptThreshold}, bandGamma={gammaThreshold}, " +
                          $"riskDSTotal={riskDeltaTotal}, stickyDelta={stickyDelta}, skewDelta={skewDelta}, " +
                          $"skewMode={_algo.Cfg.DeltaHedgeSkewTerm ?? "none"}, MidUnderlying={_algo.MidPrice(underlying)}, " +
                          $"gammaTotal={gammaTotal}, {gammaScalpingStatus}");
                return true;
            }
            return false;
        }
    }
}
