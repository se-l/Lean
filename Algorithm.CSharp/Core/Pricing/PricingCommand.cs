namespace QuantConnect.Algorithm.CSharp.Core.Pricing
{
    /// <summary>
    /// Pricer command id. Values intentionally match the old ZMQ wire protocol so
    /// existing metrics/tags and request layouts remain recognizable.
    /// </summary>
    public enum PricingCommand : byte
    {
        Price = 0x00,
        IV = 0x01,
        Delta = 0x02,
        Vega = 0x03,
        Theta = 0x04,
        Gamma = 0x05,
        Speed = 0x06,
        GammaDecay = 0x07,
        GammaVol = 0x08,
        ThetaDecay = 0x09,
        VegaDecay = 0x0A,
        Vanna = 0x0B,
        Volga = 0x0C,
        MnyFwd = 0x0D,
        Greeks = 0x0E
    }
}
