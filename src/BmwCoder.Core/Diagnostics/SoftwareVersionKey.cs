using System.Buffers.Binary;
using System.Globalization;

namespace BmwCoder.Core.Diagnostics;

public readonly record struct SgbmId(byte ProcessClass, uint Identifier, byte Major, byte Minor, byte Patch)
{
    public const int Width = 8;
    public string Id => Identifier.ToString("X8", CultureInfo.InvariantCulture);
    public string Version => FormattableString.Invariant($"{Major:D3}_{Minor:D3}_{Patch:D3}");
    public bool IsEmpty => this == default;

    public static SgbmId Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length != Width)
            throw new FormatException("Expected an eight-byte SGBM entry.");
        return new SgbmId(bytes[0], BinaryPrimitives.ReadUInt32BigEndian(bytes[1..]), bytes[5], bytes[6], bytes[7]);
    }

    public byte[] ToBytes()
    {
        var bytes = new byte[Width];
        bytes[0] = ProcessClass;
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(1), Identifier);
        bytes[5] = Major;
        bytes[6] = Minor;
        bytes[7] = Patch;
        return bytes;
    }
}

public sealed record SoftwareVersionKey(byte State, IReadOnlyList<SgbmId> Entries)
{
    private const int HeaderSize = 17;

    public static SoftwareVersionKey Read(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderSize || payload[0] != 1)
            throw new FormatException("Unrecognized SVK layout.");

        int count = BinaryPrimitives.ReadUInt16BigEndian(payload[2..]);
        if (payload.Length != HeaderSize + count * SgbmId.Width)
            throw new FormatException("SVK entry count does not match the payload length.");

        var entries = new SgbmId[count];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = SgbmId.Read(payload.Slice(HeaderSize + i * SgbmId.Width, SgbmId.Width));

        // The fingerprint is intentionally omitted from the diagnostic report.
        return new SoftwareVersionKey(payload[1], Array.AsReadOnly(entries));
    }
}
