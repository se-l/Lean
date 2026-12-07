/*
 * PricerEnvProvider — resolves the price-of-cash bundle (rates + dividends) for the
 * in-process Rust pricing pool, replicating the old pricer enrichment:
 *
 *   rates:   get_last_zero_curve(calc_date, ticker, -14) — the calibrated per-ticker curve
 *            ({DataFolder}/alternative/interest-rate/usa/daily/{TICKER}-{yyyymmdd}.csv,
 *            Version >= 2) within the 14-day walk-back, else the generic treasury curve
 *            (bill rates ∪ bootstrapped par yields), walking back up to 180 days.
 *            Reuses MoneynessForward's loader — the same curve the mny-fwd reconciliation
 *            already validates.
 *   divs:    {DataFolder}/equity/usa/dividends/{TICKER}.csv through today plus the forward-
 *            fill forecast (DividendManager.jl get_dividends + forecast_dividends), with
 *            tᵢ = ((ex_date − calc_date).days + 1) / 365  (DividendManager.jl:762).
 *
 * The bundle is resolved and cached once per (ticker, calc date); the Rust C ABI receives
 * the float32 arrays directly.
 */
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public static class PricerEnvProvider
    {
        private static readonly ConcurrentDictionary<(string ticker, DateTime date), EnvData> Envs = new();

        /// <summary>Resolved curve + dividend arrays for the Rust pricing pool.</summary>
        public sealed class EnvData
        {
            public readonly float[] Times;
            public readonly float[] Rates;
            public readonly float[] Amounts;
            public readonly float[] DivTimes;

            public EnvData(float[] times, float[] rates, float[] amounts, float[] divTimes)
            {
                Times = times;
                Rates = rates;
                Amounts = amounts;
                DivTimes = divTimes;
            }
        }

        /// <summary>Resolved curve + dividend arrays, cached per (ticker, calc date).</summary>
        public static EnvData GetEnv(string ticker, DateTime calcDate)
        {
            var key = (ticker.ToUpperInvariant(), calcDate);
            return Envs.GetOrAdd(key, k => BuildEnv(k.Item1, k.Item2));
        }

        private static EnvData BuildEnv(string ticker, DateTime calcDate)
        {
            var upper = ticker.ToUpperInvariant();

            // Rates: the MoneynessForward loader is the reconciled replica of the old
            // pricer's curve path, so a divergent curve would already have failed the
            // mny-fwd probe.
            var (times, rates) = MoneynessForward.CurveForEnv(upper, calcDate);

            // Dividends: replicate get_dividend_amount_times(ticker, calc_date)
            // = get_dividends(ticker, calc_date, Date(2030,1,1)) then tᵢ = ((ex − calc).days + 1)/365.
            var divs = new DividendManager().GetDividends(upper, calcDate, new DateTime(2030, 1, 1));
            var amounts = new List<float>();
            var divTimes = new List<float>();
            foreach (var d in divs.OrderBy(d => d.ExDate))
            {
                var tDiv = (float)((d.ExDate.Date - calcDate).Days + 1) / 365f;
                if (tDiv <= 0f) continue;   // ex-date before calc date has no time leg
                amounts.Add((float)d.Amount);
                divTimes.Add(tDiv);
            }

            return new EnvData(times, rates, amounts.ToArray(), divTimes.ToArray());
        }
    }
}
