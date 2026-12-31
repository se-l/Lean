using QuantConnect.Algorithm.CSharp.Core.Events;
using QuantConnect.Algorithm.CSharp.Core.Pricing;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Securities.Option;
using System;
using System.Collections.Generic;
using System.Linq;
using static QuantConnect.Algorithm.CSharp.Core.Statics;

namespace QuantConnect.Algorithm.CSharp.Core
{
    /// <summary>
    /// Maintains live two-leg COB combo limit orders built from working single-leg option limit
    /// orders. A combo is only created when both legs have live, same-size 1:1 single-leg limits
    /// with opposite signed deltas. OCA groups stay grouped by (underlying, signed delta); the
    /// opposite-delta legs therefore sit in different groups and the BAG order itself carries no
    /// OCA (SMART BAG does not support OCA).
    ///
    /// Combo orders are cancel/replaced instead of modified in place: IB rejects BAG price
    /// modifications with error 105 when the reconstructed contract differs from IB's normalized
    /// combo contract, and a failed modification leaves the original BAG order working. A change
    /// therefore cancels the old BAG order and only submits a replacement after the old order is
    /// terminal. SMART BAG orders do not support an OCA group (IB error 356), so combo fills
    /// explicitly cancel their sibling option orders through Foundations.CancelOcaGroup.
    /// </summary>
    internal sealed class ComboQuoter
    {
        private readonly Foundations _algo;
        private readonly object _gate = new();
        private readonly Dictionary<Symbol, Dictionary<ComboKey, ComboState>> _states = new();
        private readonly HashSet<string> _warningsLogged = new();

        public ComboQuoter(Foundations algo)
        {
            _algo = algo ?? throw new ArgumentNullException(nameof(algo));
        }

        private bool Enabled =>
            _algo.Cfg != null && _algo.Cfg.ComboQuotingEnabled;

        /// <summary>
        /// Reconciles the live COB combo orders for <paramref name="underlying"/> with the current
        /// single-leg orders. Must run on the algorithm thread.
        /// </summary>
        public void Sync(Symbol underlying)
        {
            if (!Enabled || underlying == null)
            {
                return;
            }

            lock (_gate)
            {
                try
                {
                    if (_algo.IsWarmingUp || !_algo.Securities.ContainsKey(underlying))
                    {
                        return;
                    }

                    List<OrderTicket> legs = LiveSingleLegs(underlying);
                    if (legs.Count < 2)
                    {
                        RequestCancelAllStates(underlying, "no live leg pair");
                        return;
                    }

                    // OCA groups are per (underlying, signed delta). Opposite-delta combo legs
                    // intentionally belong to different OCA groups; the combo order itself is
                    // submitted without OCA (SMART BAG does not support OCA; IB error 356).
                    Dictionary<ComboKey, ComboPlan> plans = BuildPlans(underlying, legs);
                    if (!_states.TryGetValue(underlying, out Dictionary<ComboKey, ComboState> states))
                    {
                        states = new Dictionary<ComboKey, ComboState>();
                        _states[underlying] = states;
                    }

                    // Forget only orders that are truly terminal. CancelPending/New still have a
                    // broker order that must not be duplicated by a new submission.
                    foreach (ComboKey key in states.Keys.ToList())
                    {
                        if (AllTicketsTerminal(states[key]))
                        {
                            states.Remove(key);
                        }
                    }

                    HashSet<ComboKey> desired = plans.Keys.ToHashSet();
                    foreach (ComboKey staleKey in states.Keys.Where(k => !desired.Contains(k)).ToList())
                    {
                        RequestCancelState(states, staleKey, "plan no longer desired");
                    }

                    foreach (ComboPlan plan in plans.Values)
                    {
                        if (states.TryGetValue(plan.Key, out ComboState existing))
                        {
                            if (existing.CancelRequested)
                            {
                                TrySendCancel(existing);
                            }
                            else if (existing.LimitPrice != plan.LimitPrice)
                            {
                                RequestCancelState(states, plan.Key,
                                    $"cancel/replace limit {existing.LimitPrice} -> {plan.LimitPrice}");
                            }
                            continue;
                        }

                        // A different key (quantity/group changed) for the same pair may still have
                        // a live BAG order at IB. Cancel it and wait for terminal before submitting.
                        bool pairBusy = false;
                        foreach (ComboKey pairKey in states.Keys.Where(k => SamePair(k, plan.Key)).ToList())
                        {
                            if (!AllTicketsTerminal(states[pairKey]))
                            {
                                RequestCancelState(states, pairKey, "pair re-keyed");
                                pairBusy = true;
                            }
                            else
                            {
                                states.Remove(pairKey);
                            }
                        }
                        if (pairBusy)
                        {
                            continue;
                        }

                        ComboState created = Submit(plan);
                        if (created != null)
                        {
                            states[plan.Key] = created;
                        }
                    }

                    if (states.Count == 0)
                    {
                        _states.Remove(underlying);
                    }
                }
                catch (Exception error)
                {
                    _algo.Log($"{_algo.Time} ComboQuoter.Sync({underlying.Value}) failed: {error.Message}");
                }
            }
        }

        /// <summary>
        /// Cancels every combo order tracked for one underlying.
        /// </summary>
        public void CancelUnderlying(Symbol underlying, string reason)
        {
            if (underlying == null) return;
            lock (_gate)
            {
                RequestCancelAllStates(underlying, reason);
            }
        }

        /// <summary>
        /// Cancels every tracked combo order (end of day, shutdown, etc.).
        /// </summary>
        public void CancelAll(string reason)
        {
            lock (_gate)
            {
                foreach (Symbol underlying in _states.Keys.ToList())
                {
                    RequestCancelAllStates(underlying, reason);
                }
            }
        }

        /// <summary>
        /// Cancels all tracked combo orders in an OCA group (called when a sibling fills).
        /// </summary>
        public void CancelOcaGroup(string ocaGroup, string reason, int? exceptOrderId = null)
        {
            if (string.IsNullOrEmpty(ocaGroup)) return;
            lock (_gate)
            {
                foreach (Symbol underlying in _states.Keys.ToList())
                {
                    if (!_states.TryGetValue(underlying, out Dictionary<ComboKey, ComboState> states)) continue;
                    foreach (ComboKey key in states.Keys
                        .Where(k => (states[k].OcaGroupA == ocaGroup || states[k].OcaGroupB == ocaGroup) &&
                            (!exceptOrderId.HasValue || !states[k].Tickets.Any(t => t != null && t.OrderId == exceptOrderId.Value)))
                        .ToList())
                    {
                        RequestCancelState(states, key, reason);
                    }
                    if (states.Count == 0) _states.Remove(underlying);
                }
            }
        }

        /// <summary>
        /// Keeps local combo state in step with fills/cancels; never throws into the order-event path.
        /// </summary>
        public void OnOrderEvent(OrderEvent orderEvent)
        {
            if (!Enabled || orderEvent == null || orderEvent.Symbol.SecurityType != SecurityType.Option)
            {
                return;
            }

            try
            {
                Symbol underlying = Underlying(orderEvent.Symbol);
                if (underlying == null) return;
                OrderTicket ticket = orderEvent.Ticket ?? _algo.Transactions.GetOrderTicket(orderEvent.OrderId);
                if (ticket == null) return;

                bool isCombo = ticket.OrderType is OrderType.ComboLimit or OrderType.ComboLegLimit;
                if (isCombo)
                {
                    _algo.Log($"{_algo.Time} ComboQuoter EVENT {underlying.Value} orderId={ticket.OrderId} " +
                        $"type={ticket.OrderType} status={orderEvent.Status} brokerId=[{BrokerIds(ticket)}] msg={orderEvent.Message}");
                }

                lock (_gate)
                {
                    if (!_states.TryGetValue(underlying, out Dictionary<ComboKey, ComboState> states)) return;

                    if (isCombo)
                    {
                        ComboKey? stateKey = states
                            .Where(kv => kv.Value.Tickets.Any(t => t != null && t.OrderId == ticket.OrderId))
                            .Select(kv => (ComboKey?)kv.Key)
                            .FirstOrDefault();
                        if (!stateKey.HasValue) return;

                        ComboState state = states[stateKey.Value];
                        if (orderEvent.Status == OrderStatus.Filled)
                        {
                            // SMART BAG orders cannot carry an OCA group (IB error 356). Cancel
                            // sibling single-leg orders in both delta OCA groups explicitly.
                            _algo.Log($"{_algo.Time} ComboQuoter combo fill cancel siblings groups={state.OcaGroupA}/{state.OcaGroupB}");
                            foreach (string group in new[] { state.OcaGroupA, state.OcaGroupB }
                                .Where(g => !string.IsNullOrEmpty(g)).Distinct())
                            {
                                _algo.CancelOcaGroup(group, ticket.OrderId);
                            }
                            states.Remove(stateKey.Value);
                        }
                        else if (orderEvent.Status == OrderStatus.PartiallyFilled)
                        {
                            _algo.Log($"{_algo.Time} ComboQuoter combo partial fill cancel siblings groups={state.OcaGroupA}/{state.OcaGroupB}");
                            foreach (string group in new[] { state.OcaGroupA, state.OcaGroupB }
                                .Where(g => !string.IsNullOrEmpty(g)).Distinct())
                            {
                                _algo.CancelOcaGroup(group, ticket.OrderId);
                            }
                        }
                        else if (orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
                        {
                            states.Remove(stateKey.Value);
                        }
                        else if (orderEvent.Status == OrderStatus.Submitted && state.CancelRequested)
                        {
                            TrySendCancel(state);
                        }
                    }
                    else if (orderEvent.Status is OrderStatus.Filled or OrderStatus.PartiallyFilled)
                    {
                        foreach (ComboKey key in states
                            .Where(kv => kv.Value.OcaGroupA == ticket.OcaGroup ||
                                         kv.Value.OcaGroupB == ticket.OcaGroup ||
                                         kv.Key.SymbolA == ticket.Symbol ||
                                         kv.Key.SymbolB == ticket.Symbol)
                            .Select(kv => kv.Key).ToList())
                        {
                            RequestCancelState(states, key, "single leg fill");
                        }
                    }
                    else if (orderEvent.Status is OrderStatus.Canceled or OrderStatus.Invalid)
                    {
                        foreach (ComboKey key in states
                            .Where(kv => kv.Value.OcaGroupA == ticket.OcaGroup ||
                                         kv.Value.OcaGroupB == ticket.OcaGroup ||
                                         kv.Key.SymbolA == ticket.Symbol ||
                                         kv.Key.SymbolB == ticket.Symbol)
                            .Select(kv => kv.Key).ToList())
                        {
                            RequestCancelState(states, key, $"single leg {ticket.Symbol.Value} terminated");
                        }
                    }

                    if (states.Count == 0)
                    {
                        _states.Remove(underlying);
                    }
                }
            }
            catch (Exception error)
            {
                _algo.Log($"{_algo.Time} ComboQuoter.OnOrderEvent failed: {error.Message}");
            }
        }

        private List<OrderTicket> LiveSingleLegs(Symbol underlying)
        {
            List<OrderTicket> snapshot;
            lock (_algo.orderTickets)
            {
                snapshot = _algo.orderTickets.Values.SelectMany(v => v).ToList();
            }

            return snapshot
                .Where(t => t != null
                    && t.Symbol.SecurityType == SecurityType.Option
                    && t.OrderType == OrderType.Limit
                    && Underlying(t.Symbol) == underlying
                    && t.Quantity != 0
                    && !string.IsNullOrEmpty(t.OcaGroup)
                    && _algo.IsComboTicketLive(t))
                .OrderBy(t => t.Symbol.ID.ToString(), StringComparer.Ordinal)
                .ToList();
        }

        private static bool IsEligiblePairByDelta(double signedDeltaA, double signedDeltaB, double deltaTolerance)
        {
            // A BAG order has no order conditions. Skip pairs where the combined delta is larger
            // in magnitude than either individual leg; the combo would be a more exposed,
            // easier-to-snipe package than the single-leg quotes it was derived from.
            double combinedAbs = Math.Abs(signedDeltaA + signedDeltaB);
            double legAAbs = Math.Abs(signedDeltaA);
            double legBAbs = Math.Abs(signedDeltaB);
            return combinedAbs <= legAAbs + deltaTolerance &&
                   combinedAbs <= legBAbs + deltaTolerance;
        }

        private Dictionary<ComboKey, ComboPlan> BuildPlans(Symbol underlying, List<OrderTicket> legs)
        {
            var plans = new Dictionary<ComboKey, ComboPlan>();
            decimal discount = _algo.Cfg.ComboQuoteDiscountPerLeg;

            for (int i = 0; i < legs.Count; i++)
            {
                for (int j = i + 1; j < legs.Count; j++)
                {
                    OrderTicket a = legs[i];
                    OrderTicket b = legs[j];
                    if (a.Symbol == b.Symbol) continue;

                    if (!TryLeg(a, out decimal priceA, out decimal qtyA, out int deltaA, out double signedDeltaA)) continue;
                    if (!TryLeg(b, out decimal priceB, out decimal qtyB, out int deltaB, out double signedDeltaB)) continue;

                    // Only opposite signed delta contributions are combined.
                    if (deltaA * deltaB >= 0) continue;

                    // The combo has no IB order conditions. Do not quote a package whose absolute
                    // combined delta is larger than either leg's absolute delta; that would leave
                    // the BAG materially more exposed to a fast market move than the single legs.
                    if (!IsEligiblePairByDelta(signedDeltaA, signedDeltaB, 1e-9))
                    {
                        WarnOnce($"delta:{underlying}:{a.Symbol}:{b.Symbol}",
                            $"{_algo.Time} ComboQuoter: skipping {underlying.Value} {a.Symbol.Value}/{b.Symbol.Value}: " +
                            $"abs(combined delta {signedDeltaA + signedDeltaB:0.####}) exceeds an individual leg " +
                            $"(abs leg deltas {Math.Abs(signedDeltaA):0.####}/{Math.Abs(signedDeltaB):0.####}).");
                        continue;
                    }

                    // Keep the initial implementation to clean 1:1, equal-size legs.
                    decimal absQty = Math.Abs(qtyA);
                    if (absQty < 1 || absQty != Math.Truncate(absQty) ||
                        absQty != Math.Abs(qtyB) || absQty > int.MaxValue)
                    {
                        continue;
                    }

                    int ratioA = Math.Sign(qtyA);
                    int ratioB = Math.Sign(qtyB);
                    int quantity = (int)absQty;
                    // Positive per-leg discount is a price improvement for the combo limit in the
                    // order's direction: the combo is a Buy-direction package with signed leg ratios,
                    // so improving each leg's contribution adds discount per leg to the limit.
                    decimal rawLimit = ratioA * priceA + ratioB * priceB + 2m * discount;

                    decimal tick = 0m;
                    try
                    {
                        decimal tickA = _algo.TickSize(a.Symbol);
                        decimal tickB = _algo.TickSize(b.Symbol);
                        if (tickA > 0 && tickB > 0) tick = Math.Min(tickA, tickB);
                        else tick = Math.Max(tickA, tickB);
                    }
                    catch
                    {
                        tick = 0m;
                    }
                    decimal limit = tick > 0 ? RoundTick(rawLimit, tick) : rawLimit;
                    if (limit == 0m)
                    {
                        WarnOnce($"zero:{underlying}:{a.Symbol}:{b.Symbol}",
                            $"{_algo.Time} ComboQuoter: {underlying.Value} {a.Symbol.Value}/{b.Symbol.Value} computed zero combo limit from {priceA}/{priceB} discount={discount}; skipping.");
                        continue;
                    }

                    string ocaGroupA = a.OcaGroup;
                    string ocaGroupB = b.OcaGroup;
                    if (string.IsNullOrEmpty(ocaGroupA) || string.IsNullOrEmpty(ocaGroupB)) continue;

                    var key = new ComboKey(a.Symbol, b.Symbol, ratioA, ratioB, quantity, ocaGroupA, ocaGroupB);
                    plans[key] = new ComboPlan
                    {
                        Key = key,
                        SymbolA = a.Symbol,
                        SymbolB = b.Symbol,
                        RatioA = ratioA,
                        RatioB = ratioB,
                        Quantity = quantity,
                        OcaGroupA = ocaGroupA,
                        OcaGroupB = ocaGroupB,
                        LimitPrice = limit,
                        LegLimitA = priceA,
                        LegLimitB = priceB
                    };
                }
            }

            return plans;
        }

        private bool TryLeg(OrderTicket ticket, out decimal limitPrice, out decimal quantity, out int deltaSign, out double signedDelta)
        {
            limitPrice = 0m;
            quantity = ticket.Quantity;
            deltaSign = 0;
            signedDelta = 0;

            try
            {
                limitPrice = ticket.Get(OrderField.LimitPrice);
            }
            catch
            {
                return false;
            }

            if (limitPrice <= 0m || quantity == 0m) return false;
            if (!_algo.Securities.TryGetValue(ticket.Symbol, out Security security) || security is not Option option)
            {
                return false;
            }

            decimal spot = _algo.MidPrice(Underlying(ticket.Symbol));
            if (spot <= 0m) return false;

            double delta = OptionContractWrap.E(_algo, option, _algo.Time.Date)
                .Delta(_algo.MidIVSsviRisk(ticket.Symbol), spot);
            double signed = delta * (double)quantity;
            if (!double.IsFinite(signed) || Math.Sign(signed) == 0) return false;

            signedDelta = signed;
            deltaSign = Math.Sign(signed);
            return true;
        }

        private ComboState Submit(ComboPlan plan)
        {
            var legs = new List<Leg>
            {
                Leg.Create(plan.SymbolA, plan.RatioA),
                Leg.Create(plan.SymbolB, plan.RatioB)
            };

            string tag = $"{_algo.Time} COB {plan.SymbolA.Value}/{plan.SymbolB.Value} " +
                $"ratio={plan.RatioA}/{plan.RatioB} qty={plan.Quantity} " +
                $"legLimits={plan.LegLimitA.ToStringInvariant()}/{plan.LegLimitB.ToStringInvariant()} " +
                $"discountPerLeg={_algo.Cfg.ComboQuoteDiscountPerLeg.ToStringInvariant()} " +
                $"limit={plan.LimitPrice.ToStringInvariant()}";

            try
            {
                // SMART BAG orders cannot carry an OCA group (IB error 356). Keep OcaGroup on
                // the state for Lean-side coordination with the single-leg group, but do not send
                // it on the BAG order.
                List<OrderTicket> tickets = _algo.ComboLimitOrder(
                    legs,
                    plan.Quantity,
                    plan.LimitPrice,
                    tag,
                    orderProperties: null,
                    ocaGroup: string.Empty,
                    ocaType: 0);

                if (tickets == null || tickets.Count == 0)
                {
                    _algo.Log($"{_algo.Time} ComboQuoter SUBMIT FAILED {plan.SymbolA.Value}/{plan.SymbolB.Value}: no tickets returned.");
                    return null;
                }

                if (tickets.Any(t => t == null || t.Status == OrderStatus.Invalid))
                {
                    _algo.Log($"{_algo.Time} ComboQuoter SUBMIT INVALID {plan.SymbolA.Value}/{plan.SymbolB.Value}: " +
                        $"{string.Join(", ", tickets.Select(t => t?.Status))} (limit={plan.LimitPrice}).");
                    return null;
                }

                var state = new ComboState
                {
                    Key = plan.Key,
                    Tickets = tickets,
                    OcaGroupA = plan.OcaGroupA,
                    OcaGroupB = plan.OcaGroupB,
                    LimitPrice = plan.LimitPrice
                };

                _algo.Log($"{_algo.Time} ComboQuoter SUBMIT {plan.SymbolA.Value}/{plan.SymbolB.Value} " +
                    $"ratio={plan.RatioA}/{plan.RatioB} qty={plan.Quantity} " +
                    $"legLimits={plan.LegLimitA.ToStringInvariant()}/{plan.LegLimitB.ToStringInvariant()} " +
                    $"discountPerLeg={_algo.Cfg.ComboQuoteDiscountPerLeg.ToStringInvariant()} " +
                    $"limit={plan.LimitPrice.ToStringInvariant()} " +
                    $"leanIds=[{string.Join(",", tickets.Select(t => t.OrderId))}] " +
                    $"oca=SMART-BAG-unsupported(singleGroups={plan.OcaGroupA}/{plan.OcaGroupB}).");
                return state;
            }
            catch (Exception error)
            {
                _algo.Log($"{_algo.Time} ComboQuoter SUBMIT FAILED {plan.SymbolA.Value}/{plan.SymbolB.Value}: {error.Message}");
                return null;
            }
        }

        private static bool IsTerminalStatus(OrderStatus status) =>
            status is OrderStatus.Filled or OrderStatus.Canceled or OrderStatus.Invalid;

        private static bool AllTicketsTerminal(ComboState state) =>
            state?.Tickets == null || state.Tickets.All(t => t == null || IsTerminalStatus(t.Status));

        private static bool SamePair(ComboKey a, ComboKey b) =>
            a.SymbolA == b.SymbolA && a.SymbolB == b.SymbolB && a.RatioA == b.RatioA && a.RatioB == b.RatioB;

        private void RequestCancelAllStates(Symbol underlying, string reason)
        {
            if (!_states.TryGetValue(underlying, out Dictionary<ComboKey, ComboState> states)) return;
            foreach (ComboKey key in states.Keys.ToList())
            {
                RequestCancelState(states, key, reason);
            }
            if (states.Count == 0) _states.Remove(underlying);
        }

        private void RequestCancelState(Dictionary<ComboKey, ComboState> states, ComboKey key, string reason)
        {
            if (!states.TryGetValue(key, out ComboState state)) return;
            if (AllTicketsTerminal(state))
            {
                states.Remove(key);
                return;
            }

            if (!state.CancelRequested)
            {
                state.CancelRequested = true;
                state.CancelReason = reason;
            }
            TrySendCancel(state);
        }

        private void TrySendCancel(ComboState state)
        {
            if (state == null || !state.CancelRequested || state.CancelSent) return;

            // A New order cannot be cancelled by TransactionHandler. Wait until it reaches
            // Submitted (or later); the ComboQuoter Submitted event and next Sync will retry.
            OrderTicket live = state.Tickets?.FirstOrDefault(t => t != null &&
                (t.Status is OrderStatus.Submitted or OrderStatus.PartiallyFilled or OrderStatus.UpdateSubmitted));
            if (live == null) return;

            if (live.CancelRequest != null && live.CancelRequest.Status != OrderRequestStatus.Error)
            {
                state.CancelSent = true;
                return;
            }

            string tag = $"{_algo.Time} ComboQuoter cancel/replace: {state.CancelReason}";
            OrderResponse response = _algo.Cancel(live, tag);
            if (response != null && !response.IsError)
            {
                state.CancelSent = true;
                _algo.Log($"{_algo.Time} ComboQuoter CANCEL_REPLACE {state.Key.SymbolA.Value}/{state.Key.SymbolB.Value} " +
                    $"leanId={live.OrderId} brokerId=[{BrokerIds(live)}] reason={state.CancelReason}");
            }
            else
            {
                _algo.Log($"{_algo.Time} ComboQuoter CANCEL_REPLACE_REJECTED {state.Key.SymbolA.Value}/{state.Key.SymbolB.Value} " +
                    $"leanId={live.OrderId} status={live.Status}: {response}");
            }
        }

        private string BrokerIds(OrderTicket ticket)
        {
            try
            {
                Order order = _algo.Transactions.GetOrderById(ticket.OrderId);
                return order == null ? string.Empty : string.Join(",", order.BrokerId);
            }
            catch
            {
                return string.Empty;
            }
        }

        private void WarnOnce(string key, string message)
        {
            if (_warningsLogged.Add(key))
            {
                _algo.Log(message);
            }
        }

        private readonly struct ComboKey : IEquatable<ComboKey>
        {
            public readonly Symbol SymbolA;
            public readonly Symbol SymbolB;
            public readonly int RatioA;
            public readonly int RatioB;
            public readonly int Quantity;
            public readonly string OcaGroupA;
            public readonly string OcaGroupB;

            public ComboKey(Symbol symbolA, Symbol symbolB, int ratioA, int ratioB, int quantity,
                string ocaGroupA, string ocaGroupB)
            {
                SymbolA = symbolA;
                SymbolB = symbolB;
                RatioA = ratioA;
                RatioB = ratioB;
                Quantity = quantity;
                OcaGroupA = ocaGroupA;
                OcaGroupB = ocaGroupB;
            }

            public bool Equals(ComboKey other) =>
                SymbolA == other.SymbolA &&
                SymbolB == other.SymbolB &&
                RatioA == other.RatioA &&
                RatioB == other.RatioB &&
                Quantity == other.Quantity &&
                OcaGroupA == other.OcaGroupA &&
                OcaGroupB == other.OcaGroupB;

            public override bool Equals(object obj) => obj is ComboKey other && Equals(other);

            public override int GetHashCode() =>
                HashCode.Combine(SymbolA, SymbolB, RatioA, RatioB, Quantity, OcaGroupA, OcaGroupB);
        }

        private sealed class ComboPlan
        {
            public ComboKey Key;
            public Symbol SymbolA;
            public Symbol SymbolB;
            public int RatioA;
            public int RatioB;
            public int Quantity;
            public string OcaGroupA;
            public string OcaGroupB;
            public decimal LimitPrice;
            public decimal LegLimitA;
            public decimal LegLimitB;
        }

        private sealed class ComboState
        {
            public ComboKey Key;
            public List<OrderTicket> Tickets;
            public string OcaGroupA;
            public string OcaGroupB;
            public decimal LimitPrice;
            public bool CancelRequested;
            public bool CancelSent;
            public string CancelReason;
        }
    }
}
