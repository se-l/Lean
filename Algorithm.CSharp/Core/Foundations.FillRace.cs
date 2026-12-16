using System;
using System.Collections.Generic;
using System.Globalization;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public partial class Foundations
    {
        private readonly Dictionary<Symbol, FillRaceFeatureState> _fillRaceStates = new();
        private readonly Dictionary<Symbol, DateTime> _fillRaceStateDates = new();
        private readonly Dictionary<Symbol, DateTime> _fillRaceLastLog = new();
        private readonly Dictionary<Symbol, DateTime> _fillRaceFallbackLog = new();
        private FillRaceHedgeModel _fillRaceModel;
        private bool _fillRaceModelLoadAttempted;
        private string _fillRaceModelError;

        /// <summary>
        /// Feed every accepted equity quote/trade tick into the FillRace online feature state.
        /// Runs before the warm-up early return so history is already warm at the first live slice.
        /// </summary>
        private void UpdateFillRaceState(Slice slice)
        {
            if (slice?.Ticks == null) return;
            foreach (var kv in slice.Ticks)
            {
                Symbol symbol = kv.Key;
                if (symbol.SecurityType != SecurityType.Equity) continue;
                if (Cfg?.Ticker == null || !Cfg.Ticker.Contains(symbol.Value)) continue;
                if (kv.Value == null) continue;

                if (!_fillRaceStates.TryGetValue(symbol, out FillRaceFeatureState state))
                {
                    state = new FillRaceFeatureState();
                    _fillRaceStates[symbol] = state;
                }
                foreach (Tick tick in kv.Value)
                {
                    if (tick == null) continue;
                    DateTime day = tick.EndTime.Date;
                    if (!_fillRaceStateDates.TryGetValue(symbol, out DateTime lastDay) || lastDay != day)
                    {
                        state.Reset();
                        _fillRaceStateDates[symbol] = day;
                    }
                    double t = tick.EndTime.Ticks / (double)TimeSpan.TicksPerSecond;
                    if (tick.TickType == TickType.Quote)
                    {
                        if (tick.BidPrice <= 0 || tick.AskPrice <= 0) continue;
                        state.UpdateQuote(t, (double)tick.BidPrice, (double)tick.AskPrice,
                                          (double)tick.BidSize, (double)tick.AskSize);
                    }
                    else if (tick.TickType == TickType.Trade)
                    {
                        if (tick.Price <= 0 || tick.Quantity <= 0) continue;
                        state.UpdateTrade(t, (double)tick.Price, (double)tick.Quantity);
                    }
                }
            }
        }

        private FillRaceHedgeModel GetFillRaceModel()
        {
            if (_fillRaceModelLoadAttempted) return _fillRaceModel;
            _fillRaceModelLoadAttempted = true;
            string dir = Cfg?.EquityHedgeFillRaceModelDir;
            if (string.IsNullOrWhiteSpace(dir))
                dir = Environment.GetEnvironmentVariable("FILL_RACE_MODEL_DIR");
            if (string.IsNullOrWhiteSpace(dir))
            {
                _fillRaceModelError = "EquityHedgeFillRaceModelDir / FILL_RACE_MODEL_DIR not set";
                Log($"FillRace: model not configured ({_fillRaceModelError}); falling back to MicroPrice");
                return null;
            }
            try
            {
                _fillRaceModel = FillRaceHedgeModel.Load(dir);
                Log($"FillRace: loaded model dir={dir} features={_fillRaceModel.NumFeatures} twoHead={_fillRaceModel.HasTwoHead}");
            }
            catch (Exception ex)
            {
                _fillRaceModelError = ex.Message;
                Log($"FillRace: failed to load model from {dir}: {ex.Message}; falling back to MicroPrice");
                _fillRaceModel = null;
            }
            return _fillRaceModel;
        }

        private void LogFillRaceFallback(Symbol symbol, string reason)
        {
            if (_fillRaceFallbackLog.TryGetValue(symbol, out DateTime last) && Time - last < TimeSpan.FromSeconds(60))
                return;
            _fillRaceFallbackLog[symbol] = Time;
            Log($"FillRace: {symbol} mode=4 fallback=MicroPrice reason={reason}");
        }

        /// <summary>
        /// FillRace pricing mode: score all passive levels with the GBT ensemble and pick the
        /// cheapest expected execution cost, or cross at the touch if none beats crossing.
        /// </summary>
        private decimal EquityHedgeFillRaceLimit(Equity equity, OrderDirection direction, OrderTicket ticket)
        {
            FillRaceHedgeModel model = GetFillRaceModel();
            Symbol symbol = equity.Symbol;
            if (model == null)
            {
                LogFillRaceFallback(symbol, "model not loaded: " + _fillRaceModelError);
                return EquityHedgeMicroPriceLimit(equity, direction, ticket);
            }
            if (!_fillRaceStates.TryGetValue(symbol, out FillRaceFeatureState state) || !state.HasQuote)
            {
                LogFillRaceFallback(symbol, "no feature state / quote");
                return EquityHedgeMicroPriceLimit(equity, direction, ticket);
            }

            double side = direction == OrderDirection.Buy ? 1.0 : -1.0;
            TimeSpan local = equity.LocalTime.TimeOfDay;
            double todMin = (local - TimeSpan.FromHours(9.5)).TotalMinutes;
            double ttcMin = (TimeSpan.FromHours(16.0) - local).TotalMinutes;
            FillRaceDecision d = model.Decide(state, state.LatestT, side, todMin, ttcMin);
            if (!d.Valid)
            {
                LogFillRaceFallback(symbol, "decision invalid: " + d.Error);
                return EquityHedgeMicroPriceLimit(equity, direction, ticket);
            }

            decimal tick = equity.SymbolProperties.MinimumPriceVariation;
            decimal price = tick > 0 ? RoundTick((decimal)d.Price, tick) : (decimal)d.Price;
            if (price <= 0)
            {
                LogFillRaceFallback(symbol, "non-positive price");
                return EquityHedgeMicroPriceLimit(equity, direction, ticket);
            }

            if ((!_fillRaceLastLog.TryGetValue(symbol, out DateTime lastLog) || Time - lastLog > TimeSpan.FromSeconds(1)))
            {
                _fillRaceLastLog[symbol] = Time;
                string aggr = d.Level < 0 || double.IsNaN(d.Aggressiveness)
                    ? "cross" : d.Aggressiveness.ToString("0.000", CultureInfo.InvariantCulture);
                string pf = d.Level < 0 || double.IsNaN(d.FillProbability)
                    ? "-" : d.FillProbability.ToString("0.000", CultureInfo.InvariantCulture);
                Log($"FillRace: {symbol} side={side:0} bid={equity.BidPrice} ask={equity.AskPrice} " +
                    $"spread={equity.AskPrice - equity.BidPrice} level={d.Level} aggr={aggr} price={price} " +
                    $"pFill={pf} priceCost={d.PriceCostBp:0.000} cost={d.PredictedCostBp:0.000} " +
                    $"exp={d.ExpectedCostBp:0.000} cross={d.CrossCostBp:0.000}");
            }
            return price;
        }
    }
}
