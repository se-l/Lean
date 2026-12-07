using System;
using System.Collections.Generic;
using System.Linq;
using QuantConnect.Algorithm.CSharp.Core.Indicators;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    public class Position
    {
        private readonly Foundations _algo;
        public Trade Trade0 { get; internal set; }
        public Trade? Trade1 { get; internal set; }
        private readonly Position? _prevPosition;
        public SecurityType SecurityType { get => Security.Type; }
        private List<double> _deltaAdjustmentParameters;
        private List<double> DeltaAdjustmentParameters { get
            {
                if (_deltaAdjustmentParameters == null && SecurityType == SecurityType.Option)
                {
                    Dictionary<string, List<double>> putCallParams = _algo.Cfg.DeltaAdjustmentParameters.TryGetValue(SecurityUnderlying.Symbol, out putCallParams) ? putCallParams : _algo.Cfg.DeltaAdjustmentParameters[CfgDefault];
                    _deltaAdjustmentParameters = putCallParams[Option.Right.ToLower()];
                }
                return _deltaAdjustmentParameters;
            }
        }

        /// <summary>
        /// Constructor for Pos0 off Portfolio Holdings.
        /// </summary>
        public Position(Foundations algo, SecurityHolding holding)
        {
            _algo = algo;
            Symbol = holding.Symbol;
            Quantity = holding.Quantity;
            Trade0 = new Trade(algo, holding);
        }

        /// <summary>
        /// Generates a position from a previous and applied a trade to it.
        /// </summary>
        public Position(Position? position, Trade trade0, Foundations algo, Trade? trade1 = null, decimal? totalQuantity = null)
        {
            _prevPosition = position;
            Trade0 = trade0;
            _algo = algo;
            Trade1 = trade1;
            Symbol = trade0.Symbol;
            Quantity = totalQuantity ?? (_prevPosition?.Quantity ?? 0) + trade0.Quantity;
        }

        /// <summary>
        /// Constructor for WhatIfFilled Scenario.
        /// </summary>
        public Position(Foundations algo, Trade trade)
        {
            _algo = algo;
            Trade0 = trade;
            Symbol = trade.Symbol;
            Quantity = trade.Quantity;
        }

        public decimal Quantity { get; internal set; }
        public Symbol Symbol { get; internal set; }
        private Security _securityUnderlying;
        public Security SecurityUnderlying { get => _securityUnderlying ??= _algo.Securities[UnderlyingSymbol]; }
        public Equity Equity => (Equity)SecurityUnderlying;
        private Security _security;
        public Security Security { get => _security ??= _algo.Securities[Symbol]; }
        private Option? Option { get => SecurityType == SecurityType.Option ? (Option)Security : null; }
        public OptionRight? Right
        {
            get => SecurityType switch
            {
                SecurityType.Option => ((Option)Security).Right,
                _ => null
            };
        }
        public Symbol UnderlyingSymbol
        {
            get => SecurityType switch
            {
                SecurityType.Option => Option?.Underlying.Symbol,
                _ => Symbol
            };
        }
        public OptionRight? OptionRight
        {
            get => SecurityType switch
            {
                SecurityType.Option => Symbol.ID.OptionRight,
                _ => null
            };
        }
        public DateTime? Expiry
        {
            get => SecurityType switch
            {
                SecurityType.Option => Symbol.ID.Date,
                _ => null
            };
        }
        public decimal? StrikePrice
        {
            get => SecurityType switch
            {
                SecurityType.Option => Symbol.ID.StrikePrice,
                _ => null
            };
        }
        private int? _multipier;
        public int Multiplier { get => _multipier ??= SecurityType == SecurityType.Option ? ((Option)Security).ContractMultiplier : 1; }
        public decimal P1 { get => Trade1?.P0 ?? _algo.MidPrice(Symbol); }
        public decimal Mid1 { get { return (Bid1 + Ask1) / 2; } }
        public decimal Bid1Underlying { get => Trade1?.Bid0Underlying ?? SecurityUnderlying.BidPrice; }
        public decimal Ask1Underlying { get => Trade1?.Ask0Underlying ?? SecurityUnderlying.AskPrice; }
        public decimal UnrealizedProfit { get => _algo.Portfolio[Symbol].UnrealizedProfit; }
        public decimal Spread1 { get => Trade1?.Spread0 ?? (Ask1 - Bid1); }
        public DateTime Ts1 { get => Trade1?.Ts0 ?? _algo.Time; }
        public decimal Bid1 { get => Trade1?.Bid0 ?? Security.BidPrice; }
        public decimal Ask1 { get => Trade1?.Ask0 ?? Security.AskPrice; }

        public double IVBid1
        {
            get => Trade1?.IVBid0 ?? SecurityType switch
            {
                SecurityType.Option => _algo.IvBid(Symbol),
                _ => 0
            };
        }
        public double IVAsk1
        {
            get => Trade1?.IVBid0 ?? SecurityType switch
            {
                SecurityType.Option => _algo.IvAsk(Symbol),
                _ => 0
            };
        }
        public double IVMid1 { get => Trade1?.IVMid0 ?? (IVBid1 + IVAsk1) / 2; }
        public decimal Mid1Underlying { get => (Bid1Underlying + Ask1Underlying) / 2; }
        public decimal Mid0 { get => (Trade0.Bid0 + Trade0.Ask0) / 2; }
        public decimal Mid0Underlying { get => Trade0.Mid0Underlying; }
        public decimal ValueMid { get { return Mid1 * Quantity * Multiplier; } }
        public decimal ValueWorst { get { return (Quantity > 0 ? Bid1 : Ask1) * Quantity * Multiplier; } }
        public GreeksPlus Greeks1 { get => Trade1?.Greeks ?? GetGreeks1(); }  // This one gets exported to CSV because it's not a method.
        public GreeksPlus GetGreeks()
        {
            return SecurityType switch
            {
                SecurityType.Option => new(_algo, OptionContractWrap.E(_algo, (Option)Security, _algo.Time.Date)),
                SecurityType.Equity => new GreeksPlus(_algo, Security),
                _ => throw new NotSupportedException()
            };
        }
        public GreeksPlus GetGreeks1(double? volatility = null)
        {
            GreeksPlus greeks = Trade1?.Greeks ?? GetGreeks();
            if (volatility != null)
            {
                greeks.SetIV((double)volatility);
            }
            if (SecurityType == SecurityType.Option && Trade1 == null)
            {
                greeks.OCW.SetIndependents(Mid1Underlying, Mid1, volatility ?? (double)SecurityUnderlying.VolatilityModel.Volatility);
            }
            return greeks;
        }
        // dS
        public double Delta(double? volatility = null)
        {
            switch (SecurityType)
            {
                case SecurityType.Equity:
                    return 1;
                case SecurityType.Option:
                    try
                    {
                        return GetGreeks1(volatility).Delta;
                    }
                    catch
                    {
                        _algo.Error($"Delta: Failed to derive Delta. Returning 0. Symbol: {Symbol} PriceUnderlying: {Mid1Underlying} HV: {GetGreeks1(volatility).OCW.HistoricalVolatility()}");
                        return 0;
                    }
                default:
                    throw new NotSupportedException();
            }
        }

        public double DeltaAdjusted(double? volatility = null)
        {
            switch (SecurityType)
            {
                case SecurityType.Equity:
                    return 1;
                case SecurityType.Option:
                    double delta = Delta(volatility);
                    return DeltaAdjustmentParameters[0] + delta * (DeltaAdjustmentParameters[1] + DeltaAdjustmentParameters[2] * delta + DeltaAdjustmentParameters[3] * Math.Pow(delta, 2));
                default:
                    throw new NotSupportedException();
            }
        }
        public decimal DeltaTotal(double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Equity => Quantity,
                SecurityType.Option => ToDecimal(DeltaAdjusted(volatility)) * Multiplier * Quantity,
                _ => throw new NotSupportedException(),
            };
            ;
        }
        public decimal DeltaXBpUSDTotal(double dS = 100, double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Equity => Mid1Underlying * ToDecimal(dS) * BP * Quantity,
                SecurityType.Option => ToDecimal(DeltaAdjusted(volatility) * dS) * Mid1Underlying * BP * Multiplier * Quantity,
                _ => throw new NotSupportedException(),
            };
            ;
        }
        public decimal DeltaImpliedTotal(double volatility)
        {
            return SecurityType switch
            {
                SecurityType.Equity => Quantity,
                SecurityType.Option => ToDecimal(DeltaAdjusted(volatility)) * Multiplier * Quantity
            };
        }
        public decimal DeltaImpliedXBpUSDTotal(double volatility, double x = 100)
        {
            return SecurityType switch
            {
                SecurityType.Equity => Mid1Underlying * ToDecimal(x) * BP * Quantity,
                SecurityType.Option => ToDecimal(DeltaAdjusted(volatility) * x) * Mid1Underlying * BP * Multiplier * Quantity
            };
        }

        //dS2
        public double Gamma(double? volatility=null)
        {
            return GetGreeks1(volatility).Gamma;
        }
        public double GammaImplied(double volatility)
        {
            switch (SecurityType)
            {
                case SecurityType.Option:
                    try
                    {
                        return GetGreeks1(volatility: volatility).Gamma;
                    }
                    catch
                    {
                        _algo.Error($"GammaImplied: Failed to derive ImpliedDelta. Using HV. Symbol: {Symbol} PriceUnderlying: {Mid1Underlying} HV: {IVMid1}");
                        return Delta();
                    }
                default:
                    return 0;
            }
        }
        public decimal GammaTotal(double? volatility=null)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(Gamma(volatility)) * Multiplier * Quantity,
                _ => 0
            }; ;
        }
        public decimal GammaImpliedTotal(double volatility)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(GetGreeks1(volatility: volatility).Gamma) * Multiplier * Quantity,
                _ => 0
            }; ;
        }
        public decimal GammaXBpUSDTotal(double dS = 100, double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal((0.5 * Gamma(volatility)) * Math.Pow((double)Mid1Underlying * dS * (double)BP, 2)) * Multiplier * Quantity,
                _ => 0
            };
        }
        // dSdIV
        public decimal VannaXBpUSDTotal(decimal dIV = 100, double? volatility = null)  // How much USD costs a 1% change in IV and its change to Delta?
        {
            return SecurityType switch
            {
                // Change in Delta * Position
                SecurityType.Option => ToDecimal(GetGreeks1(volatility ?? _algo.MidIVSsviRisk(Symbol)).Vanna) * BP * dIV * Mid0Underlying * Multiplier * Quantity,
                _ => 0
            };
        }
        public decimal VannaTotal() => ToDecimal(GetGreeks1().Vanna) * Multiplier * Quantity;
        public decimal BsmIVdS() => ToDecimal(GetGreeks1().IVdS);

        public decimal BsmIVdSTotal() => BsmIVdS() * Multiplier * Quantity;
        /// <summary>
        /// dσ/dS from the RISK surface. Executed prices must use the execution surface; risk and hedging
        /// read the smoother product, so the skew term is consistent with the delta it adjusts.
        /// </summary>
        public decimal SurfaceIVdS
        {
            get
            {
                if (Trade1 != null) return Trade1.SurfaceIVdS;
                if (_algo.IvSurfaceSsviRisk.TryGetValue(Equity, out IIVSurface surface))
                {
                    double? ivds = surface.IVdS(Symbol);
                    if (ivds.HasValue && double.IsFinite(ivds.Value)) return ToDecimal(ivds.Value);
                }
                return 0m;
            }
        }
        /// <summary>Vega per 1.00 of vol, evaluated at the RISK-surface IV (the same σ the hedge delta uses).</summary>
        private double SurfaceVega()
        {
            if (SecurityType != SecurityType.Option) return 0;
            double iv = _algo.MidIVSsviRisk(Symbol);
            if (!double.IsFinite(iv) || iv <= 0) return 0;
            return OptionContractWrap.E(_algo, (Option)Security, _algo.Time.Date).Vega(iv);
        }

        /// <summary>
        /// Minimum-variance delta term: vega × dσ/dS. The sticky-strike delta holds σ fixed; this is the
        /// part of dP/dS that comes from the smile moving with spot. 0 when the surface has no skew for
        /// this contract, or when either factor is non-finite.
        /// </summary>
        public decimal DeltaIVdSTotal()
        {
            decimal skew = 0m;
            if (string.Equals(_algo.Cfg.DeltaHedgeSkewTerm?.Trim(), "surface", StringComparison.OrdinalIgnoreCase))
            {
                double ivds = (double)SurfaceIVdS;
                double vega = SurfaceVega();
                if (!double.IsFinite(ivds) || !double.IsFinite(vega)) return 0m;
                skew = (1 - _algo.Cfg.DeltaHedgeSkewLambda) * ToDecimal(vega * ivds) * Multiplier * Quantity;
            }
            return skew;
        }
        public decimal DeltaIVdSXBpUSDTotal(decimal dS = 100)
        {
            double ivds = (double)SurfaceIVdS;
            double vega = SurfaceVega();
            if (!double.IsFinite(ivds) || !double.IsFinite(vega)) return 0m;
            return ToDecimal(vega * ivds * (double)(Mid1Underlying * dS * BP)) * Multiplier * Quantity;
        }
        public decimal SpeedXBpUSDTotal(double dS = 100, double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(((1/6.0) * GetGreeks1(volatility ?? _algo.MidIVSsviRisk(Symbol)).DS3) * Math.Pow((double)Mid1Underlying * dS * (double)BP, 3)) * Multiplier * Quantity,
                _ => 0
            };
        }
        public decimal VegaXBpUSDTotal(double dIV = 100, double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(GetGreeks1(volatility ?? _algo.MidIVSsviRisk(Symbol)).Vega * dIV) * BP * Multiplier * Quantity,
                _ => 0
            };
        }
        public decimal VolgaXBpUSDTotal(double dIV = 100, double? volatility = null)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(GetGreeks1(volatility ?? _algo.MidIVSsviRisk(Symbol)).DIV2 * Math.Pow(dIV * (double)BP, 2) * (double)(Multiplier * Quantity)),
                _ => 0
            };
        }
        public decimal GammaImpliedXBpUSDTotal(double volatility, double dS = 100)
        {
            return SecurityType switch
            {
                SecurityType.Option => ToDecimal(0.5 * GammaImplied(volatility) * Math.Pow((double)Mid1Underlying * dS * (double)BP, 2)) * Multiplier * Quantity,
                _ => 0
            };
        }
        /// <summary>
        /// USD theta over <paramref name="dT"/> calendar days. OptionContractWrap already returns theta
        /// per day (the pricer's per-year rate is divided there), so this is a plain scaling — the
        /// earlier form multiplied the raw per-year rate and every ThetaTotal reading was 365x too big.
        /// </summary>
        public decimal ThetaTotal(decimal dT = 1) => ToDecimal(GetGreeks1().Theta) * Multiplier * Quantity * dT;

        public decimal IntrinsicValue1 => SecurityType switch
        {
            SecurityType.Option => Option.GetPayOff(Trade1?.Mid0Underlying ?? Mid1Underlying),
            _ => 0
        };
        public bool IsITM1 => IntrinsicValue1 > 0;
        public bool IsExercised { get => (Trade1?.Tag.Contains("Automatic Exercise") ?? false) || (Trade1?.Tag.Contains("Simulated option") ?? false); }  // improve, together with LifeCycleUpdate

        // dIV
        public double Vega() => GetGreeks1().Vega;
        /// <summary>
        /// Vega in USD per VOL POINT (0.01 of vol) — the one unit this stack uses.
        ///
        /// The pricer returns dP/dσ per 1.00 vol, so the ×100 contract multiplier and the ÷100 vol
        /// points both happen HERE. Every consumer (RISK line, snapshots, OTLP, any future budget)
        /// then reads the same number: the 1.43-year AMAT contract that looked like -21,855 "per point"
        /// is -218.55 per point, and that per-1.00-vol figure was being re-divided at each display site
        /// with a different divisor (/100, /10000, ×BP). One unit, one place.
        /// </summary>
        public decimal VegaTotal() => ToDecimal(GetGreeks1().Vega) * Multiplier * Quantity / 100m;

        /// <summary>Readability alias: the same per-vol-point number, named for what it is at a budget comparison.</summary>
        public decimal VegaPerPointTotal() => VegaTotal();
        public double Ts0Sec { get => (Trade0.Ts0 - new DateTime(1970, 1, 1, 0, 0, 0)).TotalSeconds; }
        public decimal DP { get => P1 - Trade0.PriceFillAvg; }
        public decimal DPMid { get => Trade1?.Mid0 ?? Mid1 - Trade0.Mid0; }
        public decimal DPMidTotal { get => (Trade1?.Mid0 ?? Mid1 - Trade0.Mid0) * Multiplier * Quantity; }
        public decimal DeltaFillMid1 { get => P1 - Mid1; }
        public decimal DS { get => Mid1Underlying - Mid0Underlying; }
        public double DTDays { get => (Ts1 - Trade0.Ts0).TotalSeconds / 86400; }
        public decimal DSPct { get => Mid0Underlying != 0 ? 100 * (Mid1Underlying / Mid0Underlying - 1) : 0; }
        public decimal PnL
        {
            get
            {
                decimal pl;
                if (IsExercised && IsITM1)
                {
                    // (K - S) - P_option
                    pl = IntrinsicValue1 * Multiplier * Quantity - Trade0.P0 * Quantity * Multiplier;
                }else
                {
                    pl = (P1 - Trade0.P0) * Quantity * Multiplier;
                }                
                return pl + Trade0.Fee;
            }
        }
        public double DDaysToExpiration
        {
            get => SecurityType switch
            {
                SecurityType.Option => (int)(Ts1.Date - Trade0.Ts0.Date).TotalSeconds / 84600,
                //SecurityType.Option => GetGreeks1().OCW.DaysToExpiration(Ts1.Date) - Trade0.Greeks.OCW.DaysToExpiration(Trade0.Ts0.Date),
                _ => 0
            };
        }
        public double IVPrice1 { get => IVMid1; }
        public double DIVMid { get => IVMid1 - Trade0.IVMid0; }
        private PnLExplain _PnLExplain { get; set; }
        public PnLExplain PnLExplain { get => GetPnLExplain(); }  // public getter for easy CSV export

        /// <summary>
        /// Initialize PnL Explain with Trade0 and other details, then update with PositionSnaps.
        /// </summary>
        private PnLExplain GetPnLExplain()
        {
            _PnLExplain ??= new PnLExplain(this);
            _algo.LastSnap(Symbol);
            return _PnLExplain.Update(_algo.PositionSnaps[Symbol].Concat(new List<PositionSnap>() { new PositionSnap(_algo, Symbol) } ).ToList());
        }

        /// <summary>
        /// Generate trade history backwards as every Position is linked to its previous position via trade. Redundant with frequent position snapping.
        /// </summary>
        internal static IEnumerable<Position> AllLifeCycles(Foundations algo)
        {
            List<Position> positions = new();

            foreach ((Symbol symbol, var trades) in algo.Trades)
            {
                Position position = null;
                List<Trade> sortedTrades = trades.OrderBy(t => t.Ts0).ToList();

                for (ushort i = 0; i < sortedTrades.Count; i++)
                {
                    Trade trade1 = (i + 1) < sortedTrades.Count ? sortedTrades[i + 1] : null;
                    position = new Position(position, sortedTrades[i], algo, trade1);
                    positions.Add(position);
                }
            }
            return positions;
        }
    }
}
