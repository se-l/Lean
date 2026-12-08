using Fasterflect;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using QuantConnect.Logging;
using System.Globalization;
using QuantConnect.Algorithm.CSharp.Core.Utils;

namespace QuantConnect.Algorithm.CSharp.Core
{
    //public static bool HasProperty(this object obj, string propertyName)
    //{
    //    return obj.GetType().GetProperty(propertyName) != null;
    //}

    public class AlgoConfig
    {
        public const string CfgDefault = "_";
        public void OverrideWithEnvironmentVariables<T>()
        {
            // Loop over all getter attribuetes
            foreach (var attr in typeof(T).GetProperties())
            {
                var envValue = Environment.GetEnvironmentVariable(attr.Name);

                if (envValue != null)
                {
                    if (attr.PropertyType == typeof(List<string>))
                    {
                        List<string> convertedValue = envValue.Split(",").ToList();
                        attr.SetValue(this, convertedValue);
                    }
                    else if (attr.PropertyType == typeof(HashSet<string>))
                    {
                        HashSet<string> convertedValue = envValue.Split(",").ToHashSet();
                        attr.SetValue(this, convertedValue);
                    }
                    else if (attr.PropertyType.GenericTypeArguments.Length > 0 && attr.PropertyType?.GetGenericTypeDefinition() == typeof(Dictionary<,>))
                    {
                        object convertedValue;
                        try
                        {
                            // Environment values for nested dictionaries are normally valid JSON,
                            // e.g. {"_":{"Start":"13:00","End":"23:00"}}. Parse that first: the
                            // legacy quoting pass below cannot handle quoted keys or values that
                            // contain ':' (such as HH:mm times) and corrupts them.
                            convertedValue = JsonConvert.DeserializeObject(envValue, attr.PropertyType);
                            Log.Trace($"AlgoConfig.OverrideWithEnvironmentVariables Dictionary: {attr.Name}: {envValue}");
                        }
                        catch (JsonException)
                        {
                            // Legacy compact form: {key:value,key2:value2}
                            string jsonString = envValue.Replace("{", "{\"").Replace(":", "\":").Replace(",", ",\"");
                            Log.Trace($"AlgoConfig.OverrideWithEnvironmentVariables Dictionary (legacy): {attr.Name}: {envValue}     jsonString:  {jsonString}");
                            convertedValue = JsonConvert.DeserializeObject(jsonString, attr.PropertyType);
                        }
                        attr.SetValue(this, convertedValue);
                    }
                    else if (envValue.TrimStart().StartsWith("{", StringComparison.Ordinal))
                    {
                        // Per-name map form applied to a scalar property, e.g. BufferIntraSpreadQuotes={"_":false}
                        // or {"CRWD":true,"_":false}. FoundationsConfig.json uses that shape for many options;
                        // accept it here instead of failing Convert.ChangeType on the braces. The current
                        // ticker wins over CfgDefault, matching how the config lookups resolve a name.
                        var map = JsonConvert.DeserializeObject<Dictionary<string, JToken>>(envValue);
                        if (map == null || map.Count == 0)
                        {
                            throw new FormatException($"{attr.Name}: expected a non-empty JSON object, got '{envValue}'");
                        }

                        var tickers = (GetType().GetProperty("Ticker")?.GetValue(this) as IEnumerable<string>)?.ToList();
                        string key = tickers?.FirstOrDefault(map.ContainsKey);
                        key ??= map.ContainsKey(CfgDefault) ? CfgDefault : (map.Count == 1 ? map.Keys.First() : null);
                        if (key == null)
                        {
                            throw new FormatException($"{attr.Name}: no '{CfgDefault}' entry and no matching Ticker key in '{envValue}'");
                        }

                        var convertedValue = map[key].ToObject(attr.PropertyType);
                        attr.SetValue(this, convertedValue);
                        Log.Trace($"AlgoConfig.OverrideWithEnvironmentVariables Scalar map: {attr.Name}: {envValue} -> {convertedValue} (key {key})");
                    }
                    else
                    {
                        var convertedValue = Convert.ChangeType(envValue, attr.PropertyType);
                        attr.SetValue(this, convertedValue);

                    }
                    Log.Trace($"OverrideWithEnvironmentVariables: {typeof(T)}, {attr.Name}: {envValue}");
                }
            }
        }        

        public void OverrideWith<T>(T other) where T : AlgoConfig
        {
            // Loop over all getter attributes
            foreach (var otherAttr in typeof(T).GetProperties().Where(otherAttr => this.GetType().GetProperty(otherAttr.Name) != null))
            {
                try
                {
                    this.SetPropertyValue(otherAttr.Name, otherAttr.GetValue(other));
                    Log.Trace($"OverrideWith: {otherAttr.Name}: {otherAttr}");
                }
                catch (Exception e)
                {
                    Log.Error($"OverrideWith: {otherAttr.Name}: {e.Message}");
                }
            }

        }

        public static TimeSpan GetTimeSpan(List<int> list)
        {
            if (list == null)
            {
                return TimeSpan.Zero;
            }
            return list.Count switch
            {
                1 => new TimeSpan(list[0]),
                2 => TimeSpan.Zero,
                3 => new TimeSpan(list[0], list[1], list[2]),
                4 => new TimeSpan(list[0], list[1], list[2], list[3]),
                5 => new TimeSpan(list[0], list[1], list[2], list[3], list[4]),
                _ => throw new ArgumentOutOfRangeException()
            };
        }

        public static TimeSpan GetTimeSpan(string timeString)
        {
            if (timeString == null)
            {
                return TimeSpan.Zero;
            }        
            return TimeSpan.ParseExact(timeString, "g", CultureInfo.InvariantCulture);
        }
        public static TimeRange GetTimeRange(Dictionary<string, string> timeRange)
        {
            if (timeRange == null)
            {
                return new TimeRange(TimeSpan.Zero, TimeSpan.Zero);
            }        
            return new TimeRange(GetTimeSpan(timeRange["Start"]), GetTimeSpan(timeRange["End"]));
        }

        public static T GetEntry<T>(Dictionary<string, T> dict, string key)
        {
            return dict.TryGetValue(key, out T value) ? value : dict[CfgDefault];
        }
    }
}
