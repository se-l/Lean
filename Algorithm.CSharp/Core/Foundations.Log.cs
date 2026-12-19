using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Data;
using QuantConnect.Data.Market;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Equity;
using QuantConnect.Securities.Option;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core
{
    public partial class Foundations: QCAlgorithm
    {
        private readonly ConcurrentDictionary<string, DateTime> _logOncePerDay = new();

        /// <summary>
        /// Log a line at most once per (key, session day). For state that holds all day and would
        /// otherwise repeat on every call — e.g. a per-underlying feature switch that is checked once
        /// per second. A race can emit the line twice; it can never suppress a changed day.
        /// </summary>
        public void LogOncePerDay(string key, string message)
        {
            DateTime today = Time.Date;
            if (_logOncePerDay.TryGetValue(key, out DateTime last) && last == today)
            {
                return;
            }
            _logOncePerDay[key] = today;
            Log(message);
        }

        public string Humanize(Dictionary<string, string> kwargs)
        {
            return string.Join(", ", kwargs.Select(kv => $"{kv.Key}={kv.Value}"));
        }

        public string Humanize(IEnumerable<KeyValuePair<string, string>> kwargs)
        {
            return string.Join(", ", kwargs.Select(kv => $"{kv.Key}={kv.Value}"));
        }
        public string QuickLog(Dictionary<string, string> kwargs)
        {
            // Consider having class Log<Topic> for every topic where log fetched neccessary info. QuickLog(new Log<Topic>(necessary params would be enough to log...)) 
            string tag = Humanize(new Dictionary<string, string>() { { "ts", Time.ToString() } });
            tag += " " + Humanize(kwargs);
            Log(tag);
            return tag;
        }

        public string LogOrderTicket(OrderTicket ticket)
        {
            Security security = Securities[ticket.Symbol];
            string security_type_nm = ticket.Symbol.SecurityType.ToString();
            string order_type_nm = ticket.OrderType.ToString();
            OrderDirection order_direction = ticket.Quantity > 0 ? OrderDirection.Buy : OrderDirection.Sell;
            string order_direction_nm = order_direction.ToString();
            decimal ticketPrice = ticket.OrderType == OrderType.Limit ? ticket.Get(OrderField.LimitPrice) : ticket.AverageFillPrice;
            Security underlying = Securities[Underlying(ticket.Symbol)];

            string tag = Humanize(new Dictionary<string, string>()
            {
                { "ts", Time.ToString() },
                { "topic", "ORDERTICKET" },
                { "OrderDirection", order_direction_nm },
                { "OrderType", order_type_nm },
                { "SecurityType", security_type_nm },
                { "Symbol", ticket.Symbol.ToString() },
                { "Quantity", ticket.Quantity.ToString() },
                { "TicketPrice", ticketPrice.ToString() },
                { "Status", ticket.Status.ToString() },
                { "OCAGroup/Type", $"{ticket.OcaGroup}/{ticket.OcaType}" },
                { "BestBidPrice", security.BidPrice.ToString() },
                { "BestAskPrice", security.AskPrice.ToString() },
                { "PriceUnderlying", underlying.Price.ToString() },
            });
            Log(tag);
            return tag;
        }

        public string LogDividend(Slice data, Symbol sym)
        {
            var dividend = data.Dividends[sym];
            string tag = Humanize(new Dictionary<string, string>
            {
                { "ts", Time.ToString() },
                { "topic", "DIVIDEND" },
                { "symbol", dividend.Symbol.ToString() },
                { "Distribution", dividend.Distribution.ToString() },
                { "PortfolioCash", Portfolio.Cash.ToString() },
                { "Price", Portfolio[sym].Price.ToString() }
            });
            Log(tag);
            return tag;
        }

        public string LogOnEventNewBidAsk(NewBidAskEventArgs e)
        {
            var security = Securities[e.Symbol];
            var d1 = new Dictionary<string, string>
            {
                { "ts", Time.ToString() },
                { "topic", "EventNewBidAsk" },
                { "symbol", e.Symbol.ToString() },
                { "Bid", security.BidPrice.ToString() },
                { "Ask", security.AskPrice.ToString() },
                { "Mid", MidPrice(e.Symbol).ToString() },
                { "Last", security.Price.ToString() },
            };
            string tag = Humanize(d1);
            Log(tag);
            return tag;
        }

        public void LogOnEventOrderFill(OrderEvent e)
        {
            LogRisk(e.Symbol);
            LogPnL(e.Symbol);
        }

        public string LogOrderEvent(OrderEvent e)
        {
            if (e.Status == OrderStatus.UpdateSubmitted)
            {
                return null;
            }
            Security security = Securities[e.Symbol];
            string order_status_nm = e.Status.ToString();
            string order_direction_nm = e.Direction.ToString();
            string security_type_nm = security.Type.ToString();
            Symbol underlying = e.Symbol.SecurityType == SecurityType.Option ? ((Option)Securities[e.Symbol]).Underlying.Symbol : e.Symbol;
            Equity equity = (Equity)Securities[underlying];
            string symbol = e.Symbol.ToString();
            Order order = Transactions.GetOrderById(e.OrderId);

            // Expiry clearing emits a Filled order event for a contract whose tenor is already behind
            // the surface: calibration on the session after expiry only carries tenors >= its calc
            // date. Ask the surface whether it covers this contract instead of indexing it — an
            // uncovered tenor is "no IV", not a runtime error that kills the backtest.
            double? ivMidSsvi = null;
            if (e.Symbol.SecurityType == SecurityType.Option &&
                IvSurfaceSsviExecution.TryGetValue(equity, out var ivSurface) &&
                ivSurface.TryGetIV((Option)security, out double iv))
            {
                ivMidSsvi = iv;
            }

            string tag = Humanize(new Dictionary<string, string>
            {
                { "ts", Time.ToString() },
                { "topic", "ORDER EVENT" },
                { "OrderId", e.OrderId.ToString() },
                { "OrderDirection", order_direction_nm },
                { "OrderStatus", order_status_nm },
                { "SecurityType", security_type_nm },
                { "Symbol", symbol },
                { "Quantity", e.Quantity.ToString() },
                { "OCAGroup/Type", $"{order.OcaGroup}/{order.OcaType}" },
                { "FillQuantity", e.FillQuantity.ToString() },
                { "LimitPrice", e.LimitPrice.ToString() },
                { "FillPrice", e.FillPrice.ToString() },
                { "Fee", e.OrderFee.ToString() },
                { "PriceUnderlying", e.Symbol.SecurityType == SecurityType.Option ? ((Option)Securities[e.Symbol]).Underlying.Price.ToString() : "" },
                { "BestBid", security.BidPrice.ToString() },
                { "BestAsk", security.AskPrice.ToString() },
                // Measure the FILL against mid, not the limit: with a mid-fill model the old
                // expression still reported (mid - limit) and looked like an adverse fill.
                { "Delta2Mid", (e.Quantity > 0
                        ? MidPrice(symbol) - (e.Status == OrderStatus.Filled ? e.FillPrice : e.LimitPrice)
                        : (e.Status == OrderStatus.Filled ? e.FillPrice : e.LimitPrice) - MidPrice(symbol)).ToString() },
                { "IVPrice", e.Symbol.SecurityType == SecurityType.Option ? Math.Round(OptionContractWrap.E(this, (Option)Securities[e.Symbol], Time.Date).IV(e.Status == OrderStatus.Filled ? e.FillPrice : e.LimitPrice, MidPrice(underlying), 0.001), 3).ToString() : "" },
                { "IVBid", e.Symbol.SecurityType == SecurityType.Option ? Math.Round(OptionContractWrap.E(this, (Option)Securities[e.Symbol], Time.Date).IV(Securities[e.Symbol].BidPrice, MidPrice(underlying), 0.001), 3).ToString() : "" },
                { "IVAsk", e.Symbol.SecurityType == SecurityType.Option ? Math.Round(OptionContractWrap.E(this, (Option)Securities[e.Symbol], Time.Date).IV(Securities[e.Symbol].AskPrice, MidPrice(underlying), 0.001), 3).ToString() : "" },
                { "IVMidSSVI", ivMidSsvi.HasValue ? Math.Round(ivMidSsvi.Value, 3).ToString() : "" },
            });
            Log(tag);

            if (orderStatusFilled.Contains(e.Status))
            {
                DiscordClient.Send(tag, DiscordChannel.Trades, LiveMode);
            }
            return tag;
        }

        public string LogRisk(Symbol symbol = null)
        {
            using var _pcs = QuantConnect.Algorithm.CSharp.Core.Pricing.PricingCallSite.Scope("RiskLog");            
            var symbols = symbol == null ? equities : new HashSet<Symbol> { symbol };
            List<string> tagLines = new()
            {
                Humanize(new Dictionary<string, string> { { "ts", Time.ToString() }, { "topic", "RISK" } })
            };
            foreach (var _sym in symbols)
            {
                var d1 = new Dictionary<string, string>
            {
                { "Symbol", $"{_sym}" },
                { "PriceUnderlying", $"{MidPrice(Underlying(_sym))}" },
            };
                var d2 = PfRisk.ToDict(_sym).ToDictionary(x => x.Key, x => Math.Round(x.Value, 3).ToString());
                // Both hedge-band shapes side by side, regardless of which one gates: lets intercept vs
                // gamma be compared from the periodic RISK log without switching the live config.
                Symbol bandUnderlying = Underlying(_sym);
                d2["HedgeBandMode"] = Cfg.HedgeBandModeFor(bandUnderlying.Value).ToString();
                d2["HedgeBandIntercept"] = Math.Round(GammaBandThreshold(bandUnderlying, HedgeBandShape.Intercept), 2).ToString();
                d2["HedgeBandGamma"] = Math.Round(GammaBandThreshold(bandUnderlying, HedgeBandShape.Gamma), 2).ToString();
                // Attribution next to the level, so the two can be compared directly: PnLTheta is the
                // theta P&L accumulated over the interval since the previous snapshot, ThetaTotal is
                // dollars per calendar day. PnLTheta should be ~ ThetaTotal * dT_days; a 100x or 365x
                // gap here is a unit bug, not a quiet market.
                double pnlTheta = Positions.Values
                    .Where(p => p.UnderlyingSymbol == _sym && p.Quantity != 0)
                    .Sum(p => p.PnLExplain.PnLTheta);
                d2["PnLTheta"] = Math.Round(pnlTheta, 3).ToString();
                tagLines.Add(Humanize(d1.Union(d2)));
            }
            string tag = string.Join(", ", tagLines);
            Log(tag);

            DiscordClient.Send(tag, DiscordChannel.Status, LiveMode);
            return tag;
        }

        public string LogPositions()
        {
            var d1 = new Dictionary<string, string>
            {
                { "ts", Time.ToString() },
                { "topic", "POSITIONS" },
            };
            var d2 = Positions.Where(x => x.Value.Quantity != 0).ToDictionary(x => x.Key.ToString(), x => x.Value.Quantity.ToString());
            string tag = Humanize(d1.Union(d2));
            Log(tag);

            DiscordClient.Send(tag, DiscordChannel.Status, LiveMode);
            return tag;
        }

        public string LogOrderTickets()
        {
            string tag = $"{Time} ORDERTICKETS" + 
            string.Join(" | ", orderTickets.
                    SelectMany(kvp => kvp.Value).ToList().
                    Select(x => $"{x.Symbol.Value}, Status: {x.Status}, SubmitRequest.Status: {x.SubmitRequest.Status}"));
            Log(tag);
            return tag;
        }

        public string LogPnL(Symbol symbol = null)
        {
            var posPnlRealized = PositionsRealized.Values.ToList().SelectMany(l => l).Sum(p => p.PnL);
            var posPnLUnrealized = Positions.Values.ToList().Sum(p => p.PnL);
            var d1 = new Dictionary<string, string>
            {
                { "ts", Time.ToString() },
                { "topic", "PnL" },
                { "Symbol", $"{symbol ?? "Portfolio"}" },
                { "TotalPortfolioValueQC", Portfolio.TotalPortfolioValue.ToString() },
                { "PnLClose", (Portfolio.TotalPortfolioValue - TotalPortfolioValueSinceStart).ToString() },
                { "PnLRealizedPositions", posPnlRealized.ToString() },
                { "PnLUnrealizedPositions", posPnLUnrealized.ToString() },
                { "PnLRealized+UnrealizedPositions", (posPnlRealized + posPnLUnrealized).ToString() },
                { "Cash",  Portfolio.Cash.ToString() },
                { "TotalFeesQC", Portfolio.TotalFees.ToString() },
                { "TotalUnrealizedProfitQC", Portfolio.TotalUnrealizedProfit.ToString() },
        };
            string tag = Humanize(d1.Union(d1));
            Log(tag);
            DiscordClient.Send(tag, DiscordChannel.Status, LiveMode);
            return tag;
        }

        public void LogPortfolioHighLevel()
        {
            LogRisk();
            Log($"Cash: {Portfolio.Cash}");
            Log($"UnsettledCash: {Portfolio.UnsettledCash}");
            Log($"TotalFeesQC: {Portfolio.TotalFees}");
            Log($"RealizedProfitQC: {Portfolio.TotalNetProfit}");
            Log($"TotalUnrealizedProfitQC: {Portfolio.TotalUnrealizedProfit}");
            Log($"TotalPortfolioValueMid: {PfRisk.PortfolioValue("Mid")}");
            Log($"TotalPortfolioValueQC/Close: {PfRisk.PortfolioValue("QC")}");
            Log($"TotalPortfolioValueWorst: {PfRisk.PortfolioValue("Worst")}");
            Log($"TotalUnrealizedProfitMineExFees: {PfRisk.PortfolioValue("UnrealizedProfit")}");
            Log($"PnLClose: {Portfolio.TotalPortfolioValue - TotalPortfolioValueSinceStart}");
            Log($"PnlMidPerPosition: {PfRisk.PortfolioValue("AvgPositionPnLMid")}");
            Log($"PnlMidPerOptionAbsQuantity: {PfRisk.PortfolioValue("PnlMidPerOptionAbsQuantity")}");
        }

        public void LogTradeBar(Slice slice)
        {
            // Logging Fills
            foreach (KeyValuePair<Symbol, TradeBar> kvp in slice.Bars)
            {
                Symbol symbol = kvp.Key;
                if (symbol.ID.SecurityType == SecurityType.Option)
                {
                    Log($"{Time} OnData.FILL Detected: symbol: {symbol} Time: {kvp.Value.Time} Close: {kvp.Value.Close} Volume: {kvp.Value.Volume}" +
                        $"Best Bid: {Securities[symbol].BidPrice} Best Ask: {Securities[symbol].AskPrice}");
                }
            }
        }
    }
}
