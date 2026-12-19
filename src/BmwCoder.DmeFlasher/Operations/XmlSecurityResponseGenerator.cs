using System.Numerics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace BmwCoder.DmeFlasher.Operations;

/// <summary>
/// Generates MEVD17.2.G UDS <c>SecurityAccess</c> (<c>0x27</c>) send-key payloads from an
/// authentication-key XML database (port of <c>generate_security_response.py</c>).
/// </summary>
public sealed partial class XmlSecurityResponseGenerator : ISecurityResponseGenerator
{
    private static readonly byte[] AuthXmlAesKey = Convert.FromHexString("C26E0E82B5D42F15715C3701EF46EB0E");
    private static readonly byte[] ZeroIv = new byte[16];

    private readonly string _xmlPath;

    public XmlSecurityResponseGenerator(string xmlPath)
    {
        _xmlPath = xmlPath ?? throw new ArgumentNullException(nameof(xmlPath));
    }

    /// <inheritdoc />
    public byte[] GenerateResponse(string activeBootloaderId, ReadOnlySpan<byte> seed, string? keyBootloaderId = null)
    {
        byte[] idBytes = ParseBootloaderId(activeBootloaderId);
        byte[] keyIdBytes = string.IsNullOrEmpty(keyBootloaderId) ? idBytes : ParseBootloaderId(keyBootloaderId);

        var (keyType, plain, encodedKey, digestAlgorithm) = FindKey(_xmlPath, keyIdBytes);
        byte[] keyBytes = plain ? encodedKey : AesCbcDecrypt(encodedKey, AuthXmlAesKey);

        // G.E() input in D.E(seed, F, id): FF FF FF FF || BL_ID || seed.
        byte[] signedData = new byte[4 + idBytes.Length + seed.Length];
        signedData[0] = 0xFF;
        signedData[1] = 0xFF;
        signedData[2] = 0xFF;
        signedData[3] = 0xFF;
        idBytes.CopyTo(signedData, 4);
        seed.CopyTo(signedData.AsSpan(4 + idBytes.Length));

        if (keyType >= 20)
        {
            if (keyType > 23)
                throw new ArgumentException($"Unsupported RSA key type: {keyType}.");

            var (modulus, exponent) = Pkcs8RsaNumbers(keyBytes);
            byte[] digest = DigestBytes(digestAlgorithm, signedData);
            int modulusBytes = (int)(modulus.GetBitLength() / 8);

            byte[] block = new byte[modulusBytes];
            digest.CopyTo(block, 0);
            Array.Reverse(block);

            BigInteger blockInt = new(block, isUnsigned: true, isBigEndian: true);
            BigInteger sigInt = BigInteger.ModPow(blockInt, exponent, modulus);
            byte[] rawSignature = ToFixedBigEndian(sigInt, modulusBytes);

            // D.h(): 4-byte word-count prefix followed by the signature in reversed words.
            byte[] response = new byte[4 + rawSignature.Length];
            int wordCount = rawSignature.Length / 4;
            response[0] = (byte)(wordCount >> 24);
            response[1] = (byte)(wordCount >> 16);
            response[2] = (byte)(wordCount >> 8);
            response[3] = (byte)wordCount;
            ReverseWords(rawSignature).CopyTo(response, 4);
            return response;
        }

        // G.E() symmetric branch: Digest(key || input || key).
        byte[] symmetricInput = new byte[keyBytes.Length + signedData.Length + keyBytes.Length];
        keyBytes.CopyTo(symmetricInput, 0);
        signedData.CopyTo(symmetricInput, keyBytes.Length);
        keyBytes.CopyTo(symmetricInput, keyBytes.Length + signedData.Length);
        return DigestBytes(digestAlgorithm, symmetricInput);
    }

    public static byte[] ParseHex(string value, string label)
    {
        string compact = SeparatorRegex().Replace(value.Trim(), string.Empty);
        if (compact.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            compact = compact[2..];
        if (compact.Length == 0 || compact.Length % 2 != 0 || !HexRegex().IsMatch(compact))
            throw new FormatException($"Invalid {label}: expected hexadecimal bytes.");
        return Convert.FromHexString(compact);
    }

    public static byte[] ParseBootloaderId(string value)
    {
        value = value.Trim();
        var match = BootloaderLabelRegex().Match(value);
        if (match.Success)
            return Convert.FromHexString(match.Groups[1].Value);

        byte[] idBytes;
        try
        {
            idBytes = ParseHex(value, "bootloader ID");
        }
        catch (FormatException ex)
        {
            throw new FormatException(
                "Bootloader ID must be 8 hex digits, BTLD-XXXXXXXX-xx.xx.xx, or BTLD_XXXXXXXX_xxx_xxx_xxx.", ex);
        }
        if (idBytes.Length != 4)
            throw new FormatException("Bootloader ID must contain exactly four bytes.");
        return idBytes;
    }

    /// <summary>Shared with <see cref="BmwCoder.DmeFlasher.Coding.XmlCodingSignatureGenerator"/> (different AES key).</summary>
    internal static byte[] AesCbcDecrypt(byte[] ciphertext, byte[] aesKey)
    {
        if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0)
            throw new FormatException("Encrypted key data is not a whole AES block.");

        using var aes = Aes.Create();
        aes.Key = aesKey;
        aes.IV = ZeroIv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor();
        byte[] padded = decryptor.TransformFinalBlock(ciphertext, 0, ciphertext.Length);

        int paddingLength = padded[^1];
        if (paddingLength is < 1 or > 16 || paddingLength > padded.Length)
            throw new FormatException("Invalid PKCS#5 padding in encrypted key data.");
        for (int i = padded.Length - paddingLength; i < padded.Length; i++)
        {
            if (padded[i] != paddingLength)
                throw new FormatException("Invalid PKCS#5 padding in encrypted key data.");
        }
        return padded[..^paddingLength];
    }

    internal static (byte Tag, byte[] Value, int NextOffset) DerRead(byte[] data, int offset)
    {
        if (offset + 2 > data.Length)
            throw new FormatException("Truncated DER data.");
        byte tag = data[offset];
        byte lengthByte = data[offset + 1];
        offset += 2;
        int length;
        if ((lengthByte & 0x80) != 0)
        {
            int count = lengthByte & 0x7F;
            if (count == 0 || offset + count > data.Length)
                throw new FormatException("Invalid DER length.");
            length = 0;
            for (int i = 0; i < count; i++)
                length = (length << 8) | data[offset + i];
            offset += count;
        }
        else
        {
            length = lengthByte;
        }
        int end = offset + length;
        if (end > data.Length)
            throw new FormatException("Truncated DER value.");
        return (tag, data[offset..end], end);
    }

    internal static (BigInteger Modulus, BigInteger Exponent) Pkcs8RsaNumbers(byte[] encoded)
    {
        var (tag, outer, end) = DerRead(encoded, 0);
        if (tag != 0x30 || end != encoded.Length)
            throw new FormatException("Invalid PKCS#8 RSA key.");

        int offset = 0;
        (_, _, offset) = DerRead(outer, offset); // version
        (tag, _, offset) = DerRead(outer, offset); // AlgorithmIdentifier
        if (tag != 0x30)
            throw new FormatException("Invalid PKCS#8 AlgorithmIdentifier.");
        (tag, byte[] privateDer, offset) = DerRead(outer, offset);
        if (tag != 0x04 || offset != outer.Length)
            throw new FormatException("Invalid PKCS#8 private key field.");

        (tag, byte[] pkcs1, end) = DerRead(privateDer, 0);
        if (tag != 0x30 || end != privateDer.Length)
            throw new FormatException("Invalid RSA private key.");

        offset = 0;
        BigInteger modulus = BigInteger.Zero;
        for (int i = 0; i < 2; i++) // version, modulus
        {
            (tag, byte[] value, offset) = DerRead(pkcs1, offset);
            if (tag != 0x02)
                throw new FormatException("Invalid RSA private key integer.");
            if (i == 1)
                modulus = new BigInteger(value, isUnsigned: true, isBigEndian: true);
        }
        (_, _, offset) = DerRead(pkcs1, offset); // public exponent (not used)
        (tag, byte[] privateExponent, _) = DerRead(pkcs1, offset);
        if (tag != 0x02)
            throw new FormatException("Invalid RSA private exponent.");
        BigInteger exponent = new(privateExponent, isUnsigned: true, isBigEndian: true);
        if (modulus <= 0 || exponent <= 0)
            throw new FormatException("Invalid RSA modulus or private exponent.");
        return (modulus, exponent);
    }

    internal static (int KeyType, bool Plain, byte[] EncodedKey, string DigestAlg) FindKey(
        string xmlPath, byte[] bootloaderId)
    {
        string wanted = Convert.ToHexString(bootloaderId);
        var root = XDocument.Load(xmlPath).Root
            ?? throw new FormatException("Authentication key XML has no root element.");

        foreach (var entry in root.Elements())
        {
            var blId = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "BL_ID");
            var keyData = entry.Elements().FirstOrDefault(e => e.Name.LocalName == "keyData");
            if (blId is null || keyData is null)
                continue;

            var match = EntryBlIdRegex().Match((blId.Value ?? string.Empty).Trim());
            if (!match.Success || !string.Equals(match.Groups[1].Value, wanted, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!int.TryParse(keyData.Attribute("type")?.Value, out int keyType))
                throw new FormatException($"Key {wanted} has an invalid type.");
            bool plainText = string.Equals(entry.Attribute("plain")?.Value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
            byte[] encoded = ParseHex(keyData.Value ?? string.Empty, "key data");
            string digest = keyData.Attribute("digestAlg")?.Value ?? "MD5";
            return (keyType, plainText, encoded, digest);
        }
        throw new InvalidOperationException($"No authentication key for bootloader ID {wanted}.");
    }

    internal static byte[] DigestBytes(string name, byte[] data)
    {
        string normalized = DigestSeparatorRegex().Replace(name.Trim(), string.Empty).ToLowerInvariant();
        return normalized switch
        {
            "md5" => MD5.HashData(data),
            "sha1" => SHA1.HashData(data),
            "sha256" => SHA256.HashData(data),
            "sha384" => SHA384.HashData(data),
            "sha512" => SHA512.HashData(data),
            _ => throw new NotSupportedException($"Unsupported digest algorithm: {name}.")
        };
    }

    internal static byte[] ReverseWords(byte[] data)
    {
        if (data.Length % 4 != 0)
            throw new FormatException("RSA signature length is not a multiple of four bytes.");
        byte[] reversed = new byte[data.Length];
        for (int src = data.Length - 4, dst = 0; src >= 0; src -= 4, dst += 4)
            Array.Copy(data, src, reversed, dst, 4);
        return reversed;
    }

    internal static byte[] ToFixedBigEndian(BigInteger value, int length)
    {
        byte[] bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length == length)
            return bytes;
        if (bytes.Length > length)
            throw new FormatException("RSA signature exceeds modulus byte length.");
        byte[] padded = new byte[length];
        bytes.CopyTo(padded, length - bytes.Length);
        return padded;
    }

    [GeneratedRegex(@"[\s:_-]")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]+$")]
    private static partial Regex HexRegex();

    [GeneratedRegex(@"^(?:btld[-_])?([0-9a-fA-F]{8})(?:-\d{2}\.\d{2}\.\d{2}|_\d{3}_\d{3}_\d{3})?$", RegexOptions.IgnoreCase)]
    private static partial Regex BootloaderLabelRegex();

    [GeneratedRegex(@"^btld-([0-9a-fA-F]{8})-.*$")]
    private static partial Regex EntryBlIdRegex();

    [GeneratedRegex(@"[-_/]")]
    private static partial Regex DigestSeparatorRegex();
}
