using System.Security.Cryptography;
using System.Text;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Diagnostics;

namespace BmwCoder.DmeFlasher.Coding;

public sealed record CodingBackupEvidence(SgbmId Cafd, string Sha256, int BlockCount);

public sealed class VerifiedCodingBackup
{
    private readonly byte[] _vehicleDigest;
    internal VerifiedCodingBackup(CodingBackupEvidence evidence, ReadOnlySpan<byte> vin)
    {
        Evidence = evidence;
        _vehicleDigest = SHA256.HashData(vin);
    }

    public CodingBackupEvidence Evidence { get; }
    internal bool MatchesVehicle(string observedVin) => CryptographicOperations.FixedTimeEquals(_vehicleDigest,
        SHA256.HashData(Encoding.ASCII.GetBytes(observedVin)));
}

internal sealed record SavedCoding(string Vin, byte[] Block, byte[] Cafd, byte[] Signature, byte[] Stamp) : IDisposable
{
    public void Dispose()
    {
        foreach (var bytes in new[] { Block, Cafd, Signature, Stamp })
            CryptographicOperations.ZeroMemory(bytes);
    }
}

/// <summary>Acquires and verifies an encrypted backup in the observed MEVD17.2.G coding layout.</summary>
public static class CodingBackup
{
    public const int KeySize = 32;
    private const byte Gateway = 0x10;
    private const byte Dme = DmeDiagnostics.Address;
    private const int VinSize = 17;
    private const int CodingSize = 45;
    private const int SignatureSize = 132;
    private const int StampSize = 7;
    private const int PlainSize = VinSize + CodingSize + SgbmId.Width + SignatureSize + StampSize;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static ReadOnlySpan<byte> Magic => "BMOSSNCD1\x12"u8;
    private static int FileSize => Magic.Length + NonceSize + TagSize + PlainSize;

    public static async Task<CodingBackupEvidence> CreateAsync(string path, ReadOnlyMemory<byte> key,
        Func<byte, ushort, CancellationToken, Task<DiagnosticReading>> readDid, CancellationToken cancellationToken = default)
    {
        if (key.Length != KeySize)
            throw new ArgumentException("The backup key must contain exactly 32 bytes.", nameof(key));
        byte[] cipher = new byte[FileSize];
        byte[] plain = new byte[PlainSize];
        try
        {
            var vin = await ReadAsync(Gateway, 0xF190).ConfigureAwait(false);
            if (!vin.SequenceEqual(await ReadAsync(Dme, 0xF190).ConfigureAwait(false)))
                throw new FormatException("The gateway and DME report different vehicle identities.");
            var inventory = await ReadCafdAsync().ConfigureAwait(false);
            var coding = await ReadAsync(Dme, 0x3320).ConfigureAwait(false);
            var cafd = await ReadAsync(Dme, 0x3350).ConfigureAwait(false);
            var signature = await ReadAsync(Dme, 0x3351).ConfigureAwait(false);
            var stamp = await ReadAsync(Dme, 0x37FE).ConfigureAwait(false);
            if (vin.Length != VinSize || coding.Length != CodingSize || cafd.Length != SgbmId.Width ||
                signature.Length != SignatureSize || stamp.Length != StampSize)
                throw new FormatException("The ECU coding blocks do not match the observed backup layout.");
            if (!vin.SequenceEqual(await ReadAsync(Gateway, 0xF190).ConfigureAwait(false)) ||
                !vin.SequenceEqual(await ReadAsync(Dme, 0xF190).ConfigureAwait(false)) ||
                SgbmId.Read(cafd) != inventory || inventory != await ReadCafdAsync().ConfigureAwait(false))
                throw new FormatException("The vehicle or CAFD did not match throughout the coding backup.");

            int offset = 0;
            foreach (var bytes in new[] { vin, coding, cafd, signature, stamp })
            {
                bytes.CopyTo(plain, offset);
                offset += bytes.Length;
                CryptographicOperations.ZeroMemory(bytes);
            }
            var identity = Validate(plain);
            Encrypt(key.Span, plain, cipher);

            cancellationToken.ThrowIfCancellationRequested();
            string destination = Path.GetFullPath(path);
            string pending = Path.Combine(Path.GetDirectoryName(destination)!, $".bmwcoder-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(cipher);
                    stream.Flush(flushToDisk: true);
                }
                var evidence = Verify(pending, key.Span);
                if (evidence.Cafd != identity)
                    throw new CryptographicException("The persisted coding backup did not match the acquired snapshot.");
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(pending, destination, overwrite: false);
                return evidence;
            }
            finally
            {
                File.Delete(pending);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }

        async Task<byte[]> ReadAsync(byte ecu, ushort did)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await readDid(ecu, did, cancellationToken).ConfigureAwait(false);
            if (response.Ecu != ecu || response.Did != did || response.Status != "ok")
                throw new FormatException($"ECU 0x{ecu:X2} DID 0x{did:X4} did not return a usable response.");
            return Convert.FromHexString(response.PayloadHex);
        }

        async Task<SgbmId> ReadCafdAsync()
        {
            var svk = SoftwareVersionKey.Read(await ReadAsync(Dme, 0xF101).ConfigureAwait(false));
            var cafds = svk.Entries.Where(entry => entry.ProcessClass == 0x05 && entry.Identifier != 0).Take(2).ToArray();
            if (svk.State != 1 || cafds.Length != 1)
                throw new FormatException("The DME must report application state and exactly one CAFD.");
            return cafds[0];
        }
    }

    public static CodingBackupEvidence Verify(string path, ReadOnlySpan<byte> key) => VerifyForPreflight(path, key).Evidence;

    public static VerifiedCodingBackup VerifyForPreflight(string path, ReadOnlySpan<byte> key) =>
        ReadProtected(path, key, (plain, file) =>
        {
            var evidence = new CodingBackupEvidence(Validate(plain), Convert.ToHexString(SHA256.HashData(file)), 4);
            return new VerifiedCodingBackup(evidence, plain[..VinSize]);
        });

    internal static SavedCoding ReadForRestore(string path, ReadOnlySpan<byte> key, string? expectedSha256 = null) =>
        ReadProtected(path, key, (plain, file) =>
        {
            if (expectedSha256 != null && !string.Equals(expectedSha256, Convert.ToHexString(SHA256.HashData(file)),
                StringComparison.OrdinalIgnoreCase))
                throw new CryptographicException("The coding backup is not the snapshot recorded for this operation.");
            Validate(plain);
            int cafd = VinSize + CodingSize;
            int signature = cafd + SgbmId.Width;
            return new SavedCoding(Encoding.ASCII.GetString(plain[..VinSize]), plain.Slice(VinSize, CodingSize).ToArray(),
                plain.Slice(cafd, SgbmId.Width).ToArray(), plain.Slice(signature, SignatureSize).ToArray(), plain[^StampSize..].ToArray());
        });

    private delegate TResult DecodeSnapshot<TResult>(ReadOnlySpan<byte> plain, ReadOnlySpan<byte> file);

    private static TResult ReadProtected<TResult>(string path, ReadOnlySpan<byte> key, DecodeSnapshot<TResult> decode)
    {
        if (key.Length != KeySize)
            throw new ArgumentException("The backup key must contain exactly 32 bytes.", nameof(key));
        using var stream = File.OpenRead(path);
        if (stream.Length != FileSize)
            throw new FormatException("The coding backup has an unexpected length.");
        Span<byte> file = stackalloc byte[FileSize];
        stream.ReadExactly(file);
        if (stream.ReadByte() != -1 || !file.StartsWith(Magic))
            throw new FormatException("Unrecognized coding backup format.");
        var nonce = file.Slice(Magic.Length, NonceSize);
        var tag = file.Slice(Magic.Length + NonceSize, TagSize);
        Span<byte> plain = stackalloc byte[PlainSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, file[(Magic.Length + NonceSize + TagSize)..], tag, plain, Magic);
            return decode(plain, file);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void Encrypt(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plain, Span<byte> file)
    {
        Magic.CopyTo(file);
        var nonce = file.Slice(Magic.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, file[(Magic.Length + NonceSize + TagSize)..],
            file.Slice(Magic.Length + NonceSize, TagSize), Magic);
    }

    private static SgbmId Validate(ReadOnlySpan<byte> data)
    {
        foreach (byte value in data[..VinSize])
        {
            char character = (char)value;
            if (!(char.IsAsciiDigit(character) || char.IsAsciiLetterUpper(character)) || character is 'I' or 'O' or 'Q')
                throw new FormatException("The vehicle identity is not a valid VIN.");
        }
        if (!data.Slice(VinSize - StampSize, StampSize).SequenceEqual(data[^StampSize..]))
            throw new FormatException("The coding stamp does not match the vehicle identity.");

        var cafd = SgbmId.Read(data.Slice(VinSize + CodingSize, SgbmId.Width));
        if (cafd.ProcessClass != 0x05 || cafd.Identifier == 0 ||
            !data.Slice(VinSize + CodingSize + SgbmId.Width, 4).SequenceEqual(new byte[] { 0, 0, 0, 0x20 }))
            throw new FormatException("The coding signature format or CAFD identity is not supported.");
        return cafd;
    }
}
