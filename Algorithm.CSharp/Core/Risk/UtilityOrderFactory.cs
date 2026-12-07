using QuantConnect.Securities.Option;
using System;

namespace QuantConnect.Algorithm.CSharp.Core.Risk
{
    public class UtilityOrderFactory : IUtilityOrderFactory
    {
        private readonly Type _type;
        private readonly Type _thetaType;

        /// <param name="type">Utility class for the default (vega-capture) profile.</param>
        /// <param name="thetaType">Utility class for the theta-carry profile; null keeps <paramref name="type"/>.</param>
        public UtilityOrderFactory(Type type, Type thetaType = null)
        {
            _type = type;
            _thetaType = thetaType;
        }
        public IUtilityOrder Create(Foundations algo, Option option, decimal quantity, decimal? price = null)
        {
            // The profile decides the economics, so it decides the class. Selection happens per call:
            // an underlying switches profile when it moves from pre- to post-earnings.
            Type type = _thetaType != null && option != null && algo.UseThetaProfile(option.Underlying.Symbol)
                ? _thetaType
                : _type;
            return (IUtilityOrder)Activator.CreateInstance(type, algo, option, quantity, price);
        }
    }
}
