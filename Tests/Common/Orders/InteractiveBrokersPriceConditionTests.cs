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
using NUnit.Framework;
using QuantConnect.Orders;

namespace QuantConnect.Tests.Common.Orders
{
    [TestFixture]
    public class InteractiveBrokersPriceConditionTests
    {
        [Test]
        public void PriceCancelBandIsTwoOrLinkedConditions()
        {
            var band = InteractiveBrokersPriceCondition.PriceCancelBand(
                Symbols.AAPL, 180m, 220m, InteractiveBrokersTriggerMethod.MidPoint);

            Assert.AreEqual(2, band.Count);
            Assert.AreEqual(Symbols.AAPL, band[0].Symbol);
            Assert.AreEqual(180m, band[0].Price);
            Assert.IsFalse(band[0].IsMore);
            Assert.IsFalse(band[0].IsConjunctionConnection, "first condition must OR with the second");
            Assert.AreEqual(InteractiveBrokersTriggerMethod.MidPoint, band[0].TriggerMethod);

            Assert.AreEqual(Symbols.AAPL, band[1].Symbol);
            Assert.AreEqual(220m, band[1].Price);
            Assert.IsTrue(band[1].IsMore);
            Assert.IsTrue(band[1].IsConjunctionConnection);
            Assert.AreEqual(InteractiveBrokersTriggerMethod.MidPoint, band[1].TriggerMethod);
        }

        [TestCase(0.5, 10.0, 0.5, 0.0, 100m, 0.05)]   // 0.5 * 10bps = 5bps
        [TestCase(1.0, 10.0, 0.5, 0.0, 100m, 0.10)]   // high delta widens to 10bps
        [TestCase(-1.0, 10.0, 0.5, 0.0, 100m, 0.10)]  // sign ignored
        [TestCase(0.8, 10.0, 0.5, 0.0, 100m, 0.08)]   // 0.8 * 10bps = 8bps
        [TestCase(0.2, 10.0, 0.5, 0.0, 100m, 0.05)]   // low delta floored at 0.5
        [TestCase(0.2, 10.0, 0.5, 0.06, 100m, 0.06)]  // minHalfRange floor still applies
        public void DeltaScaledPriceCancelBandHalfRange(double delta, double bps, double deltaFloor, decimal minHalfRange, decimal spot, decimal expectedHalfRange)
        {
            var band = InteractiveBrokersPriceCondition.DeltaScaledPriceCancelBand(
                Symbols.AAPL, spot, delta, bps, deltaFloor, minHalfRange);

            Assert.AreEqual(2, band.Count);
            Assert.AreEqual(spot - expectedHalfRange, band[0].Price);
            Assert.AreEqual(spot + expectedHalfRange, band[1].Price);
            Assert.IsFalse(band[0].IsMore);
            Assert.IsTrue(band[1].IsMore);
            Assert.IsFalse(band[0].IsConjunctionConnection);
        }

        [Test]
        public void PriceCancelBandRejectsInvertedRange()
        {
            Assert.Throws<ArgumentException>(() =>
                InteractiveBrokersPriceCondition.PriceCancelBand(Symbols.AAPL, 220m, 180m));
        }

        [Test]
        public void OrderPropertiesCloneDeepCopiesConditions()
        {
            var properties = new InteractiveBrokersOrderProperties
            {
                Conditions = InteractiveBrokersPriceCondition.PriceCancelBand(Symbols.AAPL, 180m, 220m)
            };

            var clone = (InteractiveBrokersOrderProperties)properties.Clone();
            clone.Conditions[0].Price = 150m;

            Assert.AreEqual(180m, properties.Conditions[0].Price);
            Assert.AreEqual(150m, clone.Conditions[0].Price);
            Assert.IsTrue(clone.ConditionsCancelOrder);
        }

        [Test]
        public void UpdateOrderRequestAppliesConditionsToOrderProperties()
        {
            var properties = new InteractiveBrokersOrderProperties
            {
                Conditions = InteractiveBrokersPriceCondition.PriceCancelBand(Symbols.AAPL, 180m, 220m)
            };
            var request = new SubmitOrderRequest(
                OrderType.Limit, SecurityType.Equity, Symbols.AAPL, 100m, 0m, 10m, new DateTime(2024, 1, 2, 15, 0, 0), "entry", properties);
            request.SetOrderId(42);
            var order = Order.CreateOrder(request);

            var newConditions = InteractiveBrokersPriceCondition.PriceCancelBand(Symbols.AAPL, 190m, 210m);
            var update = new UpdateOrderRequest(
                new DateTime(2024, 1, 2, 15, 0, 1),
                order.Id,
                new UpdateOrderFields { LimitPrice = 11m, Conditions = newConditions });
            order.ApplyUpdateOrderRequest(update);

            Assert.AreEqual(11m, ((LimitOrder)order).LimitPrice);
            Assert.AreEqual(2, properties.Conditions.Count);
            Assert.AreEqual(190m, properties.Conditions[0].Price);
            Assert.AreEqual(210m, properties.Conditions[1].Price);
            Assert.AreEqual(190m, update.Conditions[0].Price);
        }

        [Test]
        public void OrderTicketExposesSubmittedConditions()
        {
            var properties = new InteractiveBrokersOrderProperties
            {
                Conditions = InteractiveBrokersPriceCondition.PriceCancelBand(Symbols.AAPL, 180m, 220m)
            };
            var request = new SubmitOrderRequest(
                OrderType.Limit, SecurityType.Equity, Symbols.AAPL, 100m, 0m, 10m, new DateTime(2024, 1, 2, 15, 0, 0), "entry", properties);
            var ticket = new OrderTicket(null, request);

            Assert.AreEqual(2, ticket.Conditions.Count);
            Assert.AreEqual(180m, ticket.Conditions[0].Price);
            Assert.AreEqual(220m, ticket.Conditions[1].Price);
        }
    }
}
