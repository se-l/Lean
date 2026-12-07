using System;
using System.Collections.Concurrent;
using System.Linq;

namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Which greeks a GREEKS request needs. Bit i corresponds to position i of the pricer's fixed reply
    /// order (delta, gamma, theta, vega, speed, gamma_decay, gamma_vol, theta_decay, vega_decay, vanna,
    /// volga). The server computes only the masked entries and leaves the rest NaN.
    ///
    /// Why: every masked entry is a separate finite-difference grid solve, and the batch used to run all
    /// eleven unconditionally — ~1.19M solves for an AMAT backtest that only ever read four. Anything the
    /// mask excludes falls back to the single-greek call in <c>OptionContractWrap.FromBatch</c>, so a
    /// narrower mask trades round trips for compute rather than breaking a caller.
    /// </summary>
    public static class GreekMask
    {
        public const ushort Delta = 1 << 0;
        public const ushort Gamma = 1 << 1;
        public const ushort Theta = 1 << 2;
        public const ushort Vega = 1 << 3;
        public const ushort Speed = 1 << 4;
        public const ushort GammaDecay = 1 << 5;
        public const ushort GammaVol = 1 << 6;
        public const ushort ThetaDecay = 1 << 7;
        public const ushort VegaDecay = 1 << 8;
        public const ushort Vanna = 1 << 9;
        public const ushort Volga = 1 << 10;

        public const ushort All = 0x07FF;

        /// <summary>The four the earnings utility actually reads: target holdings, gamma, equity position, risk.</summary>
        public const ushort Utility = Delta | Gamma | Theta | Vega;

        private static readonly ConcurrentDictionary<string, ushort> _parsed = new();

        /// <summary>
        /// Parses a comma/semicolon separated list ("delta,gamma,theta,vega") or a numeric mask. An empty
        /// or unparseable value means <see cref="All"/>: a typo must never silently starving the algo of
        /// the greeks its risk terms read.
        /// </summary>
        public static ushort Parse(string names)
        {
            if (string.IsNullOrWhiteSpace(names)) return All;
            return _parsed.GetOrAdd(names, key =>
            {
                if (ushort.TryParse(key.Trim(), out ushort numeric)) return numeric;

                ushort mask = 0;
                foreach (string raw in key.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    mask |= raw.Trim().ToLowerInvariant() switch
                    {
                        "delta" => Delta,
                        "gamma" => Gamma,
                        "theta" => Theta,
                        "vega" => Vega,
                        "speed" => Speed,
                        "gammadecay" or "gamma_decay" => GammaDecay,
                        "gammavol" or "gamma_vol" => GammaVol,
                        "thetadecay" or "theta_decay" => ThetaDecay,
                        "vegadecay" or "vega_decay" => VegaDecay,
                        "vanna" => Vanna,
                        "volga" => Volga,
                        "all" => All,
                        _ => (ushort)0,
                    };
                }
                return mask == 0 ? All : mask;
            });
        }
    }
}
