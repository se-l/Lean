
using QuantConnect.Securities;
using System;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    // Interface to get real-time greeks, as well as snapshots as of request time for different security types, option & equity.
    public class GreeksPlus
    {
        private readonly Foundations _algo;
        public Security Security { get; internal set; }
        public OptionContractWrap? OCW;
        private double? _iV;
        private double? _hV;
        private double? _nPV;
        private double? _iVdS;
        private int? _dte;

        private double? _delta;
        private double? _gamma;
        private double? _deltaDecay;
        private double? _dS3;
        private double? _gammaDecay;
        private double? _dGammaDIV;
        private double? _theta;
        private double? _thetaDecay;
        private double? _vega;
        private double? _dSdIV;
        private double? _vegaDecay;
        private double? _dIV2;
        private double? _rho;

        // Non-Greeks
        public double HV { get => _hV ?? (double)OCW.HistoricalVolatility(); }
        public double IV
        {
            get
            {
                if (_iV != null && _iV != 0) return (double)_iV;
                _iV = _algo.MidIVSsviRisk(Security.Symbol);
                return _iV ?? double.NaN;
            }
        }

        /// Returns the SSVI surface IV for this contract, or null if unavailable/invalid.
        private double? SurfaceIV()
        {
            Option contract = OCW?.Contract;
            if (contract == null) return null;
            if (!_algo.IvSurfaceSsviRisk.TryGetValue(_algo.ToEquity(contract), out var surface)) return null;
            return surface.TryGetIV(contract, out double iv) ? iv : null;
        }

        public double NPV { get => _nPV ?? OCW.NPV(IV); }  // theoretical price
        public double IVdS { get => _iVdS ?? OCW.IVdS(IV); }
        public int DTE { get => _dte ?? OCW.DaysToExpiration(); }

        // Greeks. 1st order followed by dS, dT, dIV. Then 3rd at end.
        // dS
        public double Delta { get => _delta ?? OCW.Delta(IV); }  // dP ; sensitivity to underlying price}
        public double Gamma { get => _gamma ?? OCW.Gamma(IV); }  // dP2
        public double DeltaDecay => _deltaDecay ?? 0; // OCW.DeltaDecay(IV); }  // dPdT
        public double DDeltadIV { get => _dSdIV ?? OCW.DDeltadIV(IV); }  // dVegadP ; Vanna
        public double Vanna { get => DDeltadIV; }
        // dT
        public double Theta { get => _theta ?? OCW.Theta(IV); }  // dT ; sensitivity to time
        public double ThetaDecay { get => _thetaDecay ?? OCW.ThetaDecay(IV); }  // dT2
        // dIV
        public double Vega { get => _vega ?? OCW.Vega(IV); }  // dIV ; sensitivity to volatility
        // Vanna - above in delta
        public double VegaDecay { get => _vegaDecay ?? OCW.VegaDecay(IV); }  // dIVdT
        public double DIV2 { get => _dIV2 ?? OCW.DIV2(IV); }  // Vomma / Volga
        // dR
        public double Rho { get => _rho ?? OCW.Rho(); }  // dR ; sensitivity to interest rate

        // 3rd order
        public double DS3 { get => _dS3 ?? OCW.DS3(IV); }  // dP3
        public double GammaDecay { get => _gammaDecay ?? OCW.GammaDecay(IV); }  // dP2dT
        public double DS2dIV { get => _dGammaDIV ?? OCW.DS2dIV(IV); }  // dP2dIV

        public void SetIV(double iV)
        {
            _iV = iV;
        }

        public GreeksPlus(Foundations algo, OptionContractWrap ocw)
        {
            _algo = algo;
            Security = ocw.Contract;
            OCW = ocw;
        }

        /// <summary>
        /// Equity GreeksPlus
        /// </summary>
        public GreeksPlus(Foundations algo, Security security)
        {
            if (security.Type != SecurityType.Equity)
            {
                throw new System.NotImplementedException();
            }
            _algo = algo;
            Security = security;
            _iV = 0;
            _hV = (double)Security.VolatilityModel.Volatility;
            _nPV = 0;
            _iVdS = 0;
            _dte = 0;

            _delta = 1;
            _gamma = 0;
            _deltaDecay = 0;
            _dSdIV = 0;

            _theta = 0;
            _thetaDecay = 0;

            _vega = 0;
            _vegaDecay = 0;
            _dIV2 = 0;

            _rho = 0;

            _dS3 = 0;
            _gammaDecay = 0;
            _dGammaDIV = 0;
        }

        public GreeksPlus Snap(decimal spotUnderlying, decimal priceContract, double volatility)
        {
            if (spotUnderlying > 0 && priceContract > 0 && volatility > 0)
            {
                OCW.SetIndependents(spotUnderlying, priceContract, volatility);
                return Snap(volatility);    
            }
            return Snap();
        }

        public GreeksPlus Snap()
        {
            return Snap(null);            
        }

        private GreeksPlus Snap(double? volatility = null)
        {
            if (Security.Type == SecurityType.Option && Security.Symbol.ID.Date <= _algo.Time.Date - TimeSpan.FromDays(1))
            {
                SnapExpired();
                return this;
            }
            _iV = volatility ?? IV;
            _hV = HV;
            _nPV = NPV;
            _iVdS = IVdS;
            _dte = DTE;

            // Snapshot only the greeks the configured batch actually carries. Every masked-out greek
            // falls back to its OWN single FD solve in OptionContractWrap.FromBatch, so the old
            // unconditional snap turned one GREEKS call into one call plus seven singles — per position,
            // on every GetGreeks1(). That is where the per-slice greek count was going (AMAT run
            // 2026-11-19: 72 greeks/slice against a mask of four).
            // Attribution wants the full set (the higher-order PnL terms read vanna, volga, the decays,
            // speed and color); everything else wants the cheap four. One switch, so a run that reads
            // pnl_vanna does not silently get zeroes.
            ushort mask = _algo.Cfg.PnLExplainGreeks ? GreekMask.All : GreekMask.Parse(_algo.Cfg.PricerGreekMask);

            _delta = (mask & GreekMask.Delta) != 0 ? Delta : 0;
            _gamma = (mask & GreekMask.Gamma) != 0 ? Gamma : 0;
            _deltaDecay = 0;                                                    // not implemented
            _dSdIV = (mask & GreekMask.Vanna) != 0 ? DDeltadIV : 0;             // Vanna

            _theta = (mask & GreekMask.Theta) != 0 ? Theta : 0;
            _thetaDecay = (mask & GreekMask.ThetaDecay) != 0 ? ThetaDecay : 0;

            _vega = (mask & GreekMask.Vega) != 0 ? Vega : 0;
            _vegaDecay = (mask & GreekMask.VegaDecay) != 0 ? VegaDecay : 0;
            _dIV2 = (mask & GreekMask.Volga) != 0 ? DIV2 : 0;                   // Volga

            _rho = 0;                                                           // not implemented

            _dS3 = (mask & GreekMask.Speed) != 0 ? DS3 : 0;                     // Speed
            _gammaDecay = (mask & GreekMask.GammaDecay) != 0 ? GammaDecay : 0;
            _dGammaDIV = (mask & GreekMask.GammaVol) != 0 ? DS2dIV : 0;         // GammaVol

            return this;
        }

        public void SnapExpired()
        {
            _iV = 0;
            _hV = HV;
            _nPV = 0;
            _iVdS = 0;
            _dte = 0;

            _delta = 0;
            _gamma = 0;
            _deltaDecay = 0;
            _dSdIV = 0;

            _theta = 0;
            _thetaDecay = 0;

            _vega = 0;
            _vegaDecay = 0;
            _dIV2 = 0;

            _rho = 0;

            _dS3 = 0;
            _gammaDecay = 0;
            _dGammaDIV = 0;
        }
    }
}
