using System.Security.Cryptography;
using BmwCoder.DmeFlasher.Packages;

namespace BmwCoder.DmeFlasher.Tests;

public enum FirmwareWireFault
{
    None, DelayedErase, PendingWithoutFinal, AckWithoutFinal, UnrelatedPending, DropAfterSecondBlock, DropToBootAfterSecondBlock,
    WrongBlockEcho, InvalidDownloadLimit
}

/// <summary>Test-only programming endpoint. Slot numbers are not memory addresses.</summary>
internal sealed class SyntheticFirmwareEcu : IDisposable
{
    public const byte Address = 0x52;
    public const byte RoutineGroup = 0xF5;
    public const byte Erase = 0xA0;
    public const byte Verify = 0xA1;
    public const byte Dependencies = 0xA2;
    public const int MessageLimit = 2048;

    private readonly RSA _authority = RSA.Create();
    private readonly IReadOnlyDictionary<string, byte[]> _signatures;
    private readonly UpdateFault _fault;
    private readonly FirmwareWireFault _wireFault;
    private readonly Dictionary<byte, IReadOnlyList<SyntheticSlot>> _packages;
    private readonly Dictionary<ushort, SyntheticSlot> _slots;
    private readonly HashSet<byte> _erased = [];
    private readonly HashSet<byte> _verified = [];
    private readonly Dictionary<ushort, byte[]> _finished = [];
    private Download? _download;
    private bool _dependenciesVerified;

    public SyntheticFirmwareEcu(IReadOnlyList<SyntheticSlot> slots, RSAParameters publicKey,
        IReadOnlyDictionary<string, byte[]> signatures, UpdateFault fault, FirmwareWireFault wireFault)
    {
        _authority.ImportParameters(publicKey);
        _signatures = signatures;
        _fault = fault;
        _wireFault = wireFault;
        _slots = slots.ToDictionary(item => item.Number);
        _packages = slots.GroupBy(item => item.PackageNumber).ToDictionary(group => group.Key,
            group => (IReadOnlyList<SyntheticSlot>)group.ToArray());
    }

    public int EraseRequests { get; private set; }
    public int DownloadRequests { get; private set; }
    public int ExitRequests { get; private set; }
    public int VerifyRequests { get; private set; }
    public int ResetRequests { get; private set; }
    public int BufferedBytes => _download?.AcceptedBytes ?? 0;
    public List<(ushort Slot, byte Counter, int Length)> Blocks { get; } = [];
    public Dictionary<FlashRange, byte[]> InstalledSegments { get; } = new();

    // A null reply disconnects the test TCP peer after it consumed the request.
    public byte[]? Respond(byte[] pdu) => pdu switch
    {
        [0x31, 1, RoutineGroup, Erase, var package] => ErasePackage(package),
        [0x31, 1, RoutineGroup, Verify, var package] => VerifyPackage(package),
        [0x31, 1, RoutineGroup, Dependencies] => VerifyDependencies(),
        [0x34, 0, 0x32, var slotHigh, var slotLow, var sizeHigh, var sizeMiddle, var sizeLow] =>
            BeginDownload((ushort)((slotHigh << 8) | slotLow), (sizeHigh << 16) | (sizeMiddle << 8) | sizeLow),
        [0x36, var counter, ..] => Transfer(counter, pdu.AsSpan(2)),
        [0x37] => Exit(),
        [0x11, 1] => Reset(),
        _ => Negative(pdu[0], 0x13)
    };

    private byte[] ErasePackage(byte package)
    {
        EraseRequests++;
        if (_download != null || _erased.Contains(package) || !_packages.TryGetValue(package, out var segments))
            return Negative(0x31, 0x24);

        string digest = segments[0].Package.BinarySha256;
        if (!_signatures.TryGetValue(digest, out var signature) ||
            !_authority.VerifyHash(Convert.FromHexString(digest), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            return Negative(0x31, 0x33);

        _erased.Add(package);
        return [0x71, 1, RoutineGroup, Erase, package, 0];
    }

    private byte[] BeginDownload(ushort number, int size)
    {
        DownloadRequests++;
        if (_download != null || !_slots.TryGetValue(number, out var slot) || !_erased.Contains(slot.PackageNumber) ||
            _verified.Contains(slot.PackageNumber) || _finished.ContainsKey(number) || size != slot.Segment.Target.Length)
            return Negative(0x34, 0x24);

        _download = new Download(slot, new byte[size]);
        return _wireFault == FirmwareWireFault.InvalidDownloadLimit ? [0x74, 0x20, 2] : [0x74, 0x20, 0x08, 0];
    }

    private byte[]? Transfer(byte counter, ReadOnlySpan<byte> payload)
    {
        if (_download == null || counter != unchecked((byte)(_download.Blocks + 1)))
            return Negative(0x36, 0x73);
        if (payload.Length == 0 || payload.Length > MessageLimit - 2 ||
            payload.Length > _download.Bytes.Length - _download.AcceptedBytes)
            return Negative(0x36, 0x13);

        payload.CopyTo(_download.Bytes.AsSpan(_download.AcceptedBytes));
        _download.AcceptedBytes += payload.Length;
        _download.Blocks++;
        Blocks.Add((_download.Slot.Number, counter, payload.Length));
        if ((_wireFault is FirmwareWireFault.DropAfterSecondBlock or FirmwareWireFault.DropToBootAfterSecondBlock) && Blocks.Count == 2)
            return null;
        return [0x76, _wireFault == FirmwareWireFault.WrongBlockEcho ? unchecked((byte)(counter + 1)) : counter];
    }

    private byte[] Exit()
    {
        ExitRequests++;
        if (_download == null || _download.AcceptedBytes != _download.Bytes.Length)
            return Negative(0x37, 0x24);
        _finished.Add(_download.Slot.Number, _download.Bytes);
        InstalledSegments.Add(_download.Slot.Segment.Target, _download.Bytes);
        _download = null;
        return [0x77];
    }

    private byte[] VerifyPackage(byte package)
    {
        VerifyRequests++;
        if (!_erased.Contains(package) || !_packages.TryGetValue(package, out var segments) || _download != null)
            return Negative(0x31, 0x24);
        if (_fault == UpdateFault.MemoryUnverified && package == 1)
            return Negative(0x31, 0x22);

        bool matches = segments.All(slot => _finished.TryGetValue(slot.Number, out var bytes) &&
            Convert.ToHexString(SHA256.HashData(bytes)) == slot.Segment.Sha256);
        if (matches)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var slot in segments.OrderBy(slot => slot.Segment.Source.Start))
                hash.AppendData(_finished[slot.Number]);
            matches = Convert.ToHexString(hash.GetHashAndReset()) == segments[0].Package.BinarySha256;
        }
        if (matches)
            _verified.Add(package);
        return [0x71, 1, RoutineGroup, Verify, package, matches ? (byte)0 : (byte)1];
    }

    private byte[] VerifyDependencies()
    {
        _dependenciesVerified = _verified.Count == _packages.Count && _fault != UpdateFault.DependencyRejected;
        return [0x71, 1, RoutineGroup, Dependencies, _dependenciesVerified ? (byte)1 : (byte)0];
    }

    private byte[] Reset()
    {
        ResetRequests++;
        return _dependenciesVerified ? [0x51, 1] : Negative(0x11, 0x22);
    }

    private static byte[] Negative(byte sid, byte reason) => [0x7F, sid, reason];

    public void Dispose() => _authority.Dispose();

    private sealed record Download(SyntheticSlot Slot, byte[] Bytes)
    {
        public int AcceptedBytes { get; set; }
        public int Blocks { get; set; }
    }
}

internal sealed record SyntheticSlot(byte PackageNumber, ushort Number, SweLayout Package, SweSegment Segment);
