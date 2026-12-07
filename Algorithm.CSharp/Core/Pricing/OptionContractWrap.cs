using System;
using System.Collections.Generic;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    public sealed class OptionContractWrap
    {
        public Securities.Option.Option Contract { get; }

        private Symbol UnderlyingSymbol { get; }
        public Func<decimal?, decimal?, double, double> IV { get; }
        private Func<double, decimal, decimal, double> DeltaCached { get; }
        private Func<double, decimal, decimal, double> GammaCached { get; }
        private Func<double, decimal, decimal, double> ThetaCached { get; }
        private Func<double, decimal, decimal, double> VegaCached { get; }
        private Func<double, decimal, decimal, double> SpeedCached { get; }
        private Func<double, decimal, decimal, double> GammaDecayCached { get; }
        private Func<double, decimal, decimal, double> GammaVolCached { get; }
        private Func<double, decimal, decimal, double> ThetaDecayCached { get; }
        private Func<double, decimal, decimal, double> VegaDecayCached { get; }
        private Func<double, decimal, decimal, double> VannaCached { get; }
        private Func<double, decimal, decimal, double> VolgaCached { get; }
        private Func<double, decimal, decimal, double[]> GreeksBatch { get; }

        /// <summary>One request for every greek of this node; null when the pricer has no batch command.</summary>
        private double[] PricerGreeks(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            if (InvalidInputs(_p, _s, sigma)) return null;
            // Ask for exactly the greeks this run needs. Each masked entry is its own FD solve on the
            // server, so the mask is most of the call's cost; anything excluded comes back NaN and
            // FromBatch falls back to the single-greek request.
            ushort mask = GreekMask.Parse(_algo.Cfg.PricerGreekMask);
            return _algo.pricer.Greeks(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve,
                dSpot: SpotBump(_s), greekMask: mask);
        }

        private double Tenor { get; set; }
        private const int Multiplier = 100;
        public const double Accuracy = 0.001;

        /// <summary>
        /// Spot bump for the FD spot Greeks. The price grid's spacing is ~1-2% of S;
        /// a fixed 0.1 is below it for high-priced underlyings, making the second
        /// difference interpolation noise. 2% of S with a 0.1 floor keeps Gamma
        /// converged for the FD spot Greeks.
        /// </summary>
        private static double SpotBump(double s) => Math.Max(0.1, 0.02 * s);

        private readonly Foundations _algo;
        private static readonly Dictionary<(Symbol, DateTime), OptionContractWrap> instances = new();

        private readonly DateTime calculationDate;
        private readonly double k;
        private readonly bool isCall;

        private OptionContractWrap(Foundations algo, Securities.Option.Option contract, DateTime calculationDate)
        {
            _algo = algo;
            Contract = contract;
            UnderlyingSymbol = contract.Underlying.Symbol;

            IV            = Cache((decimal? p, decimal? s, double accuracy) => PricerIV(p, s, accuracy), (p, s, accuracy) => (p, s, accuracy));
            DeltaCached    = Cache((double iv, decimal s, decimal p) => PricerDelta(iv, s, p),         (iv, s, p) => (iv, s, p));
            GammaCached    = Cache((double iv, decimal s, decimal p) => PricerGamma(iv, s, p),         (iv, s, p) => (iv, s, p));
            ThetaCached    = Cache((double iv, decimal s, decimal p) => PricerTheta(iv, s, p),         (iv, s, p) => (iv, s, p));
            VegaCached     = Cache((double iv, decimal s, decimal p) => PricerVega(iv, s, p),          (iv, s, p) => (iv, s, p));
            SpeedCached    = Cache((double iv, decimal s, decimal p) => PricerSpeed(iv, s, p),         (iv, s, p) => (iv, s, p));
            GammaDecayCached = Cache((double iv, decimal s, decimal p) => PricerGammaDecay(iv, s, p), (iv, s, p) => (iv, s, p));
            GammaVolCached   = Cache((double iv, decimal s, decimal p) => PricerGammaVol(iv, s, p),   (iv, s, p) => (iv, s, p));
            ThetaDecayCached = Cache((double iv, decimal s, decimal p) => PricerThetaDecay(iv, s, p), (iv, s, p) => (iv, s, p));
            VegaDecayCached  = Cache((double iv, decimal s, decimal p) => PricerVegaDecay(iv, s, p),  (iv, s, p) => (iv, s, p));
            VannaCached    = Cache((double iv, decimal s, decimal p) => PricerVanna(iv, s, p),         (iv, s, p) => (iv, s, p));
            GreeksBatch    = Cache((double iv, decimal s, decimal p) => PricerGreeks(iv, s, p),        (iv, s, p) => (iv, s, p));
            VolgaCached    = Cache((double iv, decimal s, decimal p) => PricerVolga(iv, s, p),         (iv, s, p) => (iv, s, p));

            this.calculationDate = calculationDate.TimeOfDay.TotalSeconds == 0
                ? calculationDate.Date.AddHours(9.5)
                : calculationDate;
            Tenor  = ToTenor(contract.Expiry, this.calculationDate);
            k      = (double)contract.StrikePrice;
            isCall = contract.Right == OptionRight.Call;
        }

        public static OptionContractWrap E(Foundations algo, Securities.Option.Option contract, DateTime calculationDate)
        {
            DateTime _calculationDate = calculationDate.TimeOfDay != TimeSpan.Zero
                ? calculationDate.Date.Add(new TimeSpan(0, 9, 30, 0))
                : calculationDate;

            (Symbol, DateTime) singletonKey = (contract.Symbol, _calculationDate.Date);
            if (!instances.ContainsKey(singletonKey))
            {
                if (_calculationDate != calculationDate)
                    algo.Log($"OptionContractWrap.E: Overrode calculationDate {calculationDate} with {_calculationDate} to get non-zero greeks on expiration date.");
                lock (instances)
                {
                    instances[singletonKey] = new OptionContractWrap(algo, contract, _calculationDate);
                }
            }
            return instances[singletonKey];
        }

        public static int ClearCache(DateTime upToDate)
        {
            int count = 0;
            lock (instances)
            {
                foreach (var key in instances.Keys)
                {
                    if (key.Item2 < upToDate)
                    {
                        instances.Remove(key);
                        count++;
                    }
                }
            }
            return count;
        }

        // ── Convenience accessors ────────────────────────────────────────────────

        public decimal HistoricalVolatility() =>
            _algo.Securities[UnderlyingSymbol].VolatilityModel.Volatility;

        public int DaysToExpiration() => (Contract.Expiry - _algo.Time).Days;

        public decimal ExtrinsicValue() =>
            _algo.MidPrice(Contract.Symbol) - Contract.GetPayOff(_algo.MidPrice(UnderlyingSymbol));

        public double MoneynessFwd(decimal? s = null)
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            var calcTime = GetCalcTimeUtc();
            var tenor = T();

            // Local replica of the pricer's get_mny_fwd (the old pricer): the same curve and
            // dividend enrichment, float32 math. One reconciliation probe per (ticker, calc date)
            // keeps the replica honest; once trusted, no RPC at all — the 118k-calls/157s line
            // this removes was pure round-trip latency for a value computable in ~10 FLOPs.
            return MoneynessForward.MnyFwd(UnderlyingSymbol.Value, _s, k, tenor, calcTime,
                rpcProbe: () => _algo.pricer.MnyFwd(_s, k, tenor, calcTime, UnderlyingSymbol.Value));
        }

        public double MoneynessFwdLn() => Math.Log(MoneynessFwd());
        public double MoneynessFwdLn(decimal spot) => Math.Log(MoneynessFwd(spot));

        // ── Rust pricing call helpers ───────────────────────────────────────────────────

        private long GetCalcTimeUtc() =>
            new DateTimeOffset(calculationDate, TimeSpan.Zero).ToUnixTimeSeconds();

        private double S() => (double)_algo.MidPrice(UnderlyingSymbol);
        private double P() => (double)_algo.MidPrice(Contract.Symbol);
        private double T() => ToTenor(Contract.Expiry, _algo.Time);

        // ── Public Rust pricing wrappers ────────────────────────────────────────────────

        private static bool InvalidInputs(double? p, double? s) =>
            (p.HasValue && p.Value <= 0) || (s.HasValue && s.Value <= 0);
        
        private static bool InvalidInputs(double? p, double? s, double? sigma = null) =>
            (p.HasValue && p.Value <= 0) ||
            (s.HasValue && s.Value <= 0) ||
            (sigma.HasValue && !double.IsFinite(sigma.Value));

        private double PricerPrice(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Price(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        private double PricerIV(decimal? p = null, decimal? s = null, double accuracy = Accuracy, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));

            if (InvalidInputs(_p, _s)) return double.NaN;

            // Solver hygiene: the bisection used to start from [1e-4, 5.0], which spends ~8 iterations
            // just finding the region. The surface already knows the vol, so bracket around it. The
            // caller's `accuracy` is finally sent as the absolute price tolerance; before this it never
            // reached the pricer (it used its 1e-6 default and the constant only fed the QLNet path).
            float volMin = 0f, volMax = 0f;
            if (_algo.Cfg.IvBracketFromSurface)
            {
                var equity = _algo.ToEquity(UnderlyingSymbol);
                if (_algo.IvSurfaceSsviRisk.TryGetValue(equity, out QuantConnect.Algorithm.CSharp.Core.Indicators.IIVSurface surface) &&
                    surface is QuantConnect.Algorithm.CSharp.Core.Indicators.IVSurfaceSSVI ssvi &&
                    ssvi.IsCalibrated && ssvi.HasParams(Contract))
                {
                    double sigmaSurface = ssvi.IV(Contract);
                    if (double.IsFinite(sigmaSurface) && sigmaSurface > 0.01)
                    {
                        double fraction = Math.Max(0.05, _algo.Cfg.IvBracketFraction);
                        volMin = (float)(sigmaSurface * (1.0 - fraction));
                        volMax = (float)(sigmaSurface * (1.0 + fraction));
                    }
                }
            }

            return _algo.pricer.IV(isCall, _s, k, T(), _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve,
                volMin: volMin, volMax: volMax, tol: (float)accuracy);
        }

        private double PricerDelta(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Delta(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerGamma(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Gamma(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerTheta(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Theta(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        private double PricerVega(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Vega(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        private double PricerSpeed(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Speed(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerGammaDecay(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.GammaDecay(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerGammaVol(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.GammaVol(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerThetaDecay(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.ThetaDecay(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        private double PricerVegaDecay(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.VegaDecay(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        private double PricerVanna(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Vanna(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve, dSpot: SpotBump(_s));
        }

        private double PricerVolga(double sigma, decimal? s = null, decimal? p = null, string yieldCurve = "YC")
        {
            double _s = (double)(s ?? _algo.MidPrice(UnderlyingSymbol));
            double _p = (double)(p ?? _algo.MidPrice(Contract.Symbol));
            return InvalidInputs(_p, _s, sigma) ? double.NaN : _algo.pricer.Volga(isCall, _s, k, T(), sigma, _p, GetCalcTimeUtc(), UnderlyingSymbol.Value, yieldCurve);
        }

        // ── SetIndependents — kept for callers that pre-warm spot before a greek call ─

        /// <summary>
        /// Optional pre-warming; spot override is honoured by passing s explicitly to
        /// the pricing wrappers. Volatility override is passed through via the cached greek calls.
        /// </summary>
        public void SetIndependents(decimal? spotUnderlyingPrice = null, decimal? spotPrice = null, double? volatility = null)
        {
            // When a spot override is provided we store it so DeltaXBpUSD etc. can pick it up.
            if (spotUnderlyingPrice != null) _overrideSpot = spotUnderlyingPrice;
            if (spotPrice != null)           _overrideContractPrice = spotPrice;

            // If a volatility is not given, back-solve it from the option price.
            if (volatility != null)
            {
                _overrideVol = volatility;
            }
            else if (spotPrice != null)
            {
                _overrideVol = IV(spotPrice, spotUnderlyingPrice, Accuracy);
            }
            else
            {
                _overrideVol = null;
            }
        }

        // Overrides set by SetIndependents; null means "use live market prices".
        private decimal? _overrideSpot;
        private decimal? _overrideContractPrice;
        private double?  _overrideVol;

        private decimal EffectiveSpot(decimal? s)            => s ?? _overrideSpot ?? _algo.MidPrice(UnderlyingSymbol);

        /// <summary>
        /// Contract price the model greeks are evaluated at. A live mid when one exists; otherwise
        /// intrinsic at the current spot.
        ///
        /// The pricer REJECTS a non-positive contract price outright (InvalidInputs), so with no
        /// quote every greek on the contract is NaN even when the IV is perfectly good — which is
        /// exactly the pre-market case: options do not quote before 09:30, equities do. The price is
        /// only a validity guard there (the model price is a function of S, K, T, sigma), so
        /// intrinsic is enough to let delta off the surface T-1 IV be computed at the 09:15 spot.
        /// </summary>
        private decimal EffectiveContractPrice(decimal? p)   => p ?? _overrideContractPrice ?? LiveOrModelContractPrice();

        private decimal LiveOrModelContractPrice()
        {
            decimal mid = _algo.MidPrice(Contract.Symbol);
            if (mid > 0) return mid;

            // Floor at a tick-ish value: intrinsic is 0 for an OTM contract and the guard is `> 0`.
            return Math.Max(Contract.GetIntrinsicValue(EffectiveSpot(null)), 0.01m);
        }

        // ── First-order greeks ───────────────────────────────────────────────────

        /// <summary>
        /// One request per (iv, spot, price) node fills EVERY greek at once: a utility order that touches
        /// delta/gamma/vega/theta/... paid one round trip per greek (~40 per contract, 5.6 ms each);
        /// this pays one. Falls back to the individual greek when the batch value is non-finite.
        /// </summary>
        private double FromBatch(int index, double volatility, Func<double> fallback)
        {
            if (!_algo.Cfg.PricerBatchGreeks) return fallback();
            double[] greeks = GreeksBatch(volatility, EffectiveSpot(null), EffectiveContractPrice(null));
            if (greeks == null || greeks.Length <= index || !double.IsFinite(greeks[index])) return fallback();
            return greeks[index];
        }

        private static class GreekIndex
        {
            public const int Delta = 0, Gamma = 1, Theta = 2, Vega = 3, Speed = 4, GammaDecay = 5,
                GammaVol = 6, ThetaDecay = 7, VegaDecay = 8, Vanna = 9, Volga = 10;
        }

        public double Delta(double volatility, decimal spot)
        {
            return DeltaCached(volatility, spot, EffectiveContractPrice(null));
        }

        public double Delta(double volatility) =>
            FromBatch(GreekIndex.Delta, volatility, () => DeltaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        /// <summary>
        /// Delta at an EXPLICIT spot and contract price, bypassing the sticky SetIndependents
        /// overrides. Those are set once and never cleared for the life of the cached instance
        /// (keyed symbol+date, purged only by ClearCache at the close), so a 09:15 pre-market hedge
        /// that used them would freeze that spot for every later delta of the day.
        /// </summary>
        public double Delta(double volatility, decimal spot, decimal price) =>
            DeltaCached(volatility, spot, price);

        public double DeltaXBpUSD(double volatility, decimal dS = 100) =>
            Delta(volatility) * (double)(EffectiveSpot(null) * dS * BP) * Multiplier;

        public double Gamma(double volatility, decimal spot)
        {
            return GammaCached(volatility, spot, EffectiveContractPrice(null));
        }

        public double Gamma(double volatility) =>
            FromBatch(GreekIndex.Gamma, volatility, () => GammaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        /// <summary>Calendar days per year, for the two time greeks below.</summary>
        private const double DaysPerYear = 365.0;

        /// <summary>
        /// Theta in USD per SHARE per CALENDAR DAY.
        ///
        /// The pricer returns dP/dt per YEAR: `get_theta_fd` divides the one-step price change by
        /// d_time = 1/365 of a year. Measured 2026-11-19 on S=K=100, 30d, 20 vol: the pricer returned
        /// -13.931 while the actual one-day price change was -0.03817 (= -13.931/365). Normalising at
        /// this boundary — the single place every consumer reads theta through (GreeksPlus,
        /// Position.ThetaTotal, the RISK line, the CSVs, the utility) — is what keeps the unit honest.
        /// A divisor at a call site would miss the batch path, which does not go through the single-greek path.
        /// </summary>
        public double Theta(double volatility, decimal spot)
        {
            return ThetaCached(volatility, spot, EffectiveContractPrice(null)) / DaysPerYear;
        }

        /// <summary>Theta per share per calendar day (see the overload above for the unit derivation).</summary>
        public double Theta(double volatility) =>
            FromBatch(GreekIndex.Theta, volatility, () => ThetaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null))) / DaysPerYear;

        public double Vega(double volatility) =>
            FromBatch(GreekIndex.Vega, volatility, () => VegaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        // ── Higher-order greeks ──────────────────────────────────────────────────

        /// <summary>dGamma/dS (Speed)</summary>
        public double DS3(double volatility) =>
            FromBatch(GreekIndex.Speed, volatility, () => SpeedCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        public double Speed(double volatility)
        {
            return DS3(volatility);
        }

        /// <summary>dGamma/dt per CALENDAR DAY (the pricer's rate is per year; see Theta above).</summary>
        public double GammaDecay(double volatility)
        {
            return FromBatch(GreekIndex.GammaDecay, volatility, () => GammaDecayCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)))
                   / DaysPerYear;
        }

        /// <summary>dGamma/dSigma</summary>
        public double DS2dIV(double volatility)
        {
            return FromBatch(GreekIndex.GammaVol, volatility, () => GammaVolCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));
        }

        /// <summary>
        /// dTheta/dt per CALENDAR DAY² — the pricer's (p_up - 2p_mid + p_down)/d_time² is per year²,
        /// so it is divided by 365² to stay dimensionally consistent with the daily Theta above.
        /// </summary>
        public double ThetaDecay(double volatility)
        {
            return FromBatch(GreekIndex.ThetaDecay, volatility, () => ThetaDecayCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)))
                   / (DaysPerYear * DaysPerYear);
        }

        /// <summary>dVega/dt (Veta) per CALENDAR DAY (the pricer's rate is per year; see Theta above).</summary>
        public double VegaDecay(double volatility)
        {
            return FromBatch(GreekIndex.VegaDecay, volatility, () => VegaDecayCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null))) / DaysPerYear;
        }

        /// <summary>dDelta/dSigma (Vanna)</summary>
        public double DDeltadIV(double volatility) =>
            FromBatch(GreekIndex.Vanna, volatility, () => VannaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        public double Vanna(double volatility)
        {
            return DDeltadIV(volatility);
        }

        /// <summary>dVega/dSigma (Volga / Vomma)</summary>
        public double DIV2(double volatility) =>
            FromBatch(GreekIndex.Volga, volatility, () => VolgaCached(volatility, EffectiveSpot(null), EffectiveContractPrice(null)));

        public double Volga(double volatility) => DIV2(volatility);

        // ── Misc ─────────────────────────────────────────────────────────────────

        public double Rho() => 0; // not implemented by the pricing engine

        /// <summary>Theoretical option price at a given IV.</summary>
        public double NPV(double iv, decimal? s = null) =>
            PricerPrice(iv, EffectiveSpot(s), EffectiveContractPrice(null));

        /// <summary>
        /// IVdS: how much IV changes per unit move in the underlying.
        /// Approximated as a central finite difference of PricerIV w.r.t. spot.
        /// </summary>
        public double IVdS(double volatility)
        {
            decimal s0   = EffectiveSpot(null);
            decimal p0   = EffectiveContractPrice(null);
            double  dS   = (double)s0 * 0.01;
            if (dS == 0) return 0;

            double ivPlus  = PricerIV(p0, s0 + (decimal)dS);
            double ivMinus = PricerIV(p0, s0 - (decimal)dS);
            return (ivPlus - ivMinus) / (2 * dS);
        }

        /// <summary>Vega component of Minimum Variance Delta.</summary>
        public double MVVega(double iv) => Vega(iv) * IVdS(iv);
    }
}
