using Accord.Math;
using Accord.Statistics;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Statistics;
using QuantConnect.Algorithm.CSharp.Core.Indicators;
using QuantConnect.Algorithm.CSharp.Core.IO;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Option;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public static class Statics
    {
        public const string CfgDefault = AlgoConfig.CfgDefault;
        public const string VolatilityBar = "VolatilityBar";

        // Common stem of the volatility series symbol values ("...VolatilityQuoteBar",
        // "...VolatilityTradeBar"). VolatilityBar above does NOT match those: the value is
        // "<contract>.VolatilityQuoteBar", which does not contain the literal "VolatilityBar".
        public const string Volatility = "Volatility";
        public const string DtFmtISO = "yyyy-MM-dd";
        public const string DatetTmeFmtProto = "yyyy-MM-ddTHH:mm:ss";
        public static DateTime Trim(this DateTime date, long ticks)
        {
            return new DateTime(date.Ticks - (date.Ticks % ticks), date.Kind);
        }

        public enum MarketRegime
        {
            PreEarningsRelease,
            PreEarningsReleaseBeforeMarketClose,
            PostEarningsRelease,

            // To be reviewed whether necessary
            BuyEvent,
            SellEventCalendarHedge
        }

        public enum HedgingMode
        {
            FwdRealizedVolatility,
            HistoricalVolatility,
            ImpliedVolatility,
            ImpliedVolatilitySSVI,
            MvDelta
        }

        public static Dictionary<int, HedgingMode> HedgingModeMap { get; } = new()
        {
            { 0, HedgingMode.FwdRealizedVolatility },
            { 1, HedgingMode.HistoricalVolatility },
            { 2, HedgingMode.ImpliedVolatility },
            { 3, HedgingMode.ImpliedVolatilitySSVI },
            { 4, HedgingMode.MvDelta },
        };

        public static HashSet<Type> PrimitiveTypes = new()
        {
            typeof(decimal),
            typeof(int),
            typeof(double),
            typeof(float),
            typeof(long),
            typeof(short),
            typeof(ulong),
            typeof(ushort),
            typeof(byte),
            typeof(sbyte),
            typeof(bool),
            typeof(char),
            typeof(string),
            typeof(DateTime),
            typeof(DateTimeOffset),
            typeof(TimeSpan),
            typeof(Guid),
            typeof(decimal?),
            typeof(int?),
            typeof(double?),
            typeof(float?),
            typeof(long?),
            typeof(short?),
            typeof(ulong?),
            typeof(ushort?),
            typeof(byte?),
            typeof(sbyte?),
            typeof(bool?),
            typeof(char?),
            typeof(DateTime?),
            typeof(DateTimeOffset?),
            typeof(TimeSpan?),
            typeof(Guid?)
        };
        public static HashSet<Type> ToStringTypes = new()
        {
            typeof(Symbol), typeof(Security), typeof(SecurityType), typeof(SecurityType?)
        };
        public static decimal BP = 1m / 10_000m;

        public static OrderDirection Num2Direction(float num)
        {
            if (num > 0)
            {
                return OrderDirection.Buy;
            }
            if (num < 0)
            {
                return OrderDirection.Sell;
            }
            if (num == 0)
            {
                return OrderDirection.Hold;
            }
            throw new Exception("Unknown direction");
        }
        public static OrderDirection Num2Direction(decimal num) => Num2Direction((float)num);

        public static Dictionary<int, OrderDirection> NUM2DIRECTION = new()
        {
                { 1, OrderDirection.Buy },
                { -1, OrderDirection.Sell },
                { 0, OrderDirection.Hold }
        };
        public static Dictionary<OrderDirection, int> DIRECTION2NUM = new()
        {
            { OrderDirection.Buy, 1 },
            { OrderDirection.Sell, -1 },
            { OrderDirection.Hold, 0 }
        };

        public static Dictionary<OptionRight, int> OptionRight2Int = new()
        {
            { OptionRight.Call, 1 },
            { OptionRight.Put, -1 }
        };

        public static double Covariance(double[] x, double[] y, int window)
        {
            double[] xWindow = x.Length != window ? x.TakeLast(window).ToArray() : x;
            double[] yWindow = y.Length != window ? y.TakeLast(window).ToArray() : y;
            return Measures.Covariance(xWindow, xWindow.Mean(), y, yWindow.Mean(), unbiased: true);
        }

        public static int GetBusinessDays(DateTime startDate, DateTime endDate, IEnumerable<DateTime> holidays = null)
        {
            int days = 0;
            for (DateTime date = startDate.Date; date <= endDate.Date; date = date.AddDays(1))
            {
                if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday && (holidays == null || !holidays.Contains(date)))
                {
                    days++;
                }
            }
            return days;
        }
        public enum RiskLimitScope
        {
            Security,
            Underlying,
            Portfolio,
        }
        public enum RiskLimitType
        {
            Delta,
            Gamma,
            Theta,
            Vega
        }
        public enum Metric
        {
            Delta, // Unit free sensitivity
            DeltaTotal,
            DeltaImpliedTotal,
            DeltaImpliedSSVITotal,
            MvDeltaTotal,

            Delta100BpUSDTotal,
            Delta500BpUSDTotal,           
            
            EquityDeltaTotal,
            EquityDPriceMidTotal,
            OptionDPriceMidTotal,

            Gamma,
            GammaTotal,
            Gamma100BpUSDTotal,
            Gamma500BpUSDTotal,
            Speed,  // DGammaDSpotUnderlying

            ThetaTotal,

            Vega,
            VegaTotal,

            Vanna,
            VannaTotal,
            Vanna100BpUSDTotal,

            Volga,
            Volga100BpUSDTotal,

            DeltaIVdS,
            DeltaIVdSTotal,
            DeltaIVdS100BpUSDTotal,

            BsmIVdSTotal,

            Events,
            Absolute,
            PosWeightedIV,

            DeltaXBpUSDTotal,
            GammaXBpUSDTotal,
            SpeedXBpUSDTotal,
            VegaXBpUSDTotal,
            VannaXBpUSDTotal,
            VolgaXpUSDTotal,
        }
        public static Metric[] DSMetrics = { Metric.DeltaXBpUSDTotal, Metric.GammaXBpUSDTotal, Metric.SpeedXBpUSDTotal };
        public static Metric[] DIVMetrics = { Metric.VegaXBpUSDTotal, Metric.VannaXBpUSDTotal, Metric.VolgaXpUSDTotal };
        public static IEnumerable<T> ToIEnumerable<T>(this IEnumerator<T> enumerator)
        {
            while (enumerator.MoveNext())
            {
                yield return enumerator.Current;
            }
        }

        /// <summary>
        /// Double -> decimal that cannot throw. NaN, +/-Infinity and anything outside the decimal range
        /// map to 0: those come from greeks/IVs that were never computed (no surface, no quote) and must
        /// read as "no information" instead of taking down the order-event handler.
        /// </summary>
        public static decimal SafeDecimal(double value) =>
            double.IsFinite(value) && value <= (double)decimal.MaxValue && value >= (double)decimal.MinValue
                ? (decimal)value
                : 0m;

        public static decimal RoundTick(decimal x, decimal tickSize, bool? ceil = null, decimal? reference = null)
        {
            if (reference != null && Math.Abs((decimal)(reference - x)) < (tickSize / 2))

            {
                return (decimal)reference;
            }
            if (ceil == true)
            {
                return Math.Ceiling(x * (1 / tickSize)) / (1 / tickSize);
            }
            else if (ceil == false)
            {
                return Math.Floor(x * (1 / tickSize)) / (1 / tickSize);
            }
            else if (tickSize == 0)
            {
                return x;
            }
            else
            {
                return Math.Round(x * (1 / tickSize)) / (1 / tickSize);
            }
        }
        public static decimal MidPrice(QuoteBar quoteBar)
        {
            return (quoteBar.Ask.Close + quoteBar.Bid.Close) / 2;
        }

        /// <summary>
        /// Size-weighted mid: (bid·askSize + ask·bidSize) / (bidSize + askSize). The side with less
        /// resting size pulls the price toward it — the standard micro-price lean. Falls back to the
        /// plain mid when a size is missing (bar-only quotes, zero-size feeds) or the quote is
        /// crossed/locked.
        /// </summary>
        public static decimal MicroPrice(decimal bid, decimal ask, decimal bidSize, decimal askSize)
        {
            if (bid <= 0 || ask <= 0 || ask <= bid || bidSize <= 0 || askSize <= 0)
            {
                return (ask + bid) / 2;
            }
            return (bid * askSize + ask * bidSize) / (bidSize + askSize);
        }

        /// <summary>
        /// Monotone hedge ratchet. A buy only moves up (higher = more aggressive), a sell only moves
        /// down. <paramref name="resting"/> is the price already in the book, or 0 for a fresh order.
        /// </summary>
        public static decimal RatchetAggressive(decimal price, decimal resting, OrderDirection direction)
        {
            if (resting <= 0)
            {
                return price;
            }
            return direction == OrderDirection.Buy ? Math.Max(price, resting) : Math.Min(price, resting);
        }

        public static IEnumerable<double> RollingPearsonCorr(IEnumerable<double> x, IEnumerable<double> y, int window)
        {
            var corr = new List<double>();
            //var p_val = new List<double>();
            corr.AddRange(Enumerable.Repeat(double.NaN, x.Count()));
            //p_val.AddRange(Enumerable.Repeat(double.NaN, x.Count));
            for (int i = window - 1; i < x.Count(); i++)
            {
                var xWindow = x.Skip(i - window + 1).Take(window);
                var yWindow = y.Skip(i - window + 1).Take(window);
                var corrPval = Correlation.Pearson(xWindow, yWindow);
                corr.Add(corrPval);
                //p_val[i] = corrPval.Item2;
            }
            return corr;
        }

        public static PropertyInfo[] GetProperties<T>(T obj) 
        {
            // typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);  Didnt work for GreeksPlus & PnLExplain
            if (obj is QCAlgorithm)
            {
                return new PropertyInfo[0];
            }
            return obj == null ? new PropertyInfo[0] : obj.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
        }

        public static MethodInfo[] GetMethods<T>(T obj)
        {
            return obj == null ? new MethodInfo[0] : obj.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance).Where(m => m.GetParameters().Length == 0).ToArray();
        }

        public static double[] LogReturns(double[] prices)
        {
            // Calculate the log return of a price series
            var logReturns = new double[prices.Length - 1];
            for (int i = 0; i < prices.Length - 1; i++)
            {
                logReturns[i] = Math.Log(prices[i + 1] / prices[i]);
            }
            return logReturns;
        }

        public static HashSet<string> ObjectsToHeaderNames<T>(T obj, string prefix = "")
        {
            if (obj == null || obj is QCAlgorithm)
            {
                return new HashSet<string>();
            }
            if (obj.GetType() == typeof(Dictionary<Symbol, double>))
            {
                var dict = (Dictionary<Symbol, double>)(object)obj;
                var header = new HashSet<string>();
                foreach (var key in dict.Keys)
                {
                    header.Add(prefix + obj.GetType().Name + key.Value);
                }
                return header;
            }
            else
            {
                var properties = GetProperties(obj);
                var header = new HashSet<string>();
                foreach (var prop in properties)
                {
                    if (PrimitiveTypes.Contains(prop.PropertyType) || ToStringTypes.Contains(prop.PropertyType))
                    {
                        header.Add(prefix + prop.Name);
                    }
                    else
                    {
                        object? val;
                        try
                        {
                            val = prop.GetValue(obj);
                        }
                        catch (Exception e)
                        {
                            Logging.Log.Debug(e.ToString());
                            val = null;
                        }                        
                        header.UnionWith(ObjectsToHeaderNames(val, prefix: prefix + prop.Name + "."));
                    }
                }

                //var methods = GetMethods(obj);
                //foreach (var m in methods)
                //{
                //    if (PrimitiveTypes.Contains(m.ReturnType) || ToStringTypes.Contains(m.ReturnType))
                //    {
                //        header.Add(prefix + m.Name);
                //    }
                //    else
                //    {
                //        object? val;
                //        try
                //        {
                //            val = m.Invoke(obj, null);
                //        }
                //        catch (Exception e)
                //        {
                //            Logging.Log.Debug(e.ToString());
                //            val = null;
                //        }
                //        header.UnionWith(ObjectsToHeaderNames(val, prefix: prefix + m.Name + "."));
                //    }
                //}

                return header;
            }
        }
        public static Symbol Underlying(Symbol symbol)
        {
            return symbol.SecurityType switch
            {
                SecurityType.Option => symbol.ID.Underlying.Symbol,
                SecurityType.Equity => symbol,
                _ => throw new NotImplementedException(),  // this is throwing
            };
        }

        public static Symbol Underlying(Option option) => option.Underlying.Symbol;

        public static Core.IO.SecurityTypePb SecurityType2SecurityTypePb(SecurityType securityType)
        {
            return securityType switch
            {
                SecurityType.Equity => Core.IO.SecurityTypePb.Equity,
                SecurityType.Option => Core.IO.SecurityTypePb.Option,
                _ => throw new NotImplementedException(),
            };
        }

        public static string ValueFromPropSequence<T>(T obj, string[] propSequence)
        {
            object val = null;
            for (int i = 0; i < propSequence.Length; i++)
            {
                if (i == 0)
                {
                    if (obj.GetType() == typeof(Dictionary<Symbol, double>))
                    {
                        return "";
                    }
                    else
                    {
                        try
                        {
                            val = obj.GetType().GetProperty(propSequence[i]).GetValue(obj);
                        }
                        catch (Exception e)
                        {
                            Logging.Log.Error($"ValueFromPropSequence. Failed to get property for {obj} in {string.Join(",", propSequence)}. {e}");
                            return "";
                        }
                    }
                }
                else
                {
                    if (val == null || val.GetType() == typeof(Dictionary<Symbol, double>))
                    {
                        return "";
                    }
                    else
                    {
                        try
                        {
                            val = val.GetType().GetProperty(propSequence[i]).GetValue(val);
                        }
                        catch (Exception e)
                        {
                            Logging.Log.Error($"ValueFromPropSequence. Failed to get property for {obj} in {string.Join(",", propSequence)}. {e}");
                            return "";
                        }
                    }                    
                }
            }
            string value = "";
            if (val is DateTime)
            {
                value = ((DateTime?)val)?.ToStringInvariant("yyyy-MM-dd HH:mm:ss") ?? "";
            }
            else
            {
                value = val?.ToString() ?? "";
                value = value.Contains(",") ? "\"" + value + "\"" : value;
            }
            return value;
        }

        public static string ToCsv<T>(IEnumerable<T> objects, List<string>? header = null, bool skipHeader = false)
        {
            if (objects == null || !objects.Any()) return "";
            
            List<string> headerNames = header ?? objects.ToList().SelectMany(x => ObjectsToHeaderNames(x)).Distinct().OrderBy(x => x).ToList();

            var csv = new StringBuilder();
            if (!skipHeader)
            {
                csv.AppendLine(string.Join(",", headerNames));
            }

            var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);

            foreach (var obj in objects.ToList())
            {
                if (obj == null) continue;
                csv.AppendLine(string.Join(",", headerNames.Select(name => ValueFromPropSequence(obj, name.Split(".")))));
            }
            return csv.ToString();
        }

        public static void ExportToCsv<T>(IEnumerable<T> objects, string filePath)
        {
            try
            {
                var fileExists = File.Exists(filePath);
                // If our file doesn't exist its possible the directory doesn't exist, make sure at least the directory exists
                if (!fileExists)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(filePath));
                }
                File.WriteAllText(filePath, ToCsv(objects));
            } 
            catch (Exception e)
            {
                Logging.Log.Error($"ExportToCsv. Failed to write to {filePath}. {e}");
            }
        }
        public static decimal ToDecimal(double originalValue)
        {
            if (originalValue >= (double)decimal.MinValue && originalValue <= (double)decimal.MaxValue)
            {
                // The original value is within the valid range for a decimal
                return (decimal)originalValue;
            }
            else if (originalValue > (double)decimal.MaxValue)
            {
                // The original value is too big
                return decimal.MaxValue;
            }
            else if (originalValue < (double)decimal.MinValue)
            {
                // The original value is too small
                return decimal.MinValue;
            }
            else
            {
                // The original value is out of the valid range
                return 0; // Round to zero
            }
        }

        public static Func<TArgs, TResult> Cache<TCacheKey, TArgs, TResult>(Func<TArgs, TResult> decorated, Func<TArgs, TCacheKey> genCacheKey)
        {
            var cache = new ConcurrentDictionary<TCacheKey, TResult>();
            return args =>
            {
                var key = genCacheKey(args);
                if (cache.TryGetValue(key, out var result))
                {
                    return result;
                }
                result = decorated(args);
                cache[key] = result;
                return result;
            };
        }
        public static Func<TArg1, TArg2, TResult> Cache<TCacheKey, TArg1, TArg2, TResult>(Func<TArg1, TArg2, TResult> decorated, Func<TArg1, TArg2, TCacheKey> genCacheKey)
        {
            var cache = new ConcurrentDictionary<TCacheKey, TResult>();
            return (arg1, arg2) =>
            {
                var key = genCacheKey(arg1, arg2);
                if (cache.TryGetValue(key, out var result))
                {
                    return result;
                }
                result = decorated(arg1, arg2);
                cache[key] = result;
                return result;
            };
        }

        public static Func<TArg1, TArg2, TArg3, TResult> Cache<TCacheKey, TArg1, TArg2, TArg3, TResult>(Func<TArg1, TArg2, TArg3, TResult> decorated, Func<TArg1, TArg2, TArg3, TCacheKey> genCacheKey)
        {
            var cache = new ConcurrentDictionary<TCacheKey, TResult>();
            return (arg1, arg2, arg3) =>
            {
                var key = genCacheKey(arg1, arg2, arg3);
                if (cache.TryGetValue(key, out var result))
                {
                    return result;
                }
                result = decorated(arg1, arg2, arg3);
                cache[key] = result;
                return result;
            };
        }

        public static Func<TArg1, TArg2, TArg3, TArg4, TResult> Cache<TCacheKey, TArg1, TArg2, TArg3, TArg4, TResult>(Func<TArg1, TArg2, TArg3, TArg4, TResult> decorated, Func<TArg1, TArg2, TArg3, TArg4, TCacheKey> genCacheKey)
        {
            var cache = new ConcurrentDictionary<TCacheKey, TResult>();
            return (arg1, arg2, arg3, arg4) =>
            {
                var key = genCacheKey(arg1, arg2, arg3, arg4);
                if (cache.TryGetValue(key, out var result))
                {
                    return result;
                }
                result = decorated(arg1, arg2, arg3, arg4);
                cache[key] = result;
                return result;
            };
        }

        public static Func<TArg1, TArg2, TArg3, TArg4, TArg5, TResult> Cache<TCacheKey, TArg1, TArg2, TArg3, TArg4, TArg5, TResult>(Func<TArg1, TArg2, TArg3, TArg4, TArg5, TResult> decorated, Func<TArg1, TArg2, TArg3, TArg4, TArg5, TCacheKey> genCacheKey)
        {
            var cache = new ConcurrentDictionary<TCacheKey, TResult>();
            return (arg1, arg2, arg3, arg4, arg5) =>
            {
                var key = genCacheKey(arg1, arg2, arg3, arg4, arg5);
                if (cache.TryGetValue(key, out var result))
                {
                    return result;
                }
                result = decorated(arg1, arg2, arg3, arg4, arg5);
                cache[key] = result;
                return result;
            };
        }

        public static QuantLib.Date DateQl(DateTime date)
        {
            return new QuantLib.Date(date.Day, (QuantLib.Month)date.Month, date.Year);
        }

        /// <summary>
        /// Presuming able to send exercise notice at about 17:30 on exercise day.
        /// If calculation_dt is a date only, presume it's 9:30 market open time.
        /// </summary>
        /// <param name="date"></param>
        /// <param name="calcDate"></param>
        /// <returns></returns>
        public static double ToTenor(DateTime date, DateTime calcDate)
        {
            var end = date.Date.AddHours(17.5);
            var begin = calcDate.TimeOfDay.TotalSeconds == 0 ? calcDate.Date.AddHours(9.5) : calcDate;
            return (end - begin).TotalDays / 365;
        }
        public static SSVIParamsPb[] IVSSSVIParamsToPb(Symbol underlying, Dictionary<DateTime, SSVIParamsRecord> input)
        {
            List<SSVIParamsPb> ssviParams = new();
            foreach (var p in input)
            {
                SSVIParamsPb p_pb = new()
                {
                    Underlying = underlying,
                    TenorDt = p.Key.ToString(DtFmtISO, CultureInfo.InvariantCulture),
                    ModelParams = new SSVIModelParamsPb() { Theta = p.Value.Theta, Rho = p.Value.Rho, Psi = p.Value.Psi },
                };
                ssviParams.Add(p_pb);
            }
            return ssviParams.ToArray();
        }

        public static OptionRight RightPb2Right(Core.IO.OptionRightPb right)
        {
            return right switch
            {
                Core.IO.OptionRightPb.Call => OptionRight.Call,
                Core.IO.OptionRightPb.Put => OptionRight.Put,
                _ => throw new NotImplementedException(),
            };
        }
        public class SweepScheduleCfg
        {
            public string MarketRegime;
            public string Start;
            public string End;
            public string Duration;
            public string Direction;
        }
        public class HedgeScheduleCfg
        {
            public string MarketRegime;
            public string Start;
            public string End;
            public string Direction;
            // Delta basis 0..4 (0-FwdRealizedVolatility .. 4-MvDelta), the same encoding as the global
            // EquityHedgeMode key. null = inherit the global setting.
            public byte? EquityHedgeMode;
            // Pricing 0-Agressive / 1-Mid / 2-Passive / 3-MicroPrice. null = inherit the global
            // EquityHedgePricingMode. The two used to share one field.
            public byte? EquityHedgePricingMode;
        }
        /// Runtime form of `HedgeScheduleCfg`: parsed regime/direction, time window as TimeSpans,
        /// and the equity hedge mode the schedule imposes while it is active.
        public class HedgeSchedule  // Linter not right. Used dynamically.
        {
            public MarketRegime MarketRegime;
            public TimeSpan Start;
            public TimeSpan End;
            public OrderDirection Direction;
            public byte? EquityHedgeMode;
            public byte? EquityHedgePricingMode;

            public HedgeSchedule(HedgeScheduleCfg cfg)
            {
                MarketRegime = Enum.Parse<MarketRegime>(cfg.MarketRegime);
                Start = AlgoConfig.GetTimeSpan(cfg.Start);
                End = AlgoConfig.GetTimeSpan(cfg.End);
                Direction = Enum.Parse<OrderDirection>(cfg.Direction);
                EquityHedgeMode = cfg.EquityHedgeMode;
                EquityHedgePricingMode = cfg.EquityHedgePricingMode;
            }
        }

        public class SweepSchedule
        {
            public MarketRegime MarketRegime;
            public TimeSpan Start;
            public TimeSpan End;
            public TimeSpan Duration;
            public OrderDirection Direction;

            public SweepSchedule(SweepScheduleCfg cfg)
            {
                MarketRegime = Enum.Parse<MarketRegime>(cfg.MarketRegime);
                Start = AlgoConfig.GetTimeSpan(cfg.Start);
                End = AlgoConfig.GetTimeSpan(cfg.End);
                Duration = AlgoConfig.GetTimeSpan(cfg.Duration);
                Direction = Enum.Parse<OrderDirection>(cfg.Direction);
            }
        }
    }
}
