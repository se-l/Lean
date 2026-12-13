/*
 * R2IcebergDataFeed — backtest data feed over the R2 warehouse, through R2LocalCatalog, which
 * reads every table through the Trino coordinator (see R2LocalCatalog.cs).
 *
 * EVERY (asset class, tick kind, resolution) IS SERVED FROM ITS OWN WAREHOUSE TABLE. The
 * subscription shape is translated once, by R2Warehouse, into one of the twenty tables:
 *
 *     tick subscription   -> {equity,option}_{trade,quote}_tick        (passthrough)
 *     second/minute/hour/daily subscription -> {equity,option}_{trade,quote}_bar_<resolution>
 *
 * A bar subscription reads the warehouse's BARS, not ticks it re-consolidates. The bars are a real
 * product, built from the tick tables by one code path on the loader side (Fino's consolidation
 * step), so the tick tables stay the single source of truth and this feed stays a reader. That is a
 * change from the earlier cut, which consolidated ticks in-process with the engine's own
 * consolidator classes: correct by construction, but it made Lean the aggregator — and a daily
 * subscription then meant pushing a session of ticks through the engine to obtain four numbers.
 * With bar tables present there is nothing left to consolidate here, which is why no consolidator,
 * no pending queue and no Scan() remain in this file.
 *
 * Deliberate decisions kept from the earlier cut, all learned the hard way:
 *
 * - The user-defined universe (Lean creates one for every AddEquity security) IS SERVED, via
 *   TimeTriggeredUniverseSubscriptionEnumeratorFactory exactly as FileSystemDataFeed does. Without
 *   it the universe subscription ends immediately and the added security never gets a data
 *   subscription at all — the engine logs no feed, only a skipped run.
 *
 * - No cache, no staging on this side: reads go through the coordinator, which owns the file reads
 *   and the Iceberg metadata. The earlier "materialize a session before running" contract is gone.
 *
 * A session with no rows is silent: bars are sparse by construction and the warehouse may simply
 * not carry that symbol-day. A symbol the warehouse does not carry ends its subscription with a
 * loud log, as does a subscription shape that maps to no table. Read failures (coordinator/HTTP) are
 * loud too: Log.Error naming the session.
 */

using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;

using QuantConnect.Data;
using QuantConnect.Data.UniverseSelection;
using QuantConnect.Interfaces;
using QuantConnect.Lean.Engine.DataFeeds;
using QuantConnect.Lean.Engine.DataFeeds.Enumerators.Factories;
using QuantConnect.Lean.Engine.Results;
using QuantConnect.Logging;
using QuantConnect.Packets;
using QuantConnect.Securities;

namespace QuantConnect.Lean.DataSource.R2
{
    /// <summary>
    /// Serves Lean subscriptions out of the R2 warehouse through R2LocalCatalog, which reads every
    /// table through the Trino coordinator.
    /// </summary>
    [InheritedExport(typeof(IDataFeed))]
    public class R2IcebergDataFeed : IDataFeed
    {
        private IAlgorithm _algorithm;
        private IFactorFileProvider _factorFileProvider;
        private IDataProvider _dataProvider;
        private ITimeProvider _timeProvider;
        private MarketHoursDatabase _marketHoursDatabase;
        private R2LocalCatalog _catalog;
        private R2TickReader _ticks;
        private R2BarReader _bars;
        private R2SurfaceReader _surfaces;
        private volatile bool _exited;

        public bool IsActive => !_exited;

        public void Initialize(IAlgorithm algorithm,
            AlgorithmNodePacket job,
            IResultHandler resultHandler,
            IMapFileProvider mapFileProvider,
            IFactorFileProvider factorFileProvider,
            IDataProvider dataProvider,
            IDataFeedSubscriptionManager subscriptionManager,
            IDataFeedTimeProvider dataFeedTimeProvider,
            IDataChannelProvider dataChannelProvider)
        {
            _algorithm = algorithm;
            _factorFileProvider = factorFileProvider;
            _dataProvider = dataProvider;
            _timeProvider = dataFeedTimeProvider.FrontierTimeProvider;
            _marketHoursDatabase = MarketHoursDatabase.FromDataFolder();

            // Shared with the history provider: one coordinator connection and one set of caches
            // (see R2LocalCatalog.Shared).
            _catalog = R2LocalCatalog.Shared;
            _ticks = new R2TickReader(_catalog);
            _bars = new R2BarReader(_catalog);
            _surfaces = new R2SurfaceReader(_catalog);

            Log.Trace($"R2IcebergDataFeed: {_catalog.DescribeRoutes()}. " +
                      $"Tables: {R2Warehouse.AllTables.Count} " +
                      $"({string.Join(", ", R2Warehouse.AllTables)}) + {R2Warehouse.FeaturesTable} " +
                      "for volatility subscriptions");
        }

        public Subscription CreateSubscription(SubscriptionRequest request)
        {
            if (request.IsUniverseSubscription)
            {
                return CreateUniverseSubscription(request);
            }

            var config = request.Configuration;

            // Open interest: the warehouse holds none, so every OI request is answered with zeros
            // rather than refused. Keyed on TickType, not Type: at tick resolution Lean's
            // GetDataType returns typeof(Tick) for an OI subscription, so the type is not reliable.
            if (R2OpenInterest.IsRequested(config.TickType))
            {
                Log.Trace($"R2IcebergDataFeed: {config.Symbol} {config.Resolution} {config.Type.Name} " +
                          "-> no open interest in the warehouse; serving a zero series");
                var zeroOpenInterest = R2OpenInterest
                    .ZeroSeries(config.Symbol,
                        request.StartTimeUtc.ConvertFromUtc(TimeZones.NewYork),
                        request.EndTimeUtc.ConvertFromUtc(TimeZones.NewYork))
                    .GetEnumerator();
                return SubscriptionUtils.CreateAndScheduleWorker(request, zeroOpenInterest, _factorFileProvider,
                    true, _algorithm.Settings.DailyStrictEndTimeEnabled);
            }

            // Volatility (IV) subscriptions, served from the features table and consolidated to the
            // requested resolution. The feed sees a SecurityType.Base custom data symbol whose
            // Underlying is the option contract (AddData<VolatilityQuoteBar>(contract, resolution));
            // a history request carries the contract itself. Both key the table by the contract.
            // The day the subscription starts on, in ET: the day-scoped symbol index answers every
            // contract of the chain from one query instead of one scan per contract.
            var startDayEt = request.StartTimeUtc.ConvertFromUtc(TimeZones.NewYork).Date;
            // Per-subscription timing: 2,000 second-resolution subscriptions took 7 minutes in one
            // run (~206 ms each) with almost no warehouse lines — so the cost is per-subscription
            // work, not scans. The label splits the ticker resolve from the rest, which points at
            // the enumerator setup when the resolve is fast.
            var subscribeWatch = System.Diagnostics.Stopwatch.StartNew();
            long resolveMs = 0;

            // Precomputed SSVI surfaces: one row per event keyed by UNDERLYING + recipe, delivered as
            // a BaseData point whose EndTime is the availability instant. The recipe is a run-level
            // setting (surface-id), not a per-subscription argument: the id is the identity of the
            // fitted product, and a backtest must name the exact product it claims to reproduce.
            if (R2SurfaceStore.IsRequested(config.Type))
            {
                // Both recipes in ONE read when they differ: rows carry their own surface_id and the
                // algorithm routes them (execution -> pricing, risk -> greeks/hedging).
                var surfaceIds = R2SurfaceStore.ConfiguredSurfaceIds();
                var surfaceSymbol = config.Symbol;
                Log.Trace($"R2IcebergDataFeed: {config.Symbol} {config.Type.Name} " +
                          $"-> {R2SurfaceStore.Table}[{string.Join(",", surfaceIds)}]");
                var surfaceEnumerator = GetEnumerator(request, R2SurfaceStore.Table,
                    day => _surfaces.Read(surfaceSymbol, surfaceIds, day)).GetEnumerator();
                return SubscriptionUtils.CreateAndScheduleWorker(request, surfaceEnumerator,
                    _factorFileProvider, true, _algorithm.Settings.DailyStrictEndTimeEnabled);
            }

            // The subscription shape decides the table, in one place, before any I/O.
            if (!R2Warehouse.TryResolveTable(config.SecurityType, config.TickType, config.Resolution,
                    out var table, out var mappingError))
            {
                Log.Error($"R2IcebergDataFeed: {config.Symbol} {config.Resolution} {config.Type.Name} " +
                          $"({config.TickType}) has no warehouse table: {mappingError} — ending subscription");
                return SubscriptionUtils.CreateAndScheduleWorker(request, null, _factorFileProvider, false,
                    _algorithm.Settings.DailyStrictEndTimeEnabled);
            }

            // Resolved once per subscription. Throws on transport failure (fail fast, loudly);
            // null means "the warehouse does not carry this symbol" (e.g. the SPY benchmark).
            var ticker = _ticks.ResolveSymbol(config.Symbol, table, startDayEt);
            resolveMs = subscribeWatch.ElapsedMilliseconds;
            if (ticker == null)
            {
                Log.Error($"R2IcebergDataFeed: {config.Symbol} not carried by {table.Name} — " +
                          "ending subscription");
                return SubscriptionUtils.CreateAndScheduleWorker(request, null, _factorFileProvider, false,
                    _algorithm.Settings.DailyStrictEndTimeEnabled);
            }

            Log.Trace($"R2IcebergDataFeed: {config.Symbol} {config.Resolution} {config.Type.Name} " +
                      $"-> {table.Name} as ticker {ticker} " +
                      $"[{request.StartTimeUtc:yyyy-MM-dd HH:mm}..{request.EndTimeUtc:yyyy-MM-dd HH:mm}Z, " +
                      $"resolve {resolveMs} ms, total {subscribeWatch.ElapsedMilliseconds} ms]");

                 var enumerator = GetEnumerator(request, table.Name,
                day => Read(config.Symbol, ticker, table, day)).GetEnumerator();
            var worker = SubscriptionUtils.CreateAndScheduleWorker(request, enumerator, _factorFileProvider, true,
                _algorithm.Settings.DailyStrictEndTimeEnabled);
            Log.Trace($"R2IcebergDataFeed: {config.Symbol} {table.Name} subscribed in " +
                      $"{subscribeWatch.ElapsedMilliseconds} ms (enumerator+worker " +
                      $"{subscribeWatch.ElapsedMilliseconds - resolveMs} ms)");
            return worker;
        }

        private Subscription CreateUniverseSubscription(SubscriptionRequest request)
        {
            IEnumerator<BaseData> enumerator = null;
            if (request.Universe is ITimeTriggeredUniverse timeTriggered)
            {
                var factory = new TimeTriggeredUniverseSubscriptionEnumeratorFactory(
                    timeTriggered, _marketHoursDatabase, _timeProvider);
                enumerator = factory.CreateEnumerator(request, _dataProvider);
            }
            else
            {
                Log.Error($"R2IcebergDataFeed: universe {request.Configuration.Symbol} is not time-triggered — " +
                          "ending subscription");
            }

            if (request.Universe is UserDefinedUniverse)
            {
                // No worker task for the user-defined universe: AddData()/RemoveSecurity() injections
                // happen on the algorithm thread and must not race a worker (see FileSystemDataFeed).
                return SubscriptionUtils.Create(request, enumerator, _algorithm.Settings.DailyStrictEndTimeEnabled);
            }

            return SubscriptionUtils.CreateAndScheduleWorker(request, enumerator, _factorFileProvider, false,
                _algorithm.Settings.DailyStrictEndTimeEnabled);
        }

        public void RemoveSubscription(Subscription subscription)
        {
        }

        public void Exit()
        {
            _exited = true;
        }

        /// <summary>
        /// Session-by-session stream for one subscription, in exchange (ET) time: raw ticks for a
        /// tick table, warehouse bars for a bar table, consolidated IV bars for the features table.
        /// Nothing is bucketed here — <paramref name="readSession"/> yields one session already
        /// shaped, and <paramref name="source"/> names it in the read-failure log.
        /// </summary>
        private IEnumerable<BaseData> GetEnumerator(SubscriptionRequest request, string source,
            Func<DateTime, IEnumerable<BaseData>> readSession)
        {
            var config = request.Configuration;

            // The engine applies Security.DataFilter only in SubscriptionFilterEnumerator, which
            // FileSystemDataFeed wraps around its own streams. This feed owns its enumerators, so the
            // security filter has to run here or Security.SetDataFilter is inert under R2.
            _algorithm.Securities.TryGetValue(config.Symbol, out var security);

            // Data outside the request window must not leak (mirrors the engine's own enumerator stacks).
            var startEt = request.StartTimeUtc.ConvertFromUtc(TimeZones.NewYork);
            var endEt = request.EndTimeUtc.ConvertFromUtc(TimeZones.NewYork);

            // Time-to-first-point: the subscription label measures creation only (the worker just
            // builds this enumerator), so the cost you see as "a second per symbol" lands here, on
            // the first MoveNext that yields data. This records it per subscription and names the
            // day it came from.
            var firstReadWatch = System.Diagnostics.Stopwatch.StartNew();
            var firstReadLogged = false;

            // Register with the catalog's session floor for the life of this enumerator. The floor is
            // the OLDEST day any live enumerator is working on, never the day one of them has read
            // ahead to: a contract with no quotes today scans forward to its next session, and if
            // that raised the floor the session actually being replayed would become evictable.
            var replay = R2LocalCatalog.Shared.BeginReplay();
            try
            {
                for (var day = startEt.Date; day <= endEt.Date; day = day.AddDays(1))
                {
                    // Weekends carry no sessions; the loader does no discovery for them either.
                    if (day.DayOfWeek == DayOfWeek.Saturday || day.DayOfWeek == DayOfWeek.Sunday)
                    {
                        continue;
                    }

                    R2LocalCatalog.Shared.AdvanceReplay(replay, day);

                    var stream = readSession(day);
                    using (var enumerator = stream.GetEnumerator())
                    {
                        while (true)
                        {
                            BaseData point;
                            try
                            {
                                if (!enumerator.MoveNext())
                                {
                                    break;
                                }
                                point = enumerator.Current;
                            }
                            catch (Exception exception)
                            {
                                Log.Error($"R2IcebergDataFeed: read failed for {config.Symbol.Value} {day:yyyy-MM-dd} " +
                                          $"({source}) — session skipped: {exception.Message}");
                                break;
                            }

                            if (point.Time < startEt || point.Time > endEt)
                            {
                                continue;
                            }

                            if (security?.DataFilter != null
                                && point.DataType != MarketDataType.Auxiliary
                                && !security.DataFilter.Filter(security, point))
                            {
                                continue;
                            }

                            if (!firstReadLogged)
                            {
                                firstReadLogged = true;
                                Log.Trace($"R2IcebergDataFeed: {config.Symbol} {source} first point after " +
                                          $"{firstReadWatch.ElapsedMilliseconds} ms ({day:yyyy-MM-dd}, " +
                                          $"scan from {startEt:yyyy-MM-dd})");
                            }

                            yield return point;
                        }
                    }
                }
            }
            finally
            {
                R2LocalCatalog.Shared.EndReplay(replay);
            }
        }

        /// <summary>One session of the table's data, as Lean objects in exchange time.</summary>
        private IEnumerable<BaseData> Read(Symbol symbol, string ticker, R2Table table, DateTime day)
        {
            if (!table.IsBar)
            {
                // Tick subscription: passthrough, so the engine's own aggregators (live and backtest)
                // see the same stream they would from any other tick source.
                return table.IsQuote
                    ? (IEnumerable<BaseData>)_ticks.ReadQuotes(symbol, ticker, table, day)
                    : _ticks.ReadTrades(symbol, ticker, table, day);
            }

            return table.IsQuote
                ? (IEnumerable<BaseData>)_bars.ReadQuoteBars(symbol, ticker, table, day)
                : _bars.ReadTradeBars(symbol, ticker, table, day);
        }
    }
}
