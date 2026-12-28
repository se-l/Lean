using System;
using System.Collections.Generic;
using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Securities.Option;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Earnings
{
    /// <summary>
    /// Utility for the post-earnings theta-capture profile. For now the score is Mind's marginal
    /// utility only: Lean's own intraday risk terms (equity/delta, gamma, vega, capital,
    /// transaction costs) are kept below for later calibration but contribute ZERO to
    /// <see cref="Utility"/> / <see cref="UtilityPV"/>. The target direction is still a veto: an
    /// order that moves away from the target book is never traded.
    /// </summary>
    public class UtilityThetaCapture : UtilityOrderBase
    {
        public UtilityThetaCapture(Foundations algo, Option option, decimal quantity, decimal? price = null)
        {
            _algo = algo;
            _option = option;
            Quantity = quantity;
            _price = price;
            IVPrice = IV(_price);
            Time = _algo.Time;
            OrderDirection = Num2Direction(Quantity);
        }

        public override double Utility
        {
            get => UtilityMindMarginal;
        }

        public override double UtilityPV
        {
            get => UtilityMindMarginal;
        }

        /// <summary>
        /// Mind's marginal utility for this order's side. The solver returns one value per
        /// solved book and contract, for the side that book holds (positive for both long and
        /// short legs). Lean keys it by <c>Holding(symbol, sign(quantity))</c>. If the order's
        /// side is absent — e.g. a Buy covering a short — use the opposite side's marginal
        /// negated, which is approximately right even though the utility is not perfectly
        /// linear across the zero crossing.
        /// </summary>
        public double UtilityMindMarginal
        {
            get
            {
                if (_algo.MarginalUtility.TryGetValue(Holding, out double marginal))
                {
                    return marginal;
                }

                var opposite = new QuantConnect.Algorithm.CSharp.Core.Holding(Symbol, -Math.Sign(Quantity));
                return _algo.MarginalUtility.TryGetValue(opposite, out marginal) ? -marginal : 0.0;
            }
        }

        /// <summary>
        /// Theta profile target gate: trade toward the target book in either direction and at any
        /// tenor; only "no target" and "away from target" veto.
        /// </summary>
        protected override HashSet<string> _utilitiesToLog => new HashSet<string>()
        {
            "Utility",
            "UtilityPV",
            "UtilityMindMarginal",
            "UtilityTheta",
        };

        protected double? _utilityTargetHoldings;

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

        protected double? _utilityVega;
        public double UtilityVega
        {
            get => _utilityVega ??= GetUtilityVega();
        }

        /// <summary>
        /// Options-delta reduction incentive copied from UtilityOrderEarnings' GetUtilityEquityPosition
        /// (the intraday risk term), but always active and NOT a veto: the theta profile direction is
        /// already fixed by the target, and the risk terms only rank fills along the path. Positive
        /// when the order reduces absolute net option delta in USD, negative when it increases it.
        /// </summary>
        protected override double GetUtilityEquityPosition()
        {
            double b = 0.5;
            double c = 0.0;
            Metric hedgeMetric = _algo.HedgeMetric(Underlying);
            decimal deltaPfTotal = _algo.LastDeltaAcrossDsOptionsOnly.TryGetValue(Underlying, out double lastDeltaAcrossDsOptionsOnly)
                ? (decimal)lastDeltaAcrossDsOptionsOnly
                : _algo.PfRisk.RiskByUnderlying(Symbol, hedgeMetric);

            double totalOptionsDelta = (double)(deltaPfTotal - _algo.Securities[Underlying].Holdings.Quantity);
            double orderDelta = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, hedgeMetric);
            double whatIfTotalOptionsDelta = totalOptionsDelta + orderDelta;
            double absDeltaReduction = Math.Abs(totalOptionsDelta) - Math.Abs(whatIfTotalOptionsDelta);
            double deltaReductionUsd = absDeltaReduction * (double)_algo.Securities[Underlying].Price;
            double value = b * deltaReductionUsd + c * Math.Pow(deltaReductionUsd, 2);
            return double.IsFinite(value) ? value : 0.0;
        }

        /// <summary>
        /// Vega exposure reduction: positive when filling this order reduces the absolute net
        /// option vega (USD per vol point), negative when it increases it.
        /// </summary>
        protected double GetUtilityVega()
        {
            double current = (double)_algo.PfRisk.DerivativesRiskByUnderlying(Underlying, Metric.VegaTotal);
            double orderVega = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, Metric.VegaTotal, IVPrice);
            double whatIf = current + orderVega;
            double value = Math.Abs(current) - Math.Abs(whatIf);
            return double.IsFinite(value) ? value : 0.0;
        }
    }
}
