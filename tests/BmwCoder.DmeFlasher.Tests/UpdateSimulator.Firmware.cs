using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.DmeFlasher.Packages;
using BmwCoder.Transport;
using BmwCoder.Uds;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

internal sealed record SyntheticFirmwareArtifacts(IReadOnlyDictionary<string, byte[]> Images, RSAParameters PublicKey,
    IReadOnlyDictionary<string, byte[]> Signatures);

internal sealed partial class UpdateSimulator
{
    public static readonly TimeSpan FirmwareResponseWindow = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan PendingInterval = TimeSpan.FromMilliseconds(100);
    private readonly SyntheticFirmwareArtifacts _artifacts;
    private FirmwareWireFault _wireFault;
    private readonly UdsClient _firmwareUds;
    private SyntheticFirmwareEcu? _firmwareEcu;
    private bool _interruptedInBoot;

    public IReadOnlyDictionary<FlashRange, byte[]> InstalledSegments => _firmwareEcu?.InstalledSegments ?? EmptySegments;
    private static readonly Dictionary<FlashRange, byte[]> EmptySegments = new();
    public int InstallCalls { get; private set; }
    public int RecoverCalls { get; private set; }
    /// <summary>Number of upcoming recovery installs that drop to boot state after the second block.</summary>
    public int FailRecoveries { get; set; }
    public int EraseFrames { get; private set; }
    public int PendingFrames { get; private set; }
    public bool FirmwareTimedOut { get; private set; }
    public TimeSpan InstallElapsed { get; private set; }
    public SyntheticFirmwareEcu? FirmwareEcu => _firmwareEcu;

    public async Task<InstallReceipt> InstallAsync(AuthorizedInstall approved, CancellationToken token)
    {
        Assert.AreEqual("recovery_required", approved.Operation.Status);
        Assert.IsNotNull(approved.Operation.CodingBackupSha256);
        Assert.AreEqual(OperationOutcome.Pending, approved.Operation.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Pending, approved.Operation.Evidence.EkpsCleanup);
        Assert.IsNull(_firmwareEcu, "An interrupted install must not be automatically repeated.");
        InstallCalls++;
        Events.Add("install");
        return await RunInstallAsync(approved.Operation, approved.Packages, token);
    }

    public async Task<InstallReceipt> RecoverAsync(AuthorizedRecovery approved, CancellationToken token)
    {
        Assert.AreEqual("recovery_required", approved.Operation.Status);
        Assert.AreEqual(OperationOutcome.Pending, approved.Operation.Evidence.Recovery);
        Assert.IsTrue(approved.Plan.WritesPermitted);
        Assert.AreNotEqual(RecoveryState.Unreachable, approved.Assessment.State);
        Assert.AreNotEqual(RecoveryState.BootloaderReplaced, approved.Assessment.State);
        RecoverCalls++;
        Events.Add("recover");
        _firmwareEcu?.Dispose();
        _firmwareEcu = null;
        _interruptedInBoot = false;
        _wireFault = FailRecoveries-- > 0 ? FirmwareWireFault.DropToBootAfterSecondBlock : FirmwareWireFault.None;
        return await RunInstallAsync(approved.Operation, approved.Packages, token);
    }

    private async Task<InstallReceipt> RunInstallAsync(OperationReport operation, IReadOnlyList<SweLayout> packages, CancellationToken token)
    {
        var images = new Dictionary<string, byte[]>();
        foreach (var layout in packages)
        {
            if (!_artifacts.Images.TryGetValue(layout.BinarySha256, out var image))
                throw new CryptographicException("Simulator firmware package is unavailable.");
            byte[] snapshot = (byte[])image.Clone();
            if (Convert.ToHexString(SHA256.HashData(snapshot)) != layout.BinarySha256)
                throw new CryptographicException("Simulator firmware bytes no longer match package approval.");
            images.Add(layout.BinarySha256, snapshot);
        }

        ushort nextSlot = 1;
        var groups = packages.Select((layout, index) => layout.Segments.Select(segment =>
            new SyntheticSlot((byte)(index + 1), nextSlot++, layout, segment)).ToArray()).ToArray();
        _firmwareEcu = new SyntheticFirmwareEcu(groups.SelectMany(group => group).ToArray(), _artifacts.PublicKey,
            _artifacts.Signatures, _fault, _wireFault);
        _mode[Dme] = _mode[Ekps] = 3;
        InterruptInstall?.Invoke();
        token.ThrowIfCancellationRequested();

        long start = Stopwatch.GetTimestamp();
        try
        {
            var software = new List<SweOutcome>();
            foreach (var slots in groups)
            {
                var first = slots[0];
                await RunRoutineAsync(SyntheticFirmwareEcu.Erase, first.PackageNumber, 0, token);
                var transferred = new List<SegmentOutcome>();
                int skip = first.PackageNumber == 1 && _fault == UpdateFault.IncompleteSegment ? 1 : 0;
                foreach (var slot in slots.Skip(skip))
                    transferred.Add(await TransferSlotAsync(slot, images[first.Package.BinarySha256], token));
                await RunRoutineAsync(SyntheticFirmwareEcu.Verify, first.PackageNumber, 0, token);
                software.Add(new SweOutcome(first.Package, transferred.AsReadOnly(), 0));
            }
            await RunRoutineAsync(SyntheticFirmwareEcu.Dependencies, null, 1, token);
            await ExchangeFirmwareAsync([0x11, 1], [0x51, 1], token);
            BeforeReceipt?.Invoke();
            Guid receiptOperation = _fault == UpdateFault.WrongReceipt ? Guid.NewGuid() : operation.OperationId;
            var reset = _fault == UpdateFault.StaleResetReceipt ? operation.UpdatedAt.AddSeconds(-1) : DateTimeOffset.UtcNow;
            return new InstallReceipt(receiptOperation, operation.VehicleReference, operation.PackageSha256,
                software.AsReadOnly(), 1, reset);
        }
        catch (TimeoutException)
        {
            FirmwareTimedOut = true;
            throw;
        }
        finally
        {
            InstallElapsed = Stopwatch.GetElapsedTime(start);
        }
    }

    private Task RunRoutineAsync(byte routine, byte? package, byte expectedResult, CancellationToken token) => package is { } number
        ? ExchangeFirmwareAsync([0x31, 1, SyntheticFirmwareEcu.RoutineGroup, routine, number],
            [0x71, 1, SyntheticFirmwareEcu.RoutineGroup, routine, number, expectedResult], token)
        : ExchangeFirmwareAsync([0x31, 1, SyntheticFirmwareEcu.RoutineGroup, routine],
            [0x71, 1, SyntheticFirmwareEcu.RoutineGroup, routine, expectedResult], token);

    private async Task<SegmentOutcome> TransferSlotAsync(SyntheticSlot slot, byte[] binary, CancellationToken token)
    {
        int length = checked((int)slot.Segment.Source.Length);
        int offset = checked((int)slot.Segment.Source.Start);
        // The two-byte field is a fixture slot number, never a vehicle address.
        byte[] limit = await ExchangeFirmwareAsync([0x34, 0, 0x32, (byte)(slot.Number >> 8), (byte)slot.Number,
            (byte)(length >> 16), (byte)(length >> 8), (byte)length], [0x74], token, exact: false);
        int maxMessage = DecodeMessageLimit(limit);
        return new SegmentOutcome(slot.Segment.Target, await TransferBlocksAsync(binary.AsMemory(offset, length), maxMessage, token));
    }

    private static int DecodeMessageLimit(byte[] reply)
    {
        if (reply.Length < 2 || (reply[0] & 0x0F) != 0 || reply[0] >> 4 != reply.Length - 1 || reply.Length > 5)
            throw new FormatException("The synthetic download response contained a malformed length limit.");
        uint value = 0;
        foreach (byte data in reply.AsSpan(1))
            value = (value << 8) | data;
        if (value is < 3 or > 0xFFFE)
            throw new FormatException("The negotiated limit cannot carry a data block in an HSFZ frame.");
        return (int)value;
    }

    private async Task<TransferAudit> TransferBlocksAsync(ReadOnlyMemory<byte> bytes, int maxMessage, CancellationToken token)
    {
        var audit = new TransferAudit(bytes.Length, maxMessage);
        while (audit.AcceptedBytes < bytes.Length)
        {
            int payloadBytes = Math.Min(bytes.Length - audit.AcceptedBytes, maxMessage - 2);
            byte counter = unchecked((byte)(audit.AcceptedBlocks + 1));
            audit.ObserveRequest(counter, payloadBytes);
            byte[] request = [0x36, counter, .. bytes.Span.Slice(audit.AcceptedBytes, payloadBytes)];
            await ExchangeFirmwareAsync(request, [0x76, counter], token);
            audit.ObserveAcceptance(counter);
        }
        await ExchangeFirmwareAsync([0x37], [0x77], token);
        audit.ObserveSuccessfulExit();
        return audit;
    }

    private async Task<byte[]> ExchangeFirmwareAsync(byte[] request, byte[] expected, CancellationToken token, bool exact = true)
    {
        var reply = await _firmwareUds.SendRawAsync(SyntheticFirmwareEcu.Address, request, token).ConfigureAwait(false);
        if (!reply.IsPositive && reply.OriginalSid == request[0])
            throw new UdsNegativeResponseException(reply.SourceAddress, request[0], reply.Nrc ?? Nrc.GeneralReject);
        if (reply.SourceAddress != SyntheticFirmwareEcu.Address || reply.ResponseSid != expected[0] ||
            !reply.Data.AsSpan().StartsWith(expected.AsSpan(1)) || (exact && reply.Data.Length != expected.Length - 1))
            throw new FormatException("The loopback ECU did not confirm the requested firmware operation.");
        return reply.Data[(expected.Length - 1)..];
    }

    private async Task<bool> ReplyToFirmwareAsync(NetworkStream stream, byte tester, byte[] pdu, int connection, CancellationToken token)
    {
        Assert.IsNotNull(_firmwareEcu);
        const byte ecu = SyntheticFirmwareEcu.Address;
        await stream.WriteAsync(new HsfzFrame(tester, [], ecu, HsfzFrame.ControlAcknowledgeTransfer).ToByteArray(), token);

        if (pdu is [0x31, 1, SyntheticFirmwareEcu.RoutineGroup, SyntheticFirmwareEcu.Erase, _])
        {
            EraseFrames++;
            if (EraseFrames == 1)
            {
                if (_wireFault is FirmwareWireFault.AckWithoutFinal or FirmwareWireFault.PendingWithoutFinal or FirmwareWireFault.UnrelatedPending)
                {
                    await ObserveDeadlineAsync(stream, tester, token);
                    return false;
                }
                int count = _wireFault == FirmwareWireFault.DelayedErase ? 6 : 1;
                for (int i = 0; i < count; i++)
                {
                    await SendPendingAsync(stream, tester, ecu, token);
                    if (count > 1)
                        await Task.Delay(PendingInterval, token);
                }
            }
        }

        byte[]? reply = _firmwareEcu.Respond(pdu);
        if (reply == null)
        {
            _interruptedInBoot = _wireFault == FirmwareWireFault.DropToBootAfterSecondBlock;
            return false;
        }
        if (pdu is [0x11, 1] && reply is [0x51, 1])
        {
            _installed = true;
            _codingActive = false;
            _session[Dme] = 1;
            _resetConnection = connection;
        }
        await stream.WriteAsync(new HsfzFrame(tester, reply, ecu).ToByteArray(), token);
        return true;
    }

    private async Task ObserveDeadlineAsync(NetworkStream stream, byte tester, CancellationToken token)
    {
        Task<int> peerClosed = stream.ReadAsync(new byte[1], token).AsTask();
        if (_wireFault != FirmwareWireFault.AckWithoutFinal)
        {
            byte source = _wireFault == FirmwareWireFault.UnrelatedPending ? (byte)0x53 : SyntheticFirmwareEcu.Address;
            while (!peerClosed.IsCompleted)
            {
                await SendPendingAsync(stream, tester, source, token);
                await Task.WhenAny(peerClosed, Task.Delay(PendingInterval, token));
            }
        }
        Assert.AreEqual(0, await peerClosed, "The client must close this exchange, not retry an uncertain erase.");
    }

    private async Task SendPendingAsync(NetworkStream stream, byte tester, byte ecu, CancellationToken token)
    {
        await stream.WriteAsync(new HsfzFrame(tester, [0x7F, 0x31, 0x78], ecu).ToByteArray(), token);
        PendingFrames++;
    }
}
