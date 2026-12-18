using System.Numerics;
using BmwCoder.DmeFlasher.Operations;

namespace BmwCoder.DmeFlasher.Coding;

/// <summary>
/// Generates the DME NCD coding signature written to DID <c>0x3351</c> from an NCD signing-key XML
/// database (port of <c>generate_coding_signature.py</c>).
/// </summary>
/// <remarks>
/// Reuses the DER/RSA/digest/key-lookup helpers of <see cref="XmlSecurityResponseGenerator"/>,
/// mirroring how the Python script imports them from <c>generate_security_response.py</c>; only the
/// AES key used to unwrap encrypted XML key records and the signed-input layout differ.
/// </remarks>
public sealed class XmlCodingSignatureGenerator : ICodingSignatureGenerator
{
    private static readonly byte[] NcodXmlAesKey = Convert.FromHexString("D6E333C540863829C622B439B7D9A6C6");

    private readonly string _xmlPath;

    public XmlCodingSignatureGenerator(string xmlPath)
    {
        _xmlPath = xmlPath ?? throw new ArgumentNullException(nameof(xmlPath));
    }

    /// <inheritdoc />
    public byte[] GenerateSignature(
        string activeBootloaderId,
        ReadOnlySpan<byte> did3300,
        ReadOnlySpan<byte> did3320,
        ReadOnlySpan<byte> did3350,
        string? keyBootloaderId = null)
    {
        if (did3350.Length != 8)
            throw new FormatException("DID 0x3350 payload must contain exactly eight bytes.");

        XmlSecurityResponseGenerator.ParseBootloaderId(activeBootloaderId); // validate the active ID
        byte[] keyIdBytes = XmlSecurityResponseGenerator.ParseBootloaderId(keyBootloaderId ?? activeBootloaderId);

        var (keyType, plain, encodedKey, digestAlgorithm) = XmlSecurityResponseGenerator.FindKey(_xmlPath, keyIdBytes);
        byte[] keyBytes = plain ? encodedKey : XmlSecurityResponseGenerator.AesCbcDecrypt(encodedKey, NcodXmlAesKey);

        // The active coding blocks are signed in DID order. DID 0x3351 itself and UDS framing are
        // excluded: 3300 || 3320 || 3350.
        byte[] signedData = new byte[did3300.Length + did3320.Length + did3350.Length];
        did3300.CopyTo(signedData);
        did3320.CopyTo(signedData.AsSpan(did3300.Length));
        did3350.CopyTo(signedData.AsSpan(did3300.Length + did3320.Length));

        if (keyType >= 20)
        {
            if (keyType > 23)
                throw new ArgumentException($"Unsupported RSA key type: {keyType}.");

            var (modulus, exponent) = XmlSecurityResponseGenerator.Pkcs8RsaNumbers(keyBytes);
            byte[] digest = XmlSecurityResponseGenerator.DigestBytes(digestAlgorithm, signedData);
            int modulusBytes = (int)(modulus.GetBitLength() / 8);
            if (digest.Length > modulusBytes)
                throw new FormatException("Digest is too large for the RSA modulus.");

            byte[] block = new byte[modulusBytes];
            digest.CopyTo(block, 0);
            Array.Reverse(block);

            BigInteger blockInt = new(block, isUnsigned: true, isBigEndian: true);
            BigInteger sigInt = BigInteger.ModPow(blockInt, exponent, modulus);
            byte[] rawSignature = XmlSecurityResponseGenerator.ToFixedBigEndian(sigInt, modulusBytes);

            byte[] signature = new byte[4 + rawSignature.Length];
            int wordCount = rawSignature.Length / 4;
            signature[0] = (byte)(wordCount >> 24);
            signature[1] = (byte)(wordCount >> 16);
            signature[2] = (byte)(wordCount >> 8);
            signature[3] = (byte)wordCount;
            XmlSecurityResponseGenerator.ReverseWords(rawSignature).CopyTo(signature, 4);
            return signature;
        }

        // Symmetric branch: Digest(key || input || key), without RSA framing.
        byte[] symmetricInput = new byte[keyBytes.Length + signedData.Length + keyBytes.Length];
        keyBytes.CopyTo(symmetricInput, 0);
        signedData.CopyTo(symmetricInput, keyBytes.Length);
        keyBytes.CopyTo(symmetricInput, keyBytes.Length + signedData.Length);
        return XmlSecurityResponseGenerator.DigestBytes(digestAlgorithm, symmetricInput);
    }
}
