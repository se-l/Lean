/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Linq;

namespace QuantConnect.Orders
{
    /// <summary>
    /// How Interactive Brokers evaluates the price of a contract for an order condition.
    /// Values match the IB TWS API TriggerMethod enum.
    /// </summary>
    [Newtonsoft.Json.JsonConverter(typeof(Newtonsoft.Json.Converters.StringEnumConverter))]
    public enum InteractiveBrokersTriggerMethod
    {
        /// <summary>IB default: Last for stocks, double bid/ask for US options.</summary>
        Default = 0,
        DoubleBidAsk = 1,
        Last = 2,
        DoubleLast = 3,
        BidAsk = 4,
        LastOfBidAsk = 7,
        MidPoint = 8
    }

    /// <summary>
    /// An absolute price condition on a contract, evaluated by Interactive Brokers as part of the
    /// order (IB <c>OrderCondition</c> type Price). The contract is not necessarily the order's
    /// contract: an option order can be conditioned on its underlying stock.
    /// </summary>
    /// <remarks>
    /// IB combines adjacent conditions using <see cref="IsConjunctionConnection"/>:
    /// true = AND with the next condition, false = OR with the next condition. The last condition's
    /// flag is ignored by IB.
    /// </remarks>
    public class InteractiveBrokersPriceCondition
    {
        /// <summary>
        /// The contract whose price is monitored (for a spot band, the underlying equity).
        /// </summary>
        public Symbol Symbol { get; set; }

        /// <summary>
        /// Absolute trigger price of <see cref="Symbol"/>.
        /// </summary>
        public decimal Price { get; set; }

        /// <summary>
        /// True: condition is met when the contract price is at or above <see cref="Price"/>.
        /// False: at or below <see cref="Price"/>.
        /// </summary>
        public bool IsMore { get; set; }

        /// <summary>
        /// True to AND with the next condition, false to OR with the next condition.
        /// </summary>
        public bool IsConjunctionConnection { get; set; } = true;

        /// <summary>
        /// Which price of <see cref="Symbol"/> IB evaluates (last, bid/ask, midpoint, ...).
        /// Defaults to bid/ask, which reacts to a fast spot move before a trade prints.
        /// </summary>
        public InteractiveBrokersTriggerMethod TriggerMethod { get; set; } = InteractiveBrokersTriggerMethod.BidAsk;

        /// <summary>
        /// Initializes a new instance of the <see cref="InteractiveBrokersPriceCondition"/> class.
        /// </summary>
        public InteractiveBrokersPriceCondition()
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="InteractiveBrokersPriceCondition"/> class.
        /// </summary>
        public InteractiveBrokersPriceCondition(
            Symbol symbol,
            decimal price,
            bool isMore,
            bool isConjunctionConnection = true,
            InteractiveBrokersTriggerMethod triggerMethod = InteractiveBrokersTriggerMethod.BidAsk)
        {
            Symbol = symbol;
            Price = price;
            IsMore = isMore;
            IsConjunctionConnection = isConjunctionConnection;
            TriggerMethod = triggerMethod;
        }

        /// <summary>
        /// Returns a copy of this condition.
        /// </summary>
        public InteractiveBrokersPriceCondition Clone()
        {
            return (InteractiveBrokersPriceCondition)MemberwiseClone();
        }

        /// <summary>
        /// Builds two OR-linked price conditions that cancel the order when <paramref name="symbol"/>
        /// trades at or below <paramref name="lower"/> or at or above <paramref name="upper"/>.
        /// Attach with <see cref="InteractiveBrokersOrderProperties.Conditions"/> and
        /// <see cref="InteractiveBrokersOrderProperties.ConditionsCancelOrder"/> set to true.
        /// </summary>
        public static List<InteractiveBrokersPriceCondition> PriceCancelBand(
            Symbol symbol,
            decimal lower,
            decimal upper,
            InteractiveBrokersTriggerMethod triggerMethod = InteractiveBrokersTriggerMethod.BidAsk)
        {
            if (symbol == null)
            {
                throw new ArgumentNullException(nameof(symbol));
            }
            if (upper < lower)
            {
                throw new ArgumentException($"Upper band {upper} is below lower band {lower}.", nameof(upper));
            }

            return new List<InteractiveBrokersPriceCondition>
            {
                // OR with the next condition: cancel when price <= lower
                new InteractiveBrokersPriceCondition(symbol, lower, isMore: false, isConjunctionConnection: false, triggerMethod),
                // Cancel when price >= upper
                new InteractiveBrokersPriceCondition(symbol, upper, isMore: true, isConjunctionConnection: true, triggerMethod)
            };
        }

        /// <summary>
        /// Builds a spot-price cancel band whose half range is scaled by the option delta:
        /// <c>halfRange = max(minHalfRange, max(|delta|, deltaFloor) * spot * halfRangeBps / 10000)</c>.
        /// High-delta options get proportionally wider bands; low-delta options keep at least
        /// <c>deltaFloor</c> times the configured half-range.
        /// See <see cref="PriceCancelBand"/>.
        /// </summary>
        /// <param name="symbol">Underlying contract whose price is monitored.</param>
        /// <param name="spot">Reference spot price (band centre).</param>
        /// <param name="delta">Option delta; the sign is ignored.</param>
        /// <param name="halfRangeBps">Half-range size in basis points of spot at |delta| = 1 (10 = 0.10%).</param>
        /// <param name="deltaFloor">Floor applied to |delta| (default 0.5: options with |delta| &lt; 0.5 use 0.5 as the scaling factor).</param>
        /// <param name="minHalfRange">Floor for the half range, in price units.</param>
        /// <param name="triggerMethod">IB price trigger method.</param>
        public static List<InteractiveBrokersPriceCondition> DeltaScaledPriceCancelBand(
            Symbol symbol,
            decimal spot,
            double delta,
            double halfRangeBps,
            double deltaFloor = 0.5,
            decimal minHalfRange = 0m,
            InteractiveBrokersTriggerMethod triggerMethod = InteractiveBrokersTriggerMethod.BidAsk)
        {
            if (symbol == null)
            {
                throw new ArgumentNullException(nameof(symbol));
            }
            if (spot <= 0m)
            {
                throw new ArgumentOutOfRangeException(nameof(spot), spot, "Spot must be positive.");
            }
            if (double.IsNaN(delta) || double.IsInfinity(delta))
            {
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Delta must be finite.");
            }
            if (halfRangeBps <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(halfRangeBps), halfRangeBps, "Half range must be positive.");
            }
            if (deltaFloor <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(deltaFloor), deltaFloor, "Delta floor must be positive.");
            }

            var scaledDelta = (decimal)Math.Max(Math.Abs(delta), deltaFloor);
            var halfRange = scaledDelta * spot * (decimal)halfRangeBps / 10000m;
            if (halfRange < minHalfRange)
            {
                halfRange = minHalfRange;
            }

            return PriceCancelBand(symbol, spot - halfRange, spot + halfRange, triggerMethod);
        }

        /// <summary>
        /// Returns a readable representation of this condition.
        /// </summary>
        public override string ToString()
        {
            var op = IsMore ? ">=" : "<=";
            var conjunction = IsConjunctionConnection ? "AND" : "OR";
            return $"{Symbol} {op} {Price} ({TriggerMethod}, {conjunction} next)";
        }
    }
}
