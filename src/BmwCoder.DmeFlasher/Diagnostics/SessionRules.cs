namespace BmwCoder.DmeFlasher.Diagnostics;

/// <summary>Observed MEVD17.2.G session graph (6MC2DL0B;0, PDF p. 784).</summary>
public static class SessionRules
{
    public static bool Allows(byte previous, byte requested) => previous switch
    {
        0x01 => requested is 0x01 or 0x03,
        0x02 => requested is 0x01 or 0x02,
        0x03 => requested is 0x01 or 0x02 or 0x03 or 0x41 or 0x42,
        0x41 => requested is 0x01 or 0x41,
        0x42 => requested is 0x01 or 0x42,
        _ => false
    };
}
