using System;
using System.Collections.Generic;
using System.Linq;
using QuantConnect.Algorithm.CSharp.Core.Risk;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    public class PnLExplain
    {
        private readonly Position _position;
        private double positionQuantity;

        private readonly DateTime ts0;
        private GreeksPlus g0;

        /// <summary>
        /// Consider removing PL_ prefix from all properties
        /// </summary>
        public decimal PnLDeltaFillMid { get; internal set; }  // Bid/Ask difference to midpoint. Positive if we earned the spread.
        public decimal PnLFee { get; internal set; }
        public double PnLDeltaIVdS { get; internal set; }
        public double PnLDelta { get; internal set; }  // dS
        public double PnLGamma { get; internal set; }  // dS2
        public double PnLDeltaDecay { get; internal set; }  // dSdT
        public double PnLTheta { get; internal set; }  // dT
        public double PnLThetaDecay { get; internal set; }  // dT2
        public double PnLVega { get; internal set; }  // dIV
        public double PnLVanna { get; internal set; }  // dSdIV / dIVdS (change of Delta with IV / change of Vega with underlying price)
        public double PnLVegaDecay { get; internal set; }  // dIVdT
        public double PnLVolga { get; internal set; }  // dIV2, Vomma / Volga
        public double PnLRho { get; internal set; }  // dR ; sensitivity to interest rate
        public double PnLdS3 { get; internal set; }  // dS3
        public double PnLGammaDecay { get; internal set; }  // dS2dT
        public double PnLdGammaDIV { get; internal set; }  // dS2dIV
        public double PnLTotal { get; internal set; }  // total PnL
        public double PnLNetHedge { get; internal set; }  // total PnL minus PnLDelta
        public double PnLHedgingErrorDelta { get; internal set; }  // total PnL Total / PnL Delta - 1

        public PnLExplain(Position position)
        {
            _position = position;

            positionQuantity = (double)(position.Quantity * position.Multiplier);  // Q over lifetime of position
            ts0 = position.Trade0.Ts0;

            // Both legs of the round trip: the entry (Trade0) AND the exit (Trade1). Only Trade0 was
            // counted before, so a rolled book lost half its spread capture and half its commission
            // — the two costs the attribution exists to expose. A chain of three trades is two
            // round trips, i.e. two PnLExplain objects, each covering one period.
            PnLDeltaFillMid = FillVsMid(position.Trade0);
            PnLFee = position.Trade0.Fee;
            if (position.Trade1 != null)
            {
                PnLDeltaFillMid += FillVsMid(position.Trade1);
                PnLFee += position.Trade1.Fee;
            }

            //        # missed negative carry cost (interest payments). Not Greeks related though. Goes elsewhere.
            //        # Missing changes in Correlation leading to portfolio valuation differences.
        }

        /// <summary>Spread captured on one fill: |qty| x (mid - fill), signed by the trade side.</summary>
        private static decimal FillVsMid(Trade trade) =>
            Math.Abs(trade.Quantity * trade.Multiplier) * trade.Delta2MidFill;

        private static decimal DS(decimal s1, decimal s0) => s1 - s0;
        private static double DT(DateTime ts1, DateTime ts0) => (ts1 - ts0).TotalSeconds / 86400;
        private static double DIV(double iv1, double iv0) => (iv1 == 0 || iv0 == 0) ? 0 : iv1 - iv0;  // On expiration IV appears to be returned as zero. shouln't use that.
        private static double DR(double r1, double r0) => r1 - r0;
        private static decimal DIVdS(decimal iVdS1, decimal iVdS0) => iVdS1 - iVdS0;

        /// <summary>
        /// Recompute the full cumulative attribution from the position's snapshot history.
        ///
        /// This is deliberately stateless. A Position can be replaced on a fill, which used to
        /// discard the incremental `_prev` state and leave every component at zero for the rest of
        /// the life. Walking the (small) snapshot history on each call is cheap compared with a
        /// silently empty attribution, and the observation writer diffs successive results to get
        /// the interval PnL.
        /// </summary>
        public PnLExplain Update(List<PositionSnap> snaps)
        {
            positionQuantity = (double)(_position.Quantity * _position.Multiplier);

            PnLDeltaIVdS = 0;
            PnLVanna = 0;
            PnLVega = 0;
            PnLVegaDecay = 0;
            PnLVolga = 0;
            PnLDelta = 0;
            PnLGamma = 0;
            PnLDeltaDecay = 0;
            PnLTheta = 0;
            PnLThetaDecay = 0;
            PnLdS3 = 0;
            PnLGammaDecay = 0;
            PnLdGammaDIV = 0;
            PnLRho = 0;

            DateTime ts1 = snaps.Count == 0 ? ts0 : snaps.Max(s => s.Ts0);
            PositionSnap prev = null;
            foreach (var snap in snaps.Where(s => s.Ts0 >= ts0 && s.Ts0 <= ts1).OrderBy(s => s.Ts0))
            {
                if (prev == null)
                {
                    prev = snap;
                    continue;
                }
                if (snap.Ts0 <= prev.Ts0) continue;

                g0 = prev.Greeks;
                double dS = (double)DS(snap.Mid0Underlying, prev.Mid0Underlying);
                double dT = DT(snap.Ts0, prev.Ts0);
                double dIV = DIV(snap.IVMid0, prev.IVMid0);
                double dIVdS = (double)DIVdS(snap.SurfaceIVdS, prev.SurfaceIVdS);
                double dR = DR(0, 0);

                PnLDeltaIVdS += positionQuantity * g0.Vega * dIVdS * dS;
                PnLVanna += positionQuantity * g0.DDeltadIV * dIV * dS;
                PnLVega += positionQuantity * g0.Vega * dIV;
                PnLVegaDecay += positionQuantity * g0.VegaDecay * dIV * dT;
                PnLVolga += positionQuantity * 0.5 * g0.DIV2 * Math.Pow(dIV, 2);
                PnLDelta += positionQuantity * g0.Delta * dS;
                PnLGamma += positionQuantity * 0.5 * g0.Gamma * Math.Pow(dS, 2);
                PnLDeltaDecay += positionQuantity * g0.DeltaDecay * dS * dT;
                PnLTheta += positionQuantity * g0.Theta * dT;
                PnLThetaDecay += positionQuantity * 0.5 * g0.ThetaDecay * Math.Pow(dT, 2);
                PnLdS3 += positionQuantity * (1.0 / 6.0) * g0.DS3 * Math.Pow(dS, 3);
                PnLGammaDecay += positionQuantity * 0.5 * g0.GammaDecay * dT * Math.Pow(dS, 2);
                PnLdGammaDIV += positionQuantity * 0.5 * g0.DS2dIV * dIV * Math.Pow(dS, 2);
                PnLRho += positionQuantity * g0.Rho * dR;

                prev = snap;
            }

            PnLTotal =
                (double)PnLDeltaFillMid + (double)PnLFee +
                PnLDelta + PnLGamma + PnLDeltaDecay + PnLVanna + PnLdS3 + PnLGammaDecay + PnLdGammaDIV +
                PnLTheta + PnLThetaDecay +
                PnLVega + PnLVegaDecay + PnLVolga +
                PnLRho;
            PnLNetHedge = PnLTotal - PnLDelta;
            // PnLHedgingErrorDelta omitted: it divides by PnLDelta, which is ~0 on a hedged book,
            // so it reported inf/NaN rather than an error. The residual vs actual PnL replaces it.
            return this;
        }
    }
}
