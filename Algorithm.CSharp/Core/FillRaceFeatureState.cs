using System;
using System.Collections.Generic;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Online state for the equity+action FillRace feature family. It mirrors the
    /// Julia reference implementation (FillRace.jl) one-for-one so a model trained
    /// offline can be evaluated in Lean without a Julia runtime or IPC.
    ///
    /// Feed accepted quote and trade ticks in timestamp order via UpdateQuote /
    /// UpdateTrade, then call Compute(side, aggr, todMin, timeToCloseMin). Positive
    /// side is a buy hedge. The returned array is in CanonicalFeatureNames order:
    /// 59 equity features followed by 6 action features.
    /// </summary>
    public sealed class FillRaceFeatureState
    {
        // Feature schema in canonical order (must match Julia FEATURES_EQUITY + FEATURES_ACTION).
        public static readonly string[] EquityFeatureNames = new[]
        {
            "obi", "obi_fast", "obi_z", "obi_dz30",
            "micro_dev", "micro_vel_5", "micro_vel_30",
            "ofi_1", "ofi_5", "ofi_30",
            "size_imb_log",
            "quote_churn_5", "quote_churn_30", "quote_age_s",
            "spread_bps", "spread_ticks", "spread_z", "top_size_z",
            "touch_size_ratio",
            "tfi_1", "tfi_5", "tfi_15", "tfi_30", "tfi_60", "tfi_120", "tfi_300",
            "tcount_1", "tcount_5", "tcount_15", "tcount_30", "tcount_60", "tcount_300",
            "tcount_burst_5_60", "tcount_burst_30_300",
            "tsize_ratio_5_300", "tsize_ratio_60_300",
            "trade_run", "last_trade_size_ratio",
            "vwap_dev_30", "vwap_dev_60", "vwap_dev_300",
            "trade_age_s",
            "vol_burst_5_300", "vol_burst_30_300",
            "ret_1", "ret_5", "ret_15", "ret_30", "ret_60", "ret_120", "ret_300",
            "rv_1", "rv_5", "rv_15", "rv_60", "rv_300", "rv_ratio_15_300",
            "tod_min", "time_to_close_min",
        };
        public static readonly string[] ActionFeatureNames = new[]
        {
            "aggr", "price_cost_bp", "distance_from_touch_ticks", "at_touch",
            "queue_penalty", "side_feature",
        };
        public static readonly string[] CanonicalFeatureNames = Concat(EquityFeatureNames, ActionFeatureNames);
        public const int NumFeatures = 59 + 6;

        private const double LN2 = 0.6931471805599453;
        private const double TauFast = 5.0;
        private const double TauSlow = 300.0;
        private const double LambdaFast = LN2 / TauFast;
        private const double LambdaSlow = LN2 / TauSlow;
        private const double HorizonKeepSeconds = 900.0;

        private struct QuoteSnap
        {
            public long Idx;
            public double T, Bid, Ask, Qb, Qa, Mid, Spread, Obi, Micro, MicroRel;
            public double Ewf, ZObi, ZSpr, ZSize, SizeBase, POfiPrev, POfiNext, PRv;
        }

        private struct TradeSnap
        {
            public double T, Price, Size, Sign, Run;
            public double AbsBefore, AbsAfter, SgnBefore, SgnAfter, DolBefore, DolAfter;
        }

        private readonly List<QuoteSnap> _quotes = new List<QuoteSnap>(2048);
        private readonly List<TradeSnap> _trades = new List<TradeSnap>(4096);
        private long _quoteIdx;
        private double _ewf, _ews, _ews2, _sws, _sws2, _sew, _sew2;
        private double _rvCum;
        private double _cumAbs, _cumSgn, _cumDol;
        private long _cumCnt;
        private double _lastSign, _lastSgn, _run;

        private static double Log1p(double x) => Math.Log(1.0 + x);

        public int QuoteCount => _quotes.Count;
        public int TradeCount => _trades.Count;
        public bool HasQuote => _quotes.Count > 0;
        public double Bid => _quotes.Count > 0 ? _quotes[_quotes.Count - 1].Bid : 0.0;
        public double Ask => _quotes.Count > 0 ? _quotes[_quotes.Count - 1].Ask : 0.0;
        public double Mid => _quotes.Count > 0 ? _quotes[_quotes.Count - 1].Mid : 0.0;
        public double Spread => _quotes.Count > 0 ? _quotes[_quotes.Count - 1].Spread : 0.0;
        public double LatestT
        {
            get
            {
                double t = double.NegativeInfinity;
                if (_quotes.Count > 0) t = Math.Max(t, _quotes[_quotes.Count - 1].T);
                if (_trades.Count > 0) t = Math.Max(t, _trades[_trades.Count - 1].T);
                return t;
            }
        }

        public void Reset()
        {
            _quotes.Clear();
            _trades.Clear();
            _quoteIdx = 0;
            _ewf = _ews = _ews2 = _sws = _sws2 = _sew = _sew2 = _rvCum = 0.0;
            _cumAbs = _cumSgn = _cumDol = 0.0;
            _cumCnt = 0;
            _lastSign = _lastSgn = _run = 0.0;
        }

        /// <summary>Update with an accepted BBO quote tick. Prices are dollars, sizes shares.</summary>
        public void UpdateQuote(double tSec, double bid, double ask, double bidSize, double askSize)
        {
            if (bid <= 0 || ask <= bid || bidSize <= 0 || askSize <= 0) return;
            double mid = (bid + ask) * 0.5;
            double spread = ask - bid;
            double den = bidSize + askSize;
            double obi = den > 0 ? (bidSize - askSize) / den : 0.0;
            double micro = den > 0 ? (bid * askSize + ask * bidSize) / den : mid;
            double microRel = spread > 0 ? (micro - mid) / spread : 0.0;
            double slog = Log1p(bidSize + askSize);

            bool first = _quotes.Count == 0;
            QuoteSnap prev = first ? default : _quotes[_quotes.Count - 1];
            if (first)
            {
                _ewf = obi;
                _ews = obi; _ews2 = obi * obi;
                _sws = spread; _sws2 = spread * spread;
                _sew = slog; _sew2 = slog * slog;
            }
            else
            {
                double dt = Math.Max(tSec - prev.T, 0.0);
                double wf = Math.Exp(-LambdaFast * dt);
                double ws = Math.Exp(-LambdaSlow * dt);
                _ewf = wf * _ewf + (1.0 - wf) * obi;
                _ews = ws * _ews + (1.0 - ws) * obi;
                _ews2 = ws * _ews2 + (1.0 - ws) * obi * obi;
                _sws = ws * _sws + (1.0 - ws) * spread;
                _sws2 = ws * _sws2 + (1.0 - ws) * spread * spread;
                _sew = ws * _sew + (1.0 - ws) * slog;
                _sew2 = ws * _sew2 + (1.0 - ws) * slog * slog;
            }

            double zObi = (_ewf - _ews) / Math.Sqrt(Math.Max(_ews2 - _ews * _ews, 1e-6));
            double zSpr = (spread - _sws) / Math.Sqrt(Math.Max(_sws2 - _sws * _sws, 1e-9));
            double zSize = (slog - _sew) / Math.Sqrt(Math.Max(_sew2 - _sew * _sew, 1e-6));
            double sizeBase = Math.Max(Math.Exp(_sew) - 1.0, 1.0);

            double ofi = 0.0;
            if (!first)
            {
                double bidTerm = bid > prev.Bid ? bidSize : (Math.Abs(bid - prev.Bid) < 1e-12 ? bidSize - prev.Qb : -prev.Qb);
                double askTerm = ask < prev.Ask ? askSize : (Math.Abs(ask - prev.Ask) < 1e-12 ? -(askSize - prev.Qa) : -prev.Qa);
                ofi = bidTerm + askTerm;
            }
            double prevCum = first ? 0.0 : prev.POfiNext;
            double pOfiPrev = prevCum;
            double pOfiNext = prevCum + ofi;

            double pRv = _rvCum; // p_rv[i] = squared log changes through i-1
            if (!first && prev.Mid > 0 && mid > 0)
            {
                double lr = Math.Log(mid / prev.Mid);
                _rvCum += lr * lr;
            }

            _quoteIdx++;
            var q = new QuoteSnap
            {
                Idx = _quoteIdx, T = tSec, Bid = bid, Ask = ask, Qb = bidSize, Qa = askSize,
                Mid = mid, Spread = spread, Obi = obi, Micro = micro, MicroRel = microRel,
                Ewf = _ewf, ZObi = zObi, ZSpr = zSpr, ZSize = zSize, SizeBase = sizeBase,
                POfiPrev = pOfiPrev, POfiNext = pOfiNext, PRv = pRv
            };
            _quotes.Add(q);
            PruneQuotes(tSec);
        }

        /// <summary>Update with an accepted trade print (price dollars, size shares).</summary>
        public void UpdateTrade(double tSec, double price, double size)
        {
            if (size <= 0 || price <= 0) return;
            if (_quotes.Count == 0) return; // no quote yet: cannot sign; pre-open prints are ignored
            QuoteSnap q = _quotes[_quotes.Count - 1];
            double s = price <= q.Bid ? -1.0 : price >= q.Ask ? 1.0 :
                       price < q.Mid ? -1.0 : price > q.Mid ? 1.0 : _lastSign;
            if (s != 0.0)
            {
                if (s == _lastSgn) _run += 1.0;
                else { _run = 1.0; _lastSgn = s; }
                _lastSign = s;
            }

            var tr = new TradeSnap
            {
                T = tSec, Price = price, Size = size, Sign = s, Run = _run,
                AbsBefore = _cumAbs, SgnBefore = _cumSgn, DolBefore = _cumDol
            };
            _cumAbs += size;
            _cumSgn += s * size;
            _cumDol += price * size;
            _cumCnt++;
            tr.AbsAfter = _cumAbs; tr.SgnAfter = _cumSgn; tr.DolAfter = _cumDol;
            _trades.Add(tr);
            PruneTrades(tSec);
        }

        private void PruneQuotes(double now)
        {
            int n = _quotes.Count;
            if (n < 512) return;
            double cutoff = now - HorizonKeepSeconds;
            int k = 0;
            while (k < n && _quotes[k].T < cutoff) k++;
            if (k > 256) _quotes.RemoveRange(0, k);
        }

        private void PruneTrades(double now)
        {
            int n = _trades.Count;
            if (n < 1024) return;
            double cutoff = now - HorizonKeepSeconds;
            int k = 0;
            while (k < n && _trades[k].T < cutoff) k++;
            if (k > 512) _trades.RemoveRange(0, k);
        }

        private int QuoteIndexAt(double t)
        {
            // last quote with T <= t, clamped to the first retained quote (Julia clamp 1).
            int n = _quotes.Count;
            if (n == 0) return -1;
            int lo = 0, hi = n - 1, ans = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_quotes[mid].T <= t) { ans = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return ans < 0 ? 0 : ans;
        }

        private int TradeIndexAt(double t)
        {
            int n = _trades.Count;
            int lo = 0, hi = n - 1, ans = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (_trades[mid].T <= t) { ans = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return ans;
        }

        private int TradeLowerBound(double t)
        {
            int n = _trades.Count;
            int lo = 0, hi = n, ans = n;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (_trades[mid].T >= t) { ans = mid; hi = mid; }
                else lo = mid + 1;
            }
            return ans;
        }

        private struct TradeAgg
        {
            public double Abs, Sgn, Dol;
            public int Count;
            public double MeanSize => Count > 0 ? Abs / Count : 0.0;
            public double Vwap => Abs > 0 ? Dol / Abs : 0.0;
        }

        private TradeAgg TradeWindow(double ts, double w)
        {
            int kt = TradeIndexAt(ts);
            if (kt < 0) return default;
            int lo = TradeLowerBound(ts - w);
            if (lo > kt) return default;
            TradeSnap a = _trades[lo];
            TradeSnap b = _trades[kt];
            return new TradeAgg
            {
                Abs = b.AbsAfter - a.AbsBefore,
                Sgn = b.SgnAfter - a.SgnBefore,
                Dol = b.DolAfter - a.DolBefore,
                Count = kt - lo + 1
            };
        }

        /// <summary>
        /// Compute the canonical 65-feature vector. side: +1 buy, -1 sell; aggr: aggressiveness
        /// level in [0,1] (0 joins the touch, 0.5 is mid, 1 is the far touch).
        /// </summary>
        public double[] Compute(double ts, double side, double aggr, double todMin, double timeToCloseMin)
        {
            var x = new double[NumFeatures];
            int n = _quotes.Count;
            if (n == 0) return x;
            int j0 = n - 1;
            QuoteSnap cur = _quotes[j0];
            QuoteSnap q1 = _quotes[QuoteIndexAt(ts - 1.0)];
            QuoteSnap q5 = _quotes[QuoteIndexAt(ts - 5.0)];
            QuoteSnap q15 = _quotes[QuoteIndexAt(ts - 15.0)];
            QuoteSnap q30 = _quotes[QuoteIndexAt(ts - 30.0)];
            QuoteSnap q60 = _quotes[QuoteIndexAt(ts - 60.0)];
            QuoteSnap q120 = _quotes[QuoteIndexAt(ts - 120.0)];
            QuoteSnap q300 = _quotes[QuoteIndexAt(ts - 300.0)];
            double fs = -side;
            double b = cur.Bid, a = cur.Ask, md = cur.Mid, s = cur.Spread;
            int p = 0;

            x[p++] = fs * cur.Obi;
            x[p++] = fs * cur.Ewf;
            x[p++] = fs * cur.ZObi;
            x[p++] = fs * (cur.ZObi - q30.ZObi);
            x[p++] = s > 0 ? fs * (cur.Micro - md) / s : 0.0;
            x[p++] = s > 0 ? fs * (cur.MicroRel - q5.MicroRel) : 0.0;
            x[p++] = s > 0 ? fs * (cur.MicroRel - q30.MicroRel) : 0.0;
            double denomSz = Math.Max(cur.SizeBase, 1.0);
            x[p++] = fs * (cur.POfiNext - q1.POfiPrev) / denomSz;
            x[p++] = fs * (cur.POfiNext - q5.POfiPrev) / denomSz;
            x[p++] = fs * (cur.POfiNext - q30.POfiPrev) / denomSz;
            x[p++] = fs * Math.Log((cur.Qb + 1.0) / (cur.Qa + 1.0));
            x[p++] = Log1p((double)(cur.Idx - q5.Idx));
            x[p++] = Log1p((double)(cur.Idx - q30.Idx));
            x[p++] = ts - cur.T;
            x[p++] = 1e4 * s / md;
            x[p++] = s / 0.01;
            x[p++] = cur.ZSpr;
            x[p++] = cur.ZSize;

            TradeAgg t60 = TradeWindow(ts, 60.0);
            double meanSz60 = t60.MeanSize;
            double passiveSz = side > 0 ? cur.Qb : cur.Qa;
            x[p++] = Log1p(passiveSz / Math.Max(meanSz60, 1.0));

            double[] tfiW = { 1, 5, 15, 30, 60, 120, 300 };
            double[] tcW = { 1, 5, 15, 30, 60, 300 };
            double[] tfiAbs = new double[7];
            TradeAgg[] tfiAgg = new TradeAgg[7];
            for (int i = 0; i < 7; i++)
            {
                var ag = TradeWindow(ts, tfiW[i]);
                tfiAgg[i] = ag;
                tfiAbs[i] = ag.Abs;
                x[p++] = ag.Abs > 0 ? fs * ag.Sgn / ag.Abs : 0.0;
            }
            double[] cnt = new double[6];
            for (int i = 0; i < 6; i++)
            {
                var ag = TradeWindow(ts, tcW[i]);
                cnt[i] = ag.Count;
                x[p++] = Log1p(ag.Count);
            }
            double c1 = cnt[0], c5 = cnt[1], c15 = cnt[2], c30 = cnt[3], c60 = cnt[4], c300 = cnt[5];
            x[p++] = Math.Log((c5 / 5.0 + 0.01) / (c60 / 60.0 + 0.01));
            x[p++] = Math.Log((c30 / 30.0 + 0.01) / (c300 / 300.0 + 0.01));
            double abs5 = tfiAbs[1], abs30 = tfiAbs[3], abs60 = tfiAbs[4], abs300 = tfiAbs[6];
            double m5 = c5 > 0 ? abs5 / c5 : 0.0;
            double m60 = c60 > 0 ? abs60 / c60 : 0.0;
            double m300 = c300 > 0 ? abs300 / c300 : 0.0;
            x[p++] = Math.Log((m5 + 1.0) / (m300 + 1.0));
            x[p++] = Math.Log((m60 + 1.0) / (m300 + 1.0));
            int kt = TradeIndexAt(ts);
            if (kt >= 0)
            {
                TradeSnap last = _trades[kt];
                x[p++] = fs * last.Sign * Log1p(last.Run);
                x[p++] = Log1p(last.Size / Math.Max(m60, 1.0));
            }
            else
            {
                x[p++] = 0.0;
                x[p++] = 0.0;
            }
            double[] vwW = { 30, 60, 300 };
            for (int i = 0; i < 3; i++)
            {
                var ag = TradeWindow(ts, vwW[i]);
                double vwap = ag.Vwap;
                x[p++] = vwap > 0 ? fs * 1e4 * Math.Log(md / vwap) : 0.0;
            }
            if (kt >= 0)
            {
                TradeSnap last = _trades[kt];
                x[p++] = Math.Min(ts - last.T, 300.0);
            }
            else x[p++] = 300.0;
            x[p++] = Math.Log((abs5 / 5.0 + 1.0) / (abs300 / 300.0 + 1.0));
            x[p++] = Math.Log((abs30 / 30.0 + 1.0) / (abs300 / 300.0 + 1.0));

            double[] retW = { 1, 5, 15, 30, 60, 120, 300 };
            QuoteSnap[] retQ = { q1, q5, q15, q30, q60, q120, q300 };
            for (int i = 0; i < 7; i++)
            {
                x[p++] = fs * 1e4 * Math.Log(md / retQ[i].Mid);
            }
            double[] rvW = { 1, 5, 15, 60, 300 };
            QuoteSnap[] rvQ = { q1, q5, q15, q60, q300 };
            double rv15 = 0.0, rv300 = 0.0;
            for (int i = 0; i < 5; i++)
            {
                double w = rvW[i];
                QuoteSnap qs = rvQ[i];
                double diff = cur.PRv - qs.PRv;
                double el = Math.Max(Math.Min(ts - qs.T, w), 1e-9);
                double rv = Math.Sqrt(Math.Max(diff, 0.0) / el) * 1e4;
                x[p++] = rv;
                if (i == 2) rv15 = rv;
                if (i == 4) rv300 = rv;
            }
            x[p++] = rv300 > 0 ? rv15 / rv300 : 0.0;
            x[p++] = todMin;
            x[p++] = timeToCloseMin;

            // action features
            double tick = 0.01;
            double pA, aAct, distTicks; bool atTouch;
            CandidateFromBook(b, a, md, side, aggr, tick, out pA, out aAct, out atTouch, out distTicks);
            x[p++] = aAct;
            x[p++] = 1e4 * side * (pA - md) / md;
            x[p++] = distTicks;
            x[p++] = atTouch ? 1.0 : 0.0;
            x[p++] = atTouch ? Log1p(passiveSz / Math.Max(meanSz60, 1.0)) : 0.0;
            x[p++] = side;
            return x;
        }

        public static void CandidateFromBook(double bid, double ask, double mid, double side, double aggr,
                                             double tick, out double price, out double aggrActual,
                                             out bool atTouch, out double distTicks)
        {
            double s = ask - bid;
            if (s <= 0)
            {
                price = mid; aggrActual = 0.5; atTouch = false; distTicks = 0.0;
                return;
            }
            price = Math.Round((mid + side * (aggr - 0.5) * s) / tick) * tick;
            price = Math.Min(Math.Max(price, bid), ask);
            atTouch = side > 0 ? price <= bid + 1e-9 : price >= ask - 1e-9;
            distTicks = Math.Max(side > 0 ? (price - bid) / tick : (ask - price) / tick, 0.0);
            aggrActual = Math.Min(Math.Max(0.5 + side * (price - mid) / s, 0.0), 1.0);
        }

        private static string[] Concat(string[] a, string[] b)
        {
            var r = new string[a.Length + b.Length];
            Array.Copy(a, 0, r, 0, a.Length);
            Array.Copy(b, 0, r, a.Length, b.Length);
            return r;
        }
    }
}
