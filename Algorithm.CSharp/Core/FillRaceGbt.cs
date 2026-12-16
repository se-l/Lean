using System;
using System.Globalization;
using System.IO;
using Newtonsoft.Json.Linq;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Pure-C# evaluator for a LightGBM tree ensemble exported as the JSON produced by
    /// LGBM_BoosterDumpModel. Numeric splits only (all FillRace features are numeric).
    /// No native library, Julia runtime or IPC is required.
    /// </summary>
    public sealed class FillRaceGbtModel
    {
        private struct Node
        {
            public int Feature;
            public double Threshold;
            public int Left;
            public int Right;
            public double Leaf;
            public bool IsLeaf;
            public bool DefaultLeft;
            public bool Equality;
        }

        private sealed class Tree
        {
            public Node[] Nodes;
        }

        private readonly Tree[] _trees;
        private readonly bool _binaryObjective;
        private readonly int _numFeatures;
        private readonly string _objective;

        private FillRaceGbtModel(Tree[] trees, bool binaryObjective, int numFeatures, string objective)
        {
            _trees = trees;
            _binaryObjective = binaryObjective;
            _numFeatures = numFeatures;
            _objective = objective;
        }

        public int NumFeatures => _numFeatures;
        public string Objective => _objective;
        public int NumTrees => _trees.Length;

        public static FillRaceGbtModel Load(string path)
        {
            string text = File.ReadAllText(path);
            return Parse(text);
        }

        public static FillRaceGbtModel Parse(string json)
        {
            var root = JObject.Parse(json);
            string objective = root.Value<string>("objective") ?? "regression";
            bool binary = objective.StartsWith("binary", StringComparison.Ordinal);
            int numFeatures = (root["max_feature_idx"]?.Value<int>() ?? 0) + 1;
            var featureNames = root["feature_names"] as JArray;
            if (featureNames != null && featureNames.Count > numFeatures)
            {
                numFeatures = featureNames.Count;
            }

            var treeInfo = root["tree_info"] as JArray ?? throw new InvalidDataException("tree_info missing");
            var trees = new Tree[treeInfo.Count];
            for (int i = 0; i < treeInfo.Count; i++)
            {
                var structure = treeInfo[i]["tree_structure"] ?? throw new InvalidDataException("tree_structure missing");
                var nodes = new System.Collections.Generic.List<Node>();
                int rootIdx = AddNode(structure, nodes);
                if (rootIdx != 0) throw new InvalidDataException("unexpected root index");
                trees[i] = new Tree { Nodes = nodes.ToArray() };
            }
            return new FillRaceGbtModel(trees, binary, numFeatures, objective);
        }

        private static int AddNode(JToken token, System.Collections.Generic.List<Node> nodes)
        {
            int idx = nodes.Count;
            nodes.Add(default);
            if (token["leaf_value"] != null && token["split_feature"] == null)
            {
                nodes[idx] = new Node
                {
                    IsLeaf = true,
                    Leaf = token.Value<double>("leaf_value")
                };
                return idx;
            }

            string decision = token.Value<string>("decision_type") ?? "<=";
            bool equality = decision.Contains("==");
            var node = new Node
            {
                IsLeaf = false,
                Feature = token.Value<int>("split_feature"),
                Threshold = token.Value<double>("threshold"),
                DefaultLeft = token.Value<bool?>("default_left") ?? true,
                Equality = equality
            };
            int left = AddNode(token["left_child"] ?? throw new InvalidDataException("left_child missing"), nodes);
            int right = AddNode(token["right_child"] ?? throw new InvalidDataException("right_child missing"), nodes);
            node.Left = left;
            node.Right = right;
            nodes[idx] = node;
            return idx;
        }

        /// <summary>Raw model score: for binary objective this is the logit; for regression the value.</summary>
        public double PredictRaw(ReadOnlySpan<float> features)
        {
            double sum = 0.0;
            for (int t = 0; t < _trees.Length; t++)
            {
                var nodes = _trees[t].Nodes;
                int idx = 0;
                int guard = 0;
                while (!nodes[idx].IsLeaf)
                {
                    if (++guard > nodes.Length) throw new InvalidOperationException("cycle in tree");
                    ref readonly Node n = ref nodes[idx];
                    float f = n.Feature < features.Length ? features[n.Feature] : float.NaN;
                    bool goLeft;
                    if (float.IsNaN(f))
                    {
                        goLeft = n.DefaultLeft;
                    }
                    else if (n.Equality)
                    {
                        goLeft = Math.Abs(f - n.Threshold) <= 1e-12;
                    }
                    else
                    {
                        goLeft = f <= n.Threshold;
                    }
                    idx = goLeft ? n.Left : n.Right;
                }
                sum += nodes[idx].Leaf;
            }
            return sum;
        }

        public double PredictRaw(double[] features)
        {
            var f = new float[features.Length];
            for (int i = 0; i < features.Length; i++) f[i] = (float)features[i];
            return PredictRaw(f.AsSpan());
        }

        public double PredictProbability(ReadOnlySpan<float> features)
        {
            double raw = PredictRaw(features);
            if (!_binaryObjective) return raw;
            return Sigmoid(raw);
        }

        public double PredictProbability(float[] features) => PredictProbability(features.AsSpan());

        public static double Sigmoid(double x)
        {
            if (x >= 0)
            {
                double z = Math.Exp(-x);
                return 1.0 / (1.0 + z);
            }
            else
            {
                double z = Math.Exp(x);
                return z / (1.0 + z);
            }
        }

        public static double Logit(double p)
        {
            double q = Math.Min(Math.Max(p, 1e-6), 1.0 - 1e-6);
            return Math.Log(q / (1.0 - q));
        }

        public static double Calibrate(double p, double a, double b)
        {
            return Sigmoid(a * Logit(p) + b);
        }
    }
}
