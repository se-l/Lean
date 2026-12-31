using System;
using System.Collections.Generic;
using System.Globalization;
using QuantConnect.Logging;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Deterministic tick-driven price-jump burst alerter (no volume, no RNG, no external service).
    ///
    /// On every equity quote tick it keeps a short ring buffer of mid prices and measures the
    /// absolute mid return over <c>OfiBurstLookbackMs</c>. A move at or above
    /// <c>OfiBurstJumpBps</c> (per underlying, "_" default) triggers an offline state:
    /// existing option quotes are cancelled and new option quotes are blocked for
    /// <c>OfiBurstOfflineSeconds</c>; any new trigger while offline extends the timer.
    /// It does NOT block TargetPortfolio requests (that is NoThetaQuotingPeriods' job).
    ///
    /// State and configuration live in one instance owned by <see cref="Foundations"/>; the
    /// alerter is fed from OnDataCore's equity tick loop and queried by the option quoting gates.
    /// </summary>
    public sealed class OfiBurstAlerter
    {
        private readonly Foundations _algo;
        private readonly FoundationsConfig _cfg;
        private readonly Dictionary<Symbol, State> _states = new();

        private sealed class QuotePoint
        {
            public long Ticks;
            public decimal Mid;
        }

        private sealed class State
        {
            public readonly List<QuotePoint> Points = new();
            public DateTime OfflineUntilUtc;
            public DateTime NextHeartbeatUtc;
            public DateTime NextExtendLogUtc;
            public DateTime NextCancelSweepUtc;
            public DateTime NextAliveLogUtc;
            public long TicksSinceAlive;
            public long MoveSamplesSinceAlive;
            public long TotalTicks;
            public double MaxAbsMoveBpsSinceAlive;
            public double LastMoveBps;
            public decimal LastBid;
            public decimal LastAsk;
            public decimal LastMid;
            public int Triggers;
            public DateTime LastBlackoutLogDate = DateTime.MinValue;
            public readonly Dictionary<string, DateTime> BlockedLogAt = new();
        }

        public OfiBurstAlerter(Foundations algo, FoundationsConfig cfg)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
        }

        public bool Enabled => _cfg.OfiBurstAlerterEnabled;

        /// <summary>
        /// Feed one equity quote tick. Call from OnDataCore's equity tick loop.
        /// </summary>
        public void OnTick(Symbol underlying, decimal bid, decimal ask, DateTime nowUtc)
        {
            if (!Enabled) return;
            if (bid <= 0m || ask <= 0m || ask < bid) return;

            State state = GetState(underlying);

            // Scheduled theta blackout owns this interval; do not accumulate bursts there so the
            // open spike cannot keep the OFI timer alive past the NoThetaQuotingPeriods end.
            if (_algo.IsInNoThetaQuotingPeriod(underlying))
            {
                state.NextAliveLogUtc = DateTime.MinValue;
                state.TicksSinceAlive = 0;
                state.MoveSamplesSinceAlive = 0;
                state.MaxAbsMoveBpsSinceAlive = 0;
                if (state.Points.Count > 0 || state.OfflineUntilUtc != DateTime.MinValue)
                {
                    bool wasOfflineBlackout = state.OfflineUntilUtc > nowUtc;
                    state.Points.Clear();
                    state.OfflineUntilUtc = DateTime.MinValue;
                    state.NextHeartbeatUtc = DateTime.MinValue;
                    state.NextCancelSweepUtc = DateTime.MinValue;
                    if (wasOfflineBlackout) MetricOffline(underlying, 0);
                    if (state.LastBlackoutLogDate.Date != _algo.Time.Date)
                    {
                        state.LastBlackoutLogDate = _algo.Time.Date;
                        LogEvent(underlying, "BLACKOUT_SKIP", ("reason", "NoThetaQuotingPeriods"),
                            ("was_offline", wasOfflineBlackout.ToString()), ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));
                    }
                }
                return;
            }

            UpdateExpiry(underlying, state, nowUtc);

            // While offline, sweep newly-live option tickets (e.g. an order that was New when the
            // trigger fired and reached the book after the latency window).
            if (state.OfflineUntilUtc > nowUtc &&
                _cfg.OfiBurstCancelQuotesOnTrigger &&
                nowUtc >= state.NextCancelSweepUtc)
            {
                state.NextCancelSweepUtc = nowUtc.AddSeconds(Math.Max(0.1, _cfg.OfiBurstCancelSweepSeconds));
                int canceledSweep = _algo.CancelOptionTicketsForUnderlying(underlying, "OFI_BURST_OFFLINE_SWEEP");
                if (canceledSweep > 0)
                {
                    LogEvent(underlying, "CANCEL_QUOTES_SWEEP",
                        ("canceled", canceledSweep.ToString(CultureInfo.InvariantCulture)),
                        ("remaining_s", (state.OfflineUntilUtc - nowUtc).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)),
                        ("reason", "OFI_BURST_OFFLINE_SWEEP"));
                }
            }

            decimal mid = (bid + ask) / 2m;
            state.TotalTicks++;
            state.TicksSinceAlive++;
            state.LastBid = bid;
            state.LastAsk = ask;
            state.LastMid = mid;
            if (state.NextAliveLogUtc == DateTime.MinValue && _cfg.OfiBurstAliveLogSeconds > 0)
            {
                state.NextAliveLogUtc = nowUtc.AddSeconds(Math.Max(1.0, _cfg.OfiBurstAliveLogSeconds));
                state.TicksSinceAlive = 1;
                state.MoveSamplesSinceAlive = 0;
                state.MaxAbsMoveBpsSinceAlive = 0;
            }

            long ticks = nowUtc.Ticks;
            if (state.Points.Count > 0 && state.Points[^1].Ticks == ticks)
            {
                // Multiple ticks can arrive in one slice; keep the latest mid for that stamp.
                state.Points[^1].Mid = mid;
            }
            else
            {
                state.Points.Add(new QuotePoint { Ticks = ticks, Mid = mid });
            }

            double lookbackMs = Math.Max(1, _cfg.OfiBurstLookbackMs);
            double bufferSeconds = Math.Max(_cfg.OfiBurstBufferSeconds, lookbackMs / 1000.0 * 3.0);
            long cutoff = ticks - (long)(bufferSeconds * TimeSpan.TicksPerSecond);
            int drop = 0;
            while (drop < state.Points.Count && state.Points[drop].Ticks < cutoff) drop++;
            if (drop > 0) state.Points.RemoveRange(0, drop);

            long anchorTicks = ticks - (long)(lookbackMs * TimeSpan.TicksPerMillisecond);
            QuotePoint anchor = null;
            for (int i = state.Points.Count - 2; i >= 0; i--)
            {
                if (state.Points[i].Ticks <= anchorTicks)
                {
                    anchor = state.Points[i];
                    break;
                }
            }
            double thresholdBps = JumpBps(underlying);
            double moveBps = 0;
            bool haveMove = anchor != null && anchor.Mid > 0m;
            if (haveMove)
            {
                moveBps = (double)((mid / anchor.Mid) - 1m) * 1e4;
                state.MoveSamplesSinceAlive++;
                state.LastMoveBps = moveBps;
                state.MaxAbsMoveBpsSinceAlive = Math.Max(state.MaxAbsMoveBpsSinceAlive, Math.Abs(moveBps));
            }
            if (!haveMove || Math.Abs(moveBps) < thresholdBps)
            {
                LogAliveIfDue(underlying, state, nowUtc, thresholdBps, lookbackMs);
                return;
            }

            bool wasOffline = state.OfflineUntilUtc > nowUtc;
            DateTime newUntil = nowUtc.AddSeconds(Math.Max(0.001, _cfg.OfiBurstOfflineSeconds));
            if (state.OfflineUntilUtc > newUntil)
            {
                newUntil = state.OfflineUntilUtc;
            }
            state.OfflineUntilUtc = newUntil;
            state.Triggers++;
            state.NextHeartbeatUtc = nowUtc.AddSeconds(Math.Max(0.5, _cfg.OfiBurstHeartbeatSeconds));
            if (wasOffline == false)
            {
                state.NextCancelSweepUtc = nowUtc.AddSeconds(Math.Max(0.1, _cfg.OfiBurstCancelSweepSeconds));
                state.NextAliveLogUtc = DateTime.MinValue;
                state.TicksSinceAlive = 0;
                state.MoveSamplesSinceAlive = 0;
                state.MaxAbsMoveBpsSinceAlive = 0;
            }

            bool logThisTrigger = !wasOffline ||
                                  nowUtc >= state.NextExtendLogUtc ||
                                  _cfg.OfiBurstLogExtendThrottleSeconds <= 0;
            if (logThisTrigger)
            {
                state.NextExtendLogUtc = nowUtc.AddSeconds(Math.Max(0, _cfg.OfiBurstLogExtendThrottleSeconds));
                LogEvent(underlying, wasOffline ? "TIMER_EXTEND" : "TRIGGER",
                    ("mid_before", anchor.Mid.ToString("0.####", CultureInfo.InvariantCulture)),
                    ("mid_now", mid.ToString("0.####", CultureInfo.InvariantCulture)),
                    ("move_bps", moveBps.ToString("0.###", CultureInfo.InvariantCulture)),
                    ("threshold_bps", thresholdBps.ToString("0.###", CultureInfo.InvariantCulture)),
                    ("lookback_ms", lookbackMs.ToString("0", CultureInfo.InvariantCulture)),
                    ("bid", bid.ToString("0.####", CultureInfo.InvariantCulture)),
                    ("ask", ask.ToString("0.####", CultureInfo.InvariantCulture)),
                    ("offline_s", _cfg.OfiBurstOfflineSeconds.ToString("0.###", CultureInfo.InvariantCulture)),
                    ("offline_until_utc", newUntil.ToString("O")),
                    ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));
            }

            if (!wasOffline)
            {
                MetricOffline(underlying, 1);
                if (_cfg.OfiBurstCancelQuotesOnTrigger)
                {
                    int canceled = _algo.CancelOptionTicketsForUnderlying(underlying,
                        $"OFI_BURST move={moveBps:0.0}bps lookbackMs={lookbackMs:0}");
                    LogEvent(underlying, "CANCEL_QUOTES",
                        ("move_bps", moveBps.ToString("0.###", CultureInfo.InvariantCulture)),
                        ("canceled", canceled.ToString(CultureInfo.InvariantCulture)),
                        ("reason", "OFI_BURST"));
                }
            }
            else if (nowUtc >= state.NextHeartbeatUtc)
            {
                LogHeartbeat(underlying, state, nowUtc);
                state.NextHeartbeatUtc = nowUtc.AddSeconds(Math.Max(0.5, _cfg.OfiBurstHeartbeatSeconds));
            }
        }

        /// <summary>
        /// True while the alerter's offline timer is active for this underlying.
        /// </summary>
        public bool IsOffline(Symbol underlying, DateTime nowUtc)
        {
            if (!Enabled) return false;
            if (!_states.TryGetValue(underlying, out State state)) return false;
            UpdateExpiry(underlying, state, nowUtc);
            return state.OfflineUntilUtc > nowUtc;
        }

        /// <summary>
        /// Logs a blocked option-quoting gate, throttled per (underlying, gate). Called from the
        /// Foundations quoting gates so the suppression is visible in the logs.
        /// </summary>
        public void LogBlocked(Symbol underlying, DateTime nowUtc, string gate)
        {
            if (!Enabled) return;
            if (!_states.TryGetValue(underlying, out State state)) return;
            UpdateExpiry(underlying, state, nowUtc);
            if (state.OfflineUntilUtc <= nowUtc) return;

            double throttle = Math.Max(0, _cfg.OfiBurstBlockedLogThrottleSeconds);
            if (state.BlockedLogAt.TryGetValue(gate, out DateTime last) &&
                throttle > 0 && nowUtc < last.AddSeconds(throttle))
            {
                return;
            }
            state.BlockedLogAt[gate] = nowUtc;
            LogEvent(underlying, "BLOCKED",
                ("gate", gate),
                ("remaining_s", (state.OfflineUntilUtc - nowUtc).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)),
                ("offline_until_utc", state.OfflineUntilUtc.ToString("O")),
                ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));
        }

        private State GetState(Symbol underlying)
        {
            if (!_states.TryGetValue(underlying, out State state))
            {
                state = new State();
                _states[underlying] = state;
            }
            return state;
        }

        private void UpdateExpiry(Symbol underlying, State state, DateTime nowUtc)
        {
            if (state.OfflineUntilUtc == DateTime.MinValue || nowUtc < state.OfflineUntilUtc) return;
            DateTime expired = state.OfflineUntilUtc;
            state.OfflineUntilUtc = DateTime.MinValue;
            state.NextHeartbeatUtc = DateTime.MinValue;
            state.NextAliveLogUtc = _cfg.OfiBurstAliveLogSeconds > 0
                ? nowUtc.AddSeconds(Math.Max(1.0, _cfg.OfiBurstAliveLogSeconds))
                : DateTime.MinValue;
            state.TicksSinceAlive = 0;
            state.MoveSamplesSinceAlive = 0;
            state.MaxAbsMoveBpsSinceAlive = 0;
            MetricOffline(underlying, 0);
            LogEvent(underlying, "REOPEN",
                ("expired_utc", expired.ToString("O")),
                ("overdue_ms", ((nowUtc - expired).TotalMilliseconds).ToString("0", CultureInfo.InvariantCulture)),
                ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));
        }

        private void LogAliveIfDue(Symbol underlying, State state, DateTime nowUtc,
                                   double thresholdBps, double lookbackMs)
        {
            if (_cfg.OfiBurstAliveLogSeconds <= 0 || state.NextAliveLogUtc == DateTime.MinValue) return;
            if (nowUtc < state.NextAliveLogUtc) return;

            LogEvent(underlying, "ALIVE",
                ("state", "ONLINE"),
                ("ticks", state.TicksSinceAlive.ToString(CultureInfo.InvariantCulture)),
                ("total_ticks", state.TotalTicks.ToString(CultureInfo.InvariantCulture)),
                ("samples", state.Points.Count.ToString(CultureInfo.InvariantCulture)),
                ("move_samples", state.MoveSamplesSinceAlive.ToString(CultureInfo.InvariantCulture)),
                ("mid", state.LastMid.ToString("0.####", CultureInfo.InvariantCulture)),
                ("bid", state.LastBid.ToString("0.####", CultureInfo.InvariantCulture)),
                ("ask", state.LastAsk.ToString("0.####", CultureInfo.InvariantCulture)),
                ("move_bps", state.LastMoveBps.ToString("0.###", CultureInfo.InvariantCulture)),
                ("max_abs_move_bps", state.MaxAbsMoveBpsSinceAlive.ToString("0.###", CultureInfo.InvariantCulture)),
                ("threshold_bps", thresholdBps.ToString("0.###", CultureInfo.InvariantCulture)),
                ("lookback_ms", lookbackMs.ToString("0", CultureInfo.InvariantCulture)),
                ("alive_interval_s", _cfg.OfiBurstAliveLogSeconds.ToString("0.#", CultureInfo.InvariantCulture)),
                ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));

            state.NextAliveLogUtc = nowUtc.AddSeconds(Math.Max(1.0, _cfg.OfiBurstAliveLogSeconds));
            state.TicksSinceAlive = 0;
            state.MoveSamplesSinceAlive = 0;
            state.MaxAbsMoveBpsSinceAlive = 0;
        }

        private void LogHeartbeat(Symbol underlying, State state, DateTime nowUtc)
        {
            LogEvent(underlying, "HEARTBEAT",
                ("remaining_s", (state.OfflineUntilUtc - nowUtc).TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)),
                ("offline_until_utc", state.OfflineUntilUtc.ToString("O")),
                ("triggers", state.Triggers.ToString(CultureInfo.InvariantCulture)));
            MetricOffline(underlying, 1);
        }

        private double JumpBps(Symbol underlying)
        {
            Dictionary<string, double> map = _cfg.OfiBurstJumpBps;
            if (map != null && map.Count > 0)
            {
                if (map.TryGetValue(underlying.Value, out double value)) return value;
                if (map.TryGetValue(AlgoConfig.CfgDefault, out value)) return value;
            }
            return 20.0;
        }

        private void LogEvent(Symbol underlying, string evt, params (string Key, string Value)[] fields)
        {
            var kwargs = new Dictionary<string, string>
            {
                { "topic", "OFI" },
                { "event", evt },
                { "underlying", underlying.Value },
                { "utc", _algo.UtcTime.ToString("O") },
            };
            foreach ((string key, string value) in fields)
            {
                kwargs[key] = value;
            }
            _algo.QuickLog(kwargs);
        }

        private void MetricOffline(Symbol underlying, double value)
        {
            OpenTelemetryLogHandler.Metric("lean.ofi.offline", value,
                new[] { new KeyValuePair<string, object>("underlying", underlying.Value) });
        }
    }
}
