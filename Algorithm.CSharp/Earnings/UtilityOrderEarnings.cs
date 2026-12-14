using QuantConnect.Algorithm.CSharp.Core;
using QuantConnect.Algorithm.CSharp.Core.Risk;
using QuantConnect.Securities.Option;
using QuantConnect.Orders;
using System;
using System.Collections.Generic;
using static QuantConnect.Algorithm.CSharp.Core.Statics;
using QuantConnect.Algorithm.CSharp.Core.Pricing;

namespace QuantConnect.Algorithm.CSharp.Earnings
{
    public class UtilityOrderEarnings : UtilityOrderBase
    {

        public UtilityOrderEarnings(Foundations algo, Option option, decimal quantity, decimal? price = null)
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
            get =>
                // PV based
                UtilityTargetHoldings + // if the strategy changes to risk reduction, target holdings kinda change...
                // IntradayVolatilityRisk + Needs more research and calibration
                UtilityCapitalCostPerDay +
                UtilityTransactionCosts + // Very approximate, but small at the moment
                UtilityGamma +
                UtilityEquityPosition +
                UtilityRiskScenario;
        }

        public override double UtilityPV
        {
            get
            {
                _algo.MarginalUtility.TryGetValue(Holding, out double marginalUtil);
                if (marginalUtil != 0)
                {
                    // MarginalUtility is already direction-aware: mind reports the value of the last
                    // lot in the direction of the solved position (u(q) - u(q - sign(q))), and the
                    // dictionary is keyed by that same sign. Multiplying by Sign(Quantity) again
                    // flipped every profitable short into a negative PV — a Sell -1 showed
                    // UtilityPV=-75.33 while the book's composite utility was +166.53.
                    return marginalUtil + UtilityCapitalCostPerDay + UtilityTransactionCosts;
                }

                return 0;
            }
        }

        protected override HashSet<string> _utilitiesToLog => new HashSet<string>()
        {
            "UtilityPV",
            "UtilityTargetHoldings",
            "UtilityCapitalCostPerDay",
            "UtilityEquityPosition",
            "UtilityGamma",
            "UtilityTransactionCosts",
            "UtilityRiskScenario",
        };

        protected double? _utilityTargetHoldings;

        public override double UtilityTargetHoldings
        {
            get => _utilityTargetHoldings ??= GetUtilityTargetHoldings();
        }

        /// <summary>
        /// Options of very high liquidity, lowest tenor, expiring same week should only be sold on release day, can buy day earlier.
        /// Too many if clauses. With an IV intraday forecast model, could simplify this. 
        /// </summary>
        /// <returns></returns>
        protected double GetUtilityTargetHoldings()
        {
            if (!(MarketRegimes.Contains(MarketRegime.PreEarningsRelease) ||
                MarketRegimes.Contains(MarketRegime.PostEarningsRelease)))
            {
                return 0;
            }

            double utility = UtilNo;

            decimal orderQuantity = _algo.QuantityToTargetHolding(Symbol);
            if (orderQuantity == 0 || Quantity * orderQuantity < 0)
            {
                return UtilNo;
            }

            bool isAfterRelease = _algo.IsAfterEarningsRelease(Underlying);
            OptionContractWrap ocw = OptionContractWrap.E(_algo, _option, Time.Date);
            int dte = ocw.DaysToExpiration();
            // Surface IV, not an inversion of the mid price: this is a greek input, and IV(null) used to
            // cost a full FD root-find per utility construction (118k of them on the AMAT backtest).
            double absDelta = Math.Abs(ocw.Delta(_algo.MidIVSsviExecution(Symbol)));

            // Closing gate, per underlying: below this many days to expiration the post-release exit is
            // suppressed. -1 disables it. It used to be a literal 7 in both branches below.
            int minDteClose = AlgoConfig.GetEntry(_algo.Cfg.MinDteClosePosition, Underlying.Value);

            TimeSpan earningsUtilityTargetHoldingsAfterReleaseStartTimeSell;
            TimeSpan earningsUtilityTargetHoldingsAfterReleaseStartTimeBuy;
            try
            {
                earningsUtilityTargetHoldingsAfterReleaseStartTimeSell = AlgoConfig.GetTimeSpan(
                    AlgoConfig.GetEntry(_algo.Cfg.EarningsUtilityTargetHoldingsAfterReleaseStartTimeSell,
                        Underlying.Value));
                earningsUtilityTargetHoldingsAfterReleaseStartTimeBuy = AlgoConfig.GetTimeSpan(
                    AlgoConfig.GetEntry(_algo.Cfg.EarningsUtilityTargetHoldingsAfterReleaseStartTimeBuy,
                        Underlying.Value));
            }
            catch (Exception e)
            {
                _algo.Error(e.Message);
                return UtilNo;
            }

            // Before earnings release, utility is managed by the marginal util coming from estimator.
            if (_algo.IsPreparingEarningsRelease(Underlying))
            {
                // MarginalUtility is by Holding, so for either Buy Or Sell.
                utility = _algo.MarginalUtility.TryGetValue(Holding, out utility) ? utility : 0;
            }
            // After release, sell any longs from SOD.
            else if (isAfterRelease
                     && OrderDirection == OrderDirection.Sell
                     && _algo.Time.TimeOfDay > earningsUtilityTargetHoldingsAfterReleaseStartTimeSell
                     && (minDteClose <= 0 || dte >= minDteClose || absDelta < 0.95) // Dont sell deep ITM options, too much trouble adjusting the hedge. Just let it exercise.
                    )
            {
                utility = 200;
            }
            //After release, sell any longs only after noon when vola has dropped.
            else if (isAfterRelease
                     && OrderDirection == OrderDirection.Buy
                     && _algo.Time.TimeOfDay > earningsUtilityTargetHoldingsAfterReleaseStartTimeBuy
                     && (minDteClose <= 0 || dte >= minDteClose)
                    )
            {
                utility = 200;
            }

            return utility;
        }

        /// <summary>
        /// Equity Position is not the problem, Gamma is.
        /// Related to MarginUtil, which only kicks in at higher equity positions. Better unify both!
        /// Objectives: - Incentivize trades that minimize margin requirements.
        ///             - Reduce equity position as it invites hedging error.
        /// 
        /// Scenario where a higher absolute total delta reduces margin requirements: 
        /// 
        /// What's the PV of this Delta increase ??? Proportional to hedging error and transaction costs. Helps reduce margin requirements.
        /// Instantaneous hedging cost.
        /// Increase/Decrease in subsequent hedging costs, a function of fwdVola, pfGamma, pfDelta
        /// </summary>
        /// <returns></returns>
        protected override double GetUtilityEquityPosition()
        {
            double utility = 0;

            if (_algo.IsReducingAbsEquityPosition(Underlying))
            {
                decimal orderQuantity = _algo.QuantityToTargetHolding(Symbol);
                if (orderQuantity == 0 || Quantity * orderQuantity < 0)
                {
                    return utility;
                }

                // Move these model parameters to a config file or with model specs.
                double b = 0.5;
                double c = 0.0;

                decimal deltaPfTotal = _algo.LastDeltaAcrossDsOptionsOnly.TryGetValue(Underlying, out double lastDeltaAcrossDsOptionsOnly)
                    ? (decimal)lastDeltaAcrossDsOptionsOnly
                    : _algo.PfRisk.RiskByUnderlying(Symbol, _algo.HedgeMetric(Underlying));

                double totalOptionsDelta = (double)(deltaPfTotal - _algo.Securities[Underlying].Holdings.Quantity);
                double orderDelta = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, _algo.HedgeMetric(Underlying));
                double whatIfTotalOptionsDelta = totalOptionsDelta + orderDelta;
                double absDeltaReduction = Math.Abs(totalOptionsDelta) - Math.Abs(whatIfTotalOptionsDelta);

                if (absDeltaReduction <= 0) // Wrong direction or too much in opposite direction
                {
                    utility = UtilNo;
                }
                else
                {
                    double deltaReductionUsd = absDeltaReduction * (double)_algo.Securities[Underlying].Price;

                    utility = Math.Abs(b * deltaReductionUsd + c * Math.Pow(deltaReductionUsd, 2));
                }
            }

            return utility;
        }
    }
}
