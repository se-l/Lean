using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using QuantConnect.Configuration;

namespace QuantConnect.Algorithm.CSharp.Core.IO
{
    /// <summary>
    /// Builds the JSON state snapshot published on <c>config.state.snapshot.&lt;id&gt;</c>.
    ///
    /// The snapshot is the dashboard's only view of the effective config: the merged
    /// <see cref="FoundationsConfig"/> (after env, <c>OverrideWith(CfgAlgo)</c> and live deltas),
    /// the raw files as they were at Initialize, the effective <c>EarningsAlgorithmConfig</c>,
    /// the schema the config channel can actually resolve, and the keys changed live this run.
    ///
    /// It deliberately does not include <c>config.json</c>: that is engine-level, not steerable,
    /// and carries credentials. Only the two algo config files are exposed.
    /// </summary>
    public static class SteerState
    {
        public static string Build(
            FoundationsConfig cfg,
            AlgoConfig algoCfg,
            bool liveMode,
            string foundationsJson,
            string algoJson,
            string instanceId,
            string instanceIdRaw,
            string runId,
            string requestId,
            IEnumerable<string> liveKeys)
        {
            var ticker = (cfg?.Ticker ?? new HashSet<string>())
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToArray();

            var keys = (liveKeys ?? Enumerable.Empty<string>())
                .OrderBy(k => k, StringComparer.Ordinal)
                .ToArray();

            var state = new JObject
            {
                ["kind"] = "state",
                ["schema_version"] = 1,
                ["instance_id"] = instanceId,
                ["instance_id_raw"] = instanceIdRaw,
                ["run_id"] = runId,
                ["container"] = Environment.GetEnvironmentVariable("CONTAINER_NAME") ?? string.Empty,
                ["mode"] = liveMode ? "live" : "backtest",
                ["environment"] = Config.GetEnvironment(),
                ["ts"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                ["request_id"] = requestId == null ? JValue.CreateNull() : new JValue(requestId),
                ["ticker"] = new JArray(ticker),
                ["effective"] = cfg == null ? new JObject() : JObject.FromObject(cfg),
                ["foundations_file"] = Parse(foundationsJson),
                ["algo_effective"] = Redact(algoCfg == null ? new JObject() : JObject.FromObject(algoCfg)),
                ["algo_file"] = Redact(Parse(algoJson)),
                ["live_keys"] = new JArray(keys),
                ["schema"] = BuildSchema(cfg, algoCfg)
            };

            return state.ToString(Formatting.None);
        }

        /// <summary>
        /// The schema is the set of keys the channel can resolve: public properties on
        /// <see cref="FoundationsConfig"/> (with a setter), plus read-only entries for public
        /// fields and <see cref="AlgoConfig"/>-only properties so the UI can show them too.
        /// </summary>
        private static JArray BuildSchema(FoundationsConfig cfg, AlgoConfig algoCfg)
        {
            var schema = new JArray();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (cfg != null)
            {
                foreach (var property in cfg.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!seen.Add(property.Name))
                    {
                        continue;
                    }
                    schema.Add(Entry(property.Name, property.PropertyType, property.CanWrite, "foundations", null));
                }

                foreach (var field in cfg.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!seen.Add(field.Name))
                    {
                        continue;
                    }
                    schema.Add(Entry(field.Name, field.FieldType, false, "foundations",
                        "public field; the config channel resolves properties only"));
                }
            }

            if (algoCfg != null)
            {
                foreach (var property in algoCfg.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!seen.Add(property.Name))
                    {
                        continue;
                    }

                    var secret = string.Equals(property.Name, "MQPass", StringComparison.OrdinalIgnoreCase);
                    schema.Add(Entry(property.Name, property.PropertyType, property.CanWrite && !secret, "algo",
                        secret ? "secret; redacted and not steerable" : null));
                }

                foreach (var field in algoCfg.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!seen.Add(field.Name))
                    {
                        continue;
                    }
                    schema.Add(Entry(field.Name, field.FieldType, false, "algo",
                        "public field; the config channel resolves properties only"));
                }
            }

            return schema;
        }

        private static JObject Entry(string key, Type type, bool writable, string source, string reason)
        {
            var underlying = Nullable.GetUnderlyingType(type) ?? type;
            var entry = new JObject
            {
                ["key"] = key,
                ["type"] = TypeName(underlying),
                ["writable"] = writable,
                ["source"] = source
            };

            if (!string.IsNullOrEmpty(reason))
            {
                entry["reason"] = reason;
            }

            if (underlying.IsEnum)
            {
                entry["enum_values"] = new JArray(Enum.GetNames(underlying));
            }

            return entry;
        }

        private static string TypeName(Type type)
        {
            if (type == typeof(string)) return "string";
            if (type == typeof(bool)) return "bool";
            if (type == typeof(DateTime)) return "datetime";
            if (type == typeof(TimeSpan)) return "timespan";
            if (type.IsEnum) return "enum";

            if (type == typeof(byte) || type == typeof(sbyte) ||
                type == typeof(short) || type == typeof(ushort) ||
                type == typeof(int) || type == typeof(uint) ||
                type == typeof(long) || type == typeof(ulong) ||
                type == typeof(float) || type == typeof(double) || type == typeof(decimal))
            {
                return "number";
            }

            if (type.IsArray) return "array";

            if (type.IsGenericType)
            {
                var definition = type.GetGenericTypeDefinition();
                if (definition == typeof(Dictionary<,>)) return "dict";
                if (definition == typeof(List<>) ||
                    definition == typeof(HashSet<>) ||
                    definition == typeof(IList<>) ||
                    definition == typeof(ICollection<>) ||
                    definition == typeof(IEnumerable<>))
                {
                    return "array";
                }
            }

            return "object";
        }

        private static JObject Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return new JObject();
            }

            try
            {
                return JObject.Parse(json);
            }
            catch
            {
                // FoundationsConfig.json is JSON-with-comments. Newtonsoft normally accepts
                // them, but keep a fallback so one odd comment cannot take the state down.
                try
                {
                    return JObject.Parse(StripComments(json));
                }
                catch (Exception error)
                {
                    return new JObject { ["error"] = error.Message };
                }
            }
        }

        private static JObject Redact(JObject value)
        {
            if (value == null)
            {
                return new JObject();
            }

            value.Remove("MQPass");
            return value;
        }

        private static string StripComments(string json)
        {
            var output = new StringBuilder(json.Length);
            var inString = false;
            var escaped = false;
            var inLineComment = false;
            var inBlockComment = false;

            for (var i = 0; i < json.Length; i++)
            {
                var current = json[i];
                var next = i + 1 < json.Length ? json[i + 1] : '\0';

                if (inLineComment)
                {
                    if (current == '\n')
                    {
                        inLineComment = false;
                        output.Append(current);
                    }
                    continue;
                }

                if (inBlockComment)
                {
                    if (current == '*' && next == '/')
                    {
                        inBlockComment = false;
                        i++;
                    }
                    continue;
                }

                if (inString)
                {
                    output.Append(current);
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (current == '\\')
                    {
                        escaped = true;
                    }
                    else if (current == '"')
                    {
                        inString = false;
                    }
                    continue;
                }

                if (current == '"')
                {
                    inString = true;
                    output.Append(current);
                    continue;
                }

                if (current == '/' && next == '/')
                {
                    inLineComment = true;
                    i++;
                    continue;
                }

                if (current == '/' && next == '*')
                {
                    inBlockComment = true;
                    i++;
                    continue;
                }

                output.Append(current);
            }

            return output.ToString();
        }
    }
}
