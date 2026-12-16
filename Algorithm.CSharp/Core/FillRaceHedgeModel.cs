using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public struct FillRaceDecision
    {
        public bool Valid;
        public double Price;
        public int Level;          // -1 means cross at touch
        public double Aggressiveness; // chosen level a: 0 = own touch, 0.5 = mid, 0.875 = near far touch
        public double PriceCostBp;    // signed candidate price cost vs mid, bps
        public double ExpectedCostBp;
        public double CrossCostBp;
        public double FillProbability;
        public double PredictedCostBp;
        public string Error;
    }

    /// <summary>
    /// Loads the exported FillRace equity+action model artifact and turns the online
    /// feature state into an equity hedge limit price. Pure C#: LightGBM trees are
    /// evaluated in-process by <see cref="FillRaceGbtModel"/>; no Julia/IPC.
    /// </summary>
    public sealed class FillRaceHedgeModel
    {
        private readonly FillRaceGbtModel _fill;
        private readonly FillRaceGbtModel _cost;
        private readonly FillRaceGbtModel _fallback;
        private readonly double _calA, _calB;
        private readonly bool _hasCalibration;
        private readonly string[] _featureNames;
        private readonly int[] _canonicalIndex;
        private readonly int _priceCostFeatureIndex; // canonical index of price_cost_bp
        private readonly double[] _levels;
        private readonly double _tickSize;
        private readonly double _margin;

        public string Directory { get; }
        public int NumFeatures => _featureNames.Length;
        public bool HasTwoHead => _fill != null && _fallback != null;
        public double[] Levels => _levels;

        private FillRaceHedgeModel(string dir, FillRaceGbtModel fill, FillRaceGbtModel cost,
                                   FillRaceGbtModel fallback, double calA, double calB, bool hasCal,
                                   string[] featureNames, int[] canonicalIndex, int priceCostIdx,
                                   double[] levels, double tickSize, double margin)
        {
            Directory = dir;
            _fill = fill;
            _cost = cost;
            _fallback = fallback;
            _calA = calA;
            _calB = calB;
            _hasCalibration = hasCal;
            _featureNames = featureNames;
            _canonicalIndex = canonicalIndex;
            _priceCostFeatureIndex = priceCostIdx;
            _levels = levels;
            _tickSize = tickSize;
            _margin = margin;
        }

        public static FillRaceHedgeModel Load(string dir)
        {
            if (!System.IO.Directory.Exists(dir))
                throw new DirectoryNotFoundException($"FillRace model directory not found: {dir}");
            string artPath = Path.Combine(dir, "artifact.json");
            if (!File.Exists(artPath))
                throw new FileNotFoundException("artifact.json missing", artPath);
            JObject art = JObject.Parse(File.ReadAllText(artPath));
            string[] names = new string[0];
            if (art["feature_names"] is JArray fa)
            {
                names = new string[fa.Count];
                for (int i = 0; i < fa.Count; i++) names[i] = fa[i].Value<string>();
            }
            if (names.Length == 0)
            {
                // fall back to fill_meta or cost_meta
                foreach (var f in new[] { "fill_meta.json", "cost_meta.json" })
                {
                    string p = Path.Combine(dir, f);
                    if (!File.Exists(p)) continue;
                    var m = JObject.Parse(File.ReadAllText(p));
                    if (m["feature_names"] is JArray mf)
                    {
                        names = new string[mf.Count];
                        for (int i = 0; i < mf.Count; i++) names[i] = mf[i].Value<string>();
                        break;
                    }
                }
            }
            if (names.Length == 0) throw new InvalidDataException("no feature_names in artifact");

            var canonical = FillRaceFeatureState.CanonicalFeatureNames;
            var map = new int[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                int k = Array.IndexOf(canonical, names[i]);
                if (k < 0)
                    throw new InvalidDataException($"feature '{names[i]}' is not available in the Lean feature state (equity+action only)");
                map[i] = k;
            }
            int priceCostIdx = Array.IndexOf(canonical, "price_cost_bp");

            double[] levels = new double[] { 0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875 };
            if (art["config"]?["levels"] is JArray la)
            {
                var l = new List<double>();
                foreach (var t in la) l.Add(t.Value<double>());
                if (l.Count > 0) levels = l.ToArray();
            }
            double tick = art.SelectToken("config.tick_size")?.Value<double?>() ?? 0.01;
            double margin = 0.25;

            FillRaceGbtModel cost = LoadIfExists(dir, "cost_trees.json");
            FillRaceGbtModel fill = LoadIfExists(dir, "fill_trees.json");
            FillRaceGbtModel fb = LoadIfExists(dir, "fallback_trees.json");
            if (cost == null && fill == null)
                throw new InvalidDataException("no model trees found in artifact");

            double calA = 1.0, calB = 0.0; bool hasCal = false;
            string metaPath = Path.Combine(dir, "fill_meta.json");
            if (File.Exists(metaPath))
            {
                var fm = JObject.Parse(File.ReadAllText(metaPath));
                if (fm["cal_a"] != null && fm["cal_b"] != null)
                {
                    calA = fm["cal_a"].Value<double>();
                    calB = fm["cal_b"].Value<double>();
                    hasCal = true;
                }
            }
            return new FillRaceHedgeModel(dir, fill, cost, fb, calA, calB, hasCal, names, map,
                                          priceCostIdx, levels, tick, margin);
        }

        private static FillRaceGbtModel LoadIfExists(string dir, string file)
        {
            string p = Path.Combine(dir, file);
            return File.Exists(p) ? FillRaceGbtModel.Load(p) : null;
        }

        /// <summary>
        /// Decide the limit price for one hedge side (+1 buy, -1 sell) from the current
        /// feature state. Positive side is a buy. Returns a price in dollars.
        /// </summary>
        public FillRaceDecision Decide(FillRaceFeatureState state, double ts, double side,
                                       double todMin, double timeToCloseMin)
        {
            var result = new FillRaceDecision { Level = -1, Valid = false };
            if (state == null || !state.HasQuote || state.Spread <= 0)
            {
                result.Error = "no quote";
                return result;
            }
            double crossCost = 0.5 * 1e4 * state.Spread / state.Mid;
            int bestLevel = -1;
            double bestExpected = crossCost - _margin;
            double bestPredCost = double.NaN, bestFillP = double.NaN;
            double bestPriceCost = double.NaN;
            double crossPrice = side > 0 ? state.Ask : state.Bid;
            for (int li = 0; li < _levels.Length; li++)
            {
                double aggr = _levels[li];
                double[] x = state.Compute(ts, side, aggr, todMin, timeToCloseMin);
                float[] fv = new float[_featureNames.Length];
                for (int j = 0; j < fv.Length; j++) fv[j] = (float)x[_canonicalIndex[j]];
                double pFill = 0.0, fallback = 0.0, costPred = double.NaN;
                if (_fill != null)
                {
                    pFill = _fill.PredictProbability(fv);
                    if (_hasCalibration) pFill = FillRaceGbtModel.Calibrate(pFill, _calA, _calB);
                }
                if (_cost != null) costPred = _cost.PredictRaw(fv);
                double priceCost = x[_priceCostFeatureIndex];
                double expected;
                if (HasTwoHead)
                {
                    fallback = _fallback.PredictRaw(fv);
                    expected = pFill * priceCost + (1.0 - pFill) * fallback;
                }
                else
                {
                    expected = costPred;
                }
                if (expected < bestExpected)
                {
                    bestExpected = expected;
                    bestLevel = li;
                    bestPredCost = costPred;
                    bestFillP = pFill;
                    bestPriceCost = priceCost;
                }
            }

            if (bestLevel >= 0)
            {
                double aggr = _levels[bestLevel];
                FillRaceFeatureState.CandidateFromBook(state.Bid, state.Ask, state.Mid, side, aggr,
                                                       _tickSize, out double price, out _, out _, out _);
                result.Price = price;
                result.Level = bestLevel;
                result.Aggressiveness = aggr;
                result.PriceCostBp = bestPriceCost;
                result.PredictedCostBp = bestPredCost;
                result.FillProbability = bestFillP;
            }
            else
            {
                result.Price = crossPrice;
                result.Level = -1;
                result.Aggressiveness = double.NaN;
                result.PriceCostBp = crossCost;
                result.PredictedCostBp = double.NaN;
                result.FillProbability = double.NaN;
            }
            result.Valid = true;
            result.ExpectedCostBp = bestLevel >= 0 ? bestExpected : crossCost;
            result.CrossCostBp = crossCost;
            return result;
        }
    }
}
