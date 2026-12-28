using System;
using System.Linq;
using QuantConnect.Orders;
using QuantConnect.Securities.Option;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using System.Collections.Generic;
using QuantConnect.Securities;
using Fasterflect;
using QuantConnect.Securities.Equity;
using static QuantConnect.Algorithm.CSharp.Core.Statics;
using QuantConnect.Util;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    /// <summary>
    /// All Utilities in USD. Weighs easy-to-measure profit opportunities vs. uncertain Risk/Opportunities. Turning Risk into a USD estimate will be challenging and requires frequent review.
    /// Each public instance attribute is exported to CSV if exported. Methods wont be.
    /// Probably needs to be coupled more with Pricer to avoid unneccessary re-calculations.
    /// A utility to me translates into a price. But some opportunities/risk may me cheaper than others - that's for the pricer to optimize.
    /// 
    /// Refactor: need util as of fill price. Then can derive dU/dS and also dU/dIV. Also need util as of DTE to derive dU/dDTE.
    /// </summary>
    public abstract class UtilityOrderBase : IUtilityOrder
    {
        /// <summary>
        /// "Do not trade this contract." Returned by the target-holdings term when there is no target
        /// entry, when the order would move away from the target, or when the target equals the current
        /// position. Evaluate() treats this value as a VETO - it is not just another summand, which is
        /// how a large gamma/capital term used to re-enable trades that had no target behind them.
        /// </summary>
        public const double UtilNo = -2000;

        /// <summary>Target-holdings term. UtilNo means "do not trade"; 0 for order types without targets.</summary>
        public virtual double UtilityTargetHoldings => 0;

        protected Foundations _algo;
        protected Option _option;
        protected decimal? _price;
        public decimal Quantity { get; internal set; }
        public double IVPrice { get; internal set; }
        public Symbol Symbol => _option.Symbol;
        public Holding Holding => new(Symbol, Math.Sign(Quantity));
        private Security _securityUnderlying;
        protected Security SecurityUnderlying => _securityUnderlying ??= _algo.Securities[Underlying];
        public Symbol Underlying => Underlying(Symbol);
        public DateTime Time { get; internal set; }
        public OrderDirection OrderDirection { get; internal set; }
        protected decimal Multiplier => _option.ContractMultiplier;
        //public double Utility { get => UtilityProfit + UtilityRisk; }

        /// <summary>
        /// Vega / IV0 -> IV1: Skew, Term Structure, Level. EWMA each bin and connecting lead to an EWMA Surface. Assumption: IV returns to that, hence below util. How soon it returns, unclear.
        /// IV != HV: profit: (RV - IV) * 0.5*dS^2 or (RV - IV) * Vega.
        /// Theta: Daily theta. Could be offset by vega during rising IVs, eg, before earnings.
        /// 
        /// </summary>
        public abstract double Utility { get;  }
        public virtual double UtilityPV => 0;

        //public virtual double UtilityProfit { get => 0; }
        //public virtual double UtilityRisk { get => 0; }
        protected virtual HashSet<string> _utilitiesToLog =>
            new HashSet<string>
            {
                "UtilityManualOrderInstructions", "UtlityVegaMispricedIVUntilExpiry", "UtilityTheta",
                "UtilityInventory", "UtilityRiskExpiry",
                "UtilityCapitalCostPerDay", "UtilityEquityPosition",
                "UtilityGamma", "UtilityDontSellBodyBuyWings",
                "UtilityDontLongLowDelta", "UtilityMargin",
                "UtilityVannaRisk", "UtilityTransactionCosts" // Currently not in Utility
            };

        protected double? _utilityProfitSpread;
        public virtual double UtilityProfitSpread { get => _utilityProfitSpread ??= GetUtilityProfitSpread(); }
        protected double? _utilityManualOrderInstructions;
        public virtual double UtilityManualOrderInstructions { get => _utilityManualOrderInstructions ??= GetUtilityManualOrderInstructions(); }
        //protected double? _utilityVegaIV2Ewma;
        //public virtual double UtilityVegaIV2Ewma { get => _utilityVegaIV2Ewma ??= GetUtilityVegaIV2Ewma(); }

        protected double? _intradayVolatilityRisk;
        //public virtual double IntradayVolatilityRisk { get => _intradayVolatilityRisk ??= GetIntradayVolatilityRisk(); }

        protected double? _utilityInventory;
        public virtual double UtilityInventory { get => _utilityInventory ??= GetUtilityInventory(); }
        protected double? _utilityExpiringNetDelta;
        public virtual double UtilityExpiringNetDelta { get => _utilityExpiringNetDelta ??= GetUtilityExpiringNetDelta(); }
        protected double? _utilityRiskExpiry;
        public virtual double UtilityRiskExpiry { get => _utilityRiskExpiry ??= GetUtilityRiskExpiry(); }
        protected double? _utitlityTheta;
        public virtual double UtilityTheta { get => _utitlityTheta ??= GetUtilityTheta(ThetaDte()); }

        protected double? _utitlityCapitalCostPerDay;
        public virtual double UtilityCapitalCostPerDay { get => _utitlityCapitalCostPerDay ??= GetUtilityCapitalCostPerDay(); }
        protected double? _utilityEquityPosition;
        public virtual double UtilityEquityPosition { get => _utilityEquityPosition ??= GetUtilityEquityPosition(); }

        protected double? _utilityRiskScenario;
        public virtual double UtilityRiskScenario { get => _utilityRiskScenario ??= GetUtilityRiskScenario(); }

        protected double? _utitlityTransactionCosts;
        public virtual double UtilityTransactionCosts { get => _utitlityTransactionCosts ??= GetUtilityTransactionCosts(); }
        protected double? _utitlityGamma;
        public virtual double UtilityGamma { get => _utitlityGamma ??= GetUtilityGamma(); }

        /// <summary>
        /// Don't really want to increase inventory. Hard to Quantity. Attach price tag of 50...
        /// </summary>
        protected double GetUtilityInventory()
        {
            //Portfolio[symbol].Quantity * quantity
            double quantityPosition = (double)_algo.Portfolio[Symbol].Quantity;
            return quantityPosition * (double)Quantity > 0 ? -50 * Math.Abs(quantityPosition) : 0;
        }

        protected double GetUtilityExpiringNetDelta()
        {
            double util;
            const double b = 0.05;
            const double c = 0.001;
            Tuple<double, double> thresholds = new(-150, 150);

            var expiries = _algo.Positions.Values.Where(p => p.UnderlyingSymbol == Underlying && p.Quantity != 0 && p.SecurityType == SecurityType.Option).Select(p => p.Symbol.ID.Date).Where(dt => (dt - _algo.Time.Date).Days < 7);
            if (!expiries.Any())
            {
                return 0;
            }
            DateTime nextExpiry = expiries.Min();
            if (Symbol.ID.Date > nextExpiry)
            {
                return 0;
            }
            double dte = (nextExpiry - _algo.Time).Days;
            double dteDamping = Math.Max(0, 1 - dte * (3/7));

            var filter = new Func<IEnumerable<Position>, IEnumerable<Position>>(positions => positions.Where(p => p.UnderlyingSymbol == Underlying && p.Quantity != 0 && p.SecurityType == SecurityType.Option && p.Symbol.ID.Date == nextExpiry));
            double orderDelta = OCW.Delta(_algo.MidIVSsviExecution(Symbol)) * (double)Quantity * 100;
            double deltaPfTotal0 = (double)(_algo.PfRisk.RiskByUnderlying(Symbol, _algo.HedgeMetric(Underlying), filter: filter));
            double deltaPfTotal1 = orderDelta + deltaPfTotal0;

            if (
                (deltaPfTotal0 > thresholds.Item1 && deltaPfTotal0 < thresholds.Item2) &&
                (deltaPfTotal1 > thresholds.Item1 && deltaPfTotal1 < thresholds.Item2)
            )
            {
                util = 0;
            }
                
            else
            {
                double pfUtil0 = b * deltaPfTotal0 + c * Math.Pow(deltaPfTotal0, 2);
                double pfUtil1 = b * deltaPfTotal1 + c * Math.Pow(deltaPfTotal1, 2);
                double deltaPfUtil = pfUtil1 - pfUtil0;
                util = -deltaPfUtil;
            }
            return util * dteDamping;
        }

        /// <summary>
        /// Selling. Pos Util. Buying. Neg Util. 
        /// </summary>
        protected double GetUtilityTheta(int dDTE = -1)
        {
            if (dDTE <= 0)
            {
                return 0.0;
            }
            // Variance time: tau (variance-days) over the same calendar span replaces the
            // calendar-day count. A full weekday is one variance-day by construction; the
            // weekend contributes only its diurnal share instead of the flat Friday x2 rule.
            double tau = VarianceClock.TauBetweenOrNaN(Underlying.Value, Time, Time.AddDays(dDTE));
            double horizon = double.IsNaN(tau) ? dDTE : tau;
            return OCW.Theta(IVPrice) * (double)(Quantity * Multiplier) * horizon;
        }

        /// <summary>
        /// Long stock: opportunity cost / interest. Shorting stock: pay shorting fee, get capital to work with... Not applicable to options
        /// </summary>
        protected decimal CapitalCostPerDay(decimal quantity)
        {
            // Should I reward shorting here?
            return quantity > 0 ? 
                    -quantity * SecurityUnderlying.Price * _algo.Cfg.DiscountRateMarket / 365 : 
                     quantity * SecurityUnderlying.Price * _algo.Cfg.EquityShortingRate / 365;
        }

        protected HashSet<MarketRegime> MarketRegimes => _algo.ActiveRegimes.TryGetValue(_algo.ToEquity(Underlying), out var regimes) ? regimes : new HashSet<MarketRegime>();

        /// <summary>
        /// Reducing OptionsOnlyDelta is good. Util up! Delta exposure costs hedings transaction cost and bound capital. Needs Expontential profile.
        /// Shorting gives me capital, much better than having to buy the underlying stock for heding purposes.
        /// 
        /// Capital cost: 1/365 * 4% * C + -1 * delta * 100 * S * (4% buying stocks and 9-4% borrowing stocks). Check I get the 4% interest when borrowing cash.
        /// 
        /// </summary>
        protected double GetUtilityCapitalCostPerDay()
        {
            decimal deltaOrder = _algo.PfRisk.RiskIfFilled(Symbol, Quantity, Metric.DeltaTotal);

            return (double)CapitalCostPerDay(deltaOrder);
        }
        /// <summary>
        /// Related to MarginUtil, which only kicks in at higher equity positions. Better unify both!
        /// Objectives: - Incentivize trades that minimize margin requirements.
        ///             - Reduce equity position as it invites hedging error.
        /// 
        /// Scenario where a higher absolute total delta reduces margin requirements: 
        /// 
        /// // What's the PV of this Delta increase ??? Proportional to hedging error and transaction costs. Helps reduce margin requirements.
        // Instantaneous hedging cost.
        // Increase/Decrease in subsequent hedging costs, a function of fwdVola, pfGamma, pfDelta
        /// </summary>
        /// <returns></returns>
        protected virtual double GetUtilityEquityPosition()
        {
            double util;
            double b = 0.1;
            double c = 0.005;

            decimal targetMaxEquityPositionUSD = _algo.Cfg.TargetMaxEquityPositionUSD.TryGetValue(Underlying.Value, out targetMaxEquityPositionUSD) ? targetMaxEquityPositionUSD : _algo.Cfg.TargetMaxEquityPositionUSD[CfgDefault];
            double targetAbsMaxEquityQuantity = (double)Math.Abs((targetMaxEquityPositionUSD / SecurityUnderlying.Price));

            decimal deltaPfTotal = _algo.PfRisk.RiskByUnderlying(Symbol, _algo.HedgeMetric(Symbol));
            double optionDelta = (double)(-_algo.Securities[Underlying].Holdings.Quantity + deltaPfTotal);
            double orderDelta = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, _algo.HedgeMetric(Underlying));

            var whatIfOptionDelta = optionDelta + orderDelta;

            if (Math.Abs(optionDelta) < targetAbsMaxEquityQuantity && Math.Abs(whatIfOptionDelta) < targetAbsMaxEquityQuantity)
            {
                util = 0;
            }
            else
            {
                double scaleByOrder = optionDelta == 0 ? 1 : Math.Abs(orderDelta / optionDelta);

                double absCurrentPfUtil = Math.Abs(b * optionDelta + c * Math.Pow(optionDelta, 2));
                double absWhatIfUtil = Math.Abs(b * whatIfOptionDelta + c * Math.Pow(whatIfOptionDelta, 2));
                double absPfUtil = Math.Abs(absWhatIfUtil - absCurrentPfUtil);
                util = -Math.Sign(optionDelta) * Math.Sign(orderDelta) * absPfUtil * scaleByOrder;
            }
            return util;
        }
        protected virtual double GetUtilityRiskScenario()
        {
            // Pricing-only utility. UtilityAt() evaluates a utility to price a sweep anchor/target; that
            // evaluation must not ask the sweep what it is worth at that price, or the two call each
            // other forever (NBIS backtest 2026-11-11, "Stack overflow"). Every other term still applies.
            if (Foundations.UtilityRiskScenarioSuppressed)
            {
                return 0;
            }

            if (MarketRegimes.Contains(MarketRegime.PreEarningsReleaseBeforeMarketClose))
            {
                return _algo.RiskScenarioHandler.GetEquiUtility(_option, OrderDirection) ?? -2000;
            }
            return 0;            
        }

        /// <summary>
        /// The instantaneous cost + any following hedging costs.
        /// </summary>
        /// <returns></returns>
        protected double GetUtilityTransactionCosts()
        {
            static decimal transactionCost(decimal x) => 1 * Math.Abs(x);  // refactor to transaction fee estimator.
            static double transactionHedgeCost(double x) => 0.05 * Math.Abs(x);  // refactor to transaction fee estimator.

            decimal deltaOrder = _algo.PfRisk.RiskIfFilled(Symbol, Quantity, Metric.DeltaTotal);

            return -(double)transactionCost(Quantity) - transactionHedgeCost((double)deltaOrder);
        }
        
        /// <summary>
        /// 0.5 gamma * dS**2 == theta * dT for delta hedged option.
        /// Gain: Given realized vola, estimate distribution of dS before trailing_stop(vola) kicks in. Calibrate numerically and BT.
        /// Risk: Reducing Exposure increases Util. Pos Gamma exposure yields gamma scalping profits. Neg loses it. Offset by theta. 
        /// </summary>
        /// <returns></returns>
        protected double GetUtilityGamma()
        {
            double riskReductionIncentive;
            const double b = 0.05;
            const double c = 0.003;
            Tuple<double, double> gammaTargetZeroRange = new (-75, 75);

            HashSet<MarketRegime> regimes = _algo.ActiveRegimes.TryGetValue(_algo.ToEquity(Underlying), out regimes) ? regimes : new();
            bool wantPosGamma = regimes.Contains(MarketRegime.SellEventCalendarHedge);

            // neg gamma: risky; pos gamma: scalping gains (not a risk, hence not fitting here)
            // Changed, treating also as risk, because hedging error too large at the moment. gamma scalping didnt quite turn into profts.
            var pfGammaTotal0 = (double)_algo.PfRisk.DerivativesRiskByUnderlying(Underlying, Metric.GammaTotal);
            // The more negative the total gamma, the may want to reduce it. 

            var gammaOrder = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, Metric.GammaTotal, IVPrice);

            double expDailyDS = (double)_algo.MidPrice(Underlying) * (double)ExpectedMeanRealizedVolatility(Underlying) / Math.Sqrt(252); // That's better todays' vola! short term ATM vola.

            if (wantPosGamma)
            {
                return 0.5 * Math.Max(0, gammaOrder) * Math.Pow(expDailyDS, 2);
            }
            else
            {
                double pfGammaTotal1 = pfGammaTotal0 + gammaOrder;
                var utilOrder = 0.5 * gammaOrder * Math.Pow(expDailyDS, 2);
                double gammaRiskThresholdLow = gammaTargetZeroRange.Item1 - gammaTargetZeroRange.Item2;
                double gammaRiskThresholdHigh = gammaTargetZeroRange.Item1 + gammaTargetZeroRange.Item2;
                if (
                    (pfGammaTotal0 > gammaRiskThresholdLow && (pfGammaTotal1) > gammaRiskThresholdLow) &&
                    (pfGammaTotal0 < gammaRiskThresholdHigh && (pfGammaTotal1) < gammaRiskThresholdHigh)
                    )
                {
                    riskReductionIncentive = 0;
                }
                else
                {
                    double riskUtil0 = b * pfGammaTotal0 + c * Math.Pow(pfGammaTotal0, 2);
                    double riskUtil1 = b * pfGammaTotal1 + c * Math.Pow(pfGammaTotal1, 2);
                    riskReductionIncentive = -(riskUtil1 - riskUtil0);
                }                
                return utilOrder + riskReductionIncentive;                           
            }
        }

        /// <summary>
        /// Vanna relies on dIV. To get the daily utility, would need IV forecasts. This is here is just the risk controller, keeping total Vanna low.
        /// </summary>
        /// <returns></returns>
        protected double GetUtilityVannaRisk()
        {
            var totalVanna = (double)_algo.PfRisk.DerivativesRiskByUnderlying(Underlying, Metric.Vanna100BpUSDTotal);
            var vannaOrder = (double)_algo.PfRisk.RiskIfFilled(Symbol, Quantity, Metric.Vanna100BpUSDTotal);
            bool isAbsVannaIncreasing = vannaOrder * totalVanna > 0;
            return isAbsVannaIncreasing ? -Math.Abs(vannaOrder) : Math.Abs(vannaOrder);
        }

        /// <summary>
        /// Don't buy stuff about to expire. But that should be quantified. A risk is underlying moving after market close.
        /// To be fined. THere's a util on theta
        /// </summary>
        protected double GetUtilityRiskExpiry()
        {
            return OrderDirection == OrderDirection.Buy && (_option.Symbol.ID.Date - _algo.Time.Date).Days <= 5 ? -(double)(Quantity * Multiplier) : 0;
        }

        /// <summary>
        /// Spread Discount will be applied reducing this.
        /// </summary>
        /// <returns></returns>
        protected double GetUtilityProfitSpread()
        {
            decimal spread = (_option.AskPrice - _option.BidPrice) / 2;
            return Math.Abs((double)(Quantity * Multiplier * spread));
        }
        protected double GetUtilityManualOrderInstructions()
        {
            if (
                !_algo.ManualOrderInstructionBySymbol.ContainsKey(Symbol.Value) ||
                !_algo.Cfg.ExecuteManualOrderInstructions
                )
            {
                return -2000;
            }
            double hour = Math.Max(1, _algo.Time.Hour - 9 / 2);

            ManualOrderInstruction manualOrderInstruction = _algo.ManualOrderInstructionBySymbol[Symbol.Value];

            // Respect Time to trade condition
            bool isTimeToTrade = !(manualOrderInstruction.TimeToTrade != null && manualOrderInstruction.TimeToTrade.Any());
            if (!isTimeToTrade)
            {
                manualOrderInstruction.TimeToTrade.DoForEach(timeToTrade =>
                {
                    if (timeToTrade[0] <= _algo.Time.TimeOfDay && _algo.Time.TimeOfDay <= timeToTrade[1])
                    {
                        isTimeToTrade = true;
                    }
                });
            }
            if (!isTimeToTrade) return -2000;


            // If util is not defined, defaults to zero => no discount.
            decimal orderQuantity = manualOrderInstruction.TargetQuantity - _algo.Portfolio[Symbol].Quantity;
            if (orderQuantity > 0 && OrderDirection == OrderDirection.Buy) {
                return manualOrderInstruction.Utility ?? 0 * hour;
            }
            else if (orderQuantity < 0 && OrderDirection == OrderDirection.Sell) return manualOrderInstruction.Utility ?? 0 * hour ;
            else if (orderQuantity == 0 || _algo.Portfolio[Symbol].Quantity == 0) return -2000;
            else return -2000;
        }

        protected OptionContractWrap? _ocw = null;
        protected OptionContractWrap OCW
        {
            get {
                if (_ocw == null)
                {
                    _ocw = OptionContractWrap.E(_algo, _option, _algo.Time.Date);
                    _ocw.SetIndependents(_algo.MidPrice(Underlying), _price ?? _algo.MidPrice(Symbol));
                }
                return _ocw;
            }            
        }

        /// <summary>
        /// Simplified model. Consider changing to ATM, based on whether hedging error is reduced by that.
        /// </summary>
        /// Guard rail for casts to decimal: beyond this magnitude the cast throws OverflowException.
        private const double MaxDecimalCast = 1e27;

        /// An ATM IV outside [0, 1000%) is not a vol — it is a degenerate/missing surface.
        private const double MaxExpectedVolatility = 10.0;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<Symbol, byte> VolFallbackLogged = new();

        protected decimal ExpectedMeanRealizedVolatility(Symbol underlying, DateTime? until=null)
        {
            double atmIv = _algo.AtmIV(underlying);
            // (decimal)double.NaN / Infinity throws OverflowException, and this runs inside a utility
            // constructor that a scheduled event invokes — so a missing surface used to end the run.
            // A vol we do not have is not a crash: fall back to zero and say it once per underlying.
            if (!double.IsFinite(atmIv) || atmIv < 0 || atmIv > MaxExpectedVolatility)
            {
                if (VolFallbackLogged.TryAdd(underlying, 0))
                {
                    _algo.Error($"{_algo.Time} ExpectedMeanRealizedVolatility: {underlying} ATM IV is {atmIv}; using 0 (logged once).");
                }
                return 0m;
            }
            return (decimal)atmIv;  // Hedging Error was larger with ATM, hence assuming not matching realized vola better...
            //return _algo.Securities[underlying].VolatilityModel.Volatility;  // Led to drastic losses in Nov 22nd 2023. To be investigated. Need proper expected realized vola.
        }

        /// <summary>
        /// Theta over the weekend likely less than 3 days. It's already priced in on Friday.
        /// </summary>
        /// <returns></returns>
        protected int ThetaDte()
        {
            return _algo.Time.Date.DayOfWeek == DayOfWeek.Friday ? 2 : 1;
        }
        protected decimal MidPriceUnderlying { get { return _algo.MidPrice(Underlying); } }

        protected double IV(decimal? price = null)
        {
            return (price ?? 0) == 0 ? _algo.MidIVSsviExecution(Symbol) : OCW.IV(_price, MidPriceUnderlying, OptionContractWrap.Accuracy);
        }
        public override string ToString()
        {
            var str = $"UTILITY ORDER: {Symbol} {OrderDirection} {Quantity} ";
            // Iterate over utility names building a string that contains the attribute whenever its value is non-zero
            foreach (var name in _utilitiesToLog)
            {
                double value = (double)this.GetPropertyValue(name);
                if (value != 0)
                {
                    str += $", {name}={value}";
                }
            }
            return str;
        }
    }
}
