using System.Text.RegularExpressions;
using BmwCoder.DmeFlasher.Operations;

namespace BmwCoder.DmeFlasher.Coding;

/// <summary>
/// Pluggable boundary for generating a DME NCD coding signature written to DID <c>0x3351</c> (U34).
/// </summary>
/// <remarks>
/// Used during coding restore/activation after unlocking the coding session (<c>10 41</c>, <c>27 01</c>/<c>02</c>)
/// and writing DIDs <c>0x3320</c> (ordinary coding block) and <c>0x3350</c> (CAFD ID), immediately before
/// verifying and activating coding with routine <c>31 01 0F01</c> (U35).
/// Input order is significant to the signature.
/// </remarks>
public interface ICodingSignatureGenerator
{
    /// <summary>
    /// Computes the 132-byte coding signature (<c>0x00000020</c> header + 128-byte signature)
    /// for the supplied coding blocks and bootloader identity.
    /// </summary>
    /// <param name="activeBootloaderId">
    /// Bootloader ID currently running on the DME (e.g. <c>BTLD_00001A90_060_000_001</c> or <c>00001A83</c>).
    /// </param>
    /// <param name="did3300">Raw payload read from time-limited coding block DID <c>0x3300</c> (U06).</param>
    /// <param name="did3320">Raw payload of ordinary coding block DID <c>0x3320</c> (U32).</param>
    /// <param name="did3350">Raw 8-byte CAFD identifier payload for DID <c>0x3350</c> (U33).</param>
    /// <param name="keyBootloaderId">
    /// Optional parent bootloader key domain to sign with when it differs from <paramref name="activeBootloaderId"/>
    /// (for example, <c>BTLD_00001A90</c> signing under the stock <c>00001A83</c> key domain).
    /// </param>
    /// <returns>The 132-byte signature payload to write to DID <c>0x3351</c> (without the <c>2E 33 51</c> prefix).</returns>
    byte[] GenerateSignature(
        string activeBootloaderId,
        ReadOnlySpan<byte> did3300,
        ReadOnlySpan<byte> did3320,
        ReadOnlySpan<byte> did3350,
        string? keyBootloaderId = null);
}

/// <summary>Placeholder coding signature generator; production signing is not yet implemented.</summary>
public sealed class UnimplementedCodingSignatureGenerator : ICodingSignatureGenerator
{
    public byte[] GenerateSignature(
        string activeBootloaderId,
        ReadOnlySpan<byte> did3300,
        ReadOnlySpan<byte> did3320,
        ReadOnlySpan<byte> did3350,
        string? keyBootloaderId = null) =>
        throw new NotSupportedException("Production coding signature generation (U34) is not implemented.");
}

/// <summary>Label-to-binary format parsers used by captured signature tests (port of helpers in <c>generate_coding_signature.py</c>).</summary>
public static partial class CodingSignatureLabels
{
    private const byte CafdSgbmType = 0x05;

    /// <summary>Parses DID 0x3350 as raw hex or a <c>CAFD_&lt;id&gt;_&lt;a&gt;_&lt;b&gt;_&lt;c&gt;</c> label.</summary>
    /// <remarks>
    /// The label's four version fields are decimal and encoded as single bytes. The resulting SGBM
    /// identifier is exactly eight bytes: one type byte, the four-byte ID, and three version bytes.
    /// </remarks>
    public static byte[] ParseCafdId(string value)
    {
        value = value.Trim();
        var match = CafdLabelRegex().Match(value);
        if (match.Success)
        {
            byte[] versions = new byte[3];
            for (int i = 0; i < 3; i++)
            {
                int version = int.Parse(match.Groups[i + 2].Value);
                if (version > 255)
                    throw new FormatException("CAFD version fields must be in the range 000..255.");
                versions[i] = (byte)version;
            }
            byte[] id = Convert.FromHexString(match.Groups[1].Value);
            return [CafdSgbmType, .. id, .. versions];
        }

        byte[] result;
        try
        {
            result = XmlSecurityResponseGenerator.ParseHex(value, "DID 0x3350 payload");
        }
        catch (FormatException ex)
        {
            throw new FormatException(
                "DID 0x3350 must be eight hex bytes or CAFD_XXXXXXXX_xxx_xxx_xxx.", ex);
        }
        if (result.Length != 8)
            throw new FormatException("DID 0x3350 payload must contain exactly eight bytes.");
        return result;
    }

    /// <summary>Reads the four-byte ID from a BTLD label or raw hex bytes.</summary>
    public static byte[] ParseBootloaderId(string value) => XmlSecurityResponseGenerator.ParseBootloaderId(value);

    [GeneratedRegex(@"^CAFD_([0-9a-fA-F]{8})_(\d{3})_(\d{3})_(\d{3})$", RegexOptions.IgnoreCase)]
    private static partial Regex CafdLabelRegex();
}
