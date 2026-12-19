using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.Transport;
using BmwCoder.Uds;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

public enum UpdateFault
{
    None, IncompleteSegment, MemoryUnverified, DependencyRejected, WrongPostResetInventory, WrongReceipt, StaleResetReceipt,
    CodingRejected, DmeCleanupRejected, EkpsCleanupRejected, FinalInventoryChanged, DifferentVehicleAfterReset
}

/// <summary>Loopback gateway for the coordinator, with a separate synthetic firmware endpoint.</summary>
internal sealed partial class UpdateSimulator : IAsyncDisposable, IAuthorizedFirmwareInstaller, ICodingSessionAuthorization
{
    private const byte Dme = 0x12;
    private const byte Ekps = 0x17;
    private const ushort ModeDid = 0x6001;
    private const string Vin = "WBS00000000000001";
    private static readonly SgbmId[] EkpsInventory = [new(1, 21, 1, 1, 1)];

    private readonly SgbmId[] _source;
    private readonly SgbmId[] _destination;
    private readonly UpdateFault _fault;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly HsfzConnection _connection = new() { Timeout = TimeSpan.FromSeconds(3) };
    private readonly UdsClient _uds;
    private readonly Task _server;
    private readonly Dictionary<byte, byte> _session = new() { [Dme] = 1, [Ekps] = 1 };
    private readonly Dictionary<byte, byte> _mode = new() { [Dme] = 0, [Ekps] = 0 };
    private readonly Dictionary<ushort, byte[]> _coding = new()
    {
        [0x3320] = new byte[45], [0x3350] = [5, 0, 0, 0, 1, 0, 0, 1],
        [0x3351] = [0, 0, 0, 0x20, .. new byte[128]], [0x37FE] = "0000001"u8.ToArray()
    };

    private int _connections;
    private int _resetConnection;
    private int _lastExitConnection;
    private readonly HashSet<byte> _verifiedModeExits = [];
    private bool _installed;
    private bool _codingAuthorized;
    private bool _codingActive;

    public UpdateSimulator(SgbmId[] source, SgbmId[] destination, SyntheticFirmwareArtifacts artifacts,
        UpdateFault fault = UpdateFault.None, FirmwareWireFault wireFault = FirmwareWireFault.None)
    {
        _source = source;
        _destination = destination;
        _fault = fault;
        _artifacts = artifacts;
        _wireFault = wireFault;
        _firmwareUds = new UdsClient(_connection, responseWindow: FirmwareResponseWindow);
        Profile = new MaintenanceProfile(Vin,
            [new(Dme, source, new(ModeDid)), new(Ekps, EkpsInventory, new(ModeDid))]);
        _uds = new UdsClient(_connection);
        var maintenance = new MaintenanceService(_uds, _connection, ConnectAsync);
        Coordinator = new AuthorizedUpdateCoordinator(_uds, this, new CodingRestore(_uds, this), maintenance,
            _ => Task.FromResult(Voltage is { } volts ? new VoltageReading(volts, DateTimeOffset.UtcNow, "simulated bench") : null),
            ConnectAsync);
        _listener.Start();
        _server = ServeAsync();
    }

    public MaintenanceProfile Profile { get; }
    public AuthorizedUpdateCoordinator Coordinator { get; }
    public List<string> Events { get; } = [];
    public List<ushort> CodingWrites { get; } = [];
    public decimal? Voltage { get; set; } = 13.6m;
    public Action? InterruptInstall { get; set; }
    public Action? BeforeReceipt { get; set; }
    /// <summary>When set, the DME reports this inventory (and SVK state) instead of its simulated one.</summary>
    public (SgbmId[] Entries, byte State)? SvkOverride { get; set; }

    public async Task ConnectAsync(CancellationToken token)
    {
        _connection.Close();
        await _connection.ConnectAsync("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, token);
    }

    public Task AuthorizeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.IsTrue(Events.Contains("post_reset_inventory"));
        Assert.IsFalse(_codingAuthorized);
        Events.Add("coding_authorization");
        _codingAuthorized = true;
        _session[Dme] = 0x41;
        return Task.CompletedTask;
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var vehicle = await _listener.AcceptTcpClientAsync(_stop.Token);
                Assert.AreEqual(IPAddress.Loopback, ((IPEndPoint)vehicle.Client.RemoteEndPoint!).Address);
                vehicle.NoDelay = true;
                int connection = Interlocked.Increment(ref _connections);
                using var stream = vehicle.GetStream();
                var header = new byte[8];
                try
                {
                    while (await stream.ReadAsync(header.AsMemory(0, 1), _stop.Token) != 0)
                    {
                        await stream.ReadExactlyAsync(header.AsMemory(1), _stop.Token);
                        var pdu = new byte[BinaryPrimitives.ReadUInt32BigEndian(header) - 2];
                        await stream.ReadExactlyAsync(pdu, _stop.Token);
                        byte ecu = header[7];
                        if (ecu == SyntheticFirmwareEcu.Address)
                        {
                            if (!await ReplyToFirmwareAsync(stream, header[6], pdu, connection, _stop.Token))
                                break;
                        }
                        else
                        {
                            byte[] reply = Respond(ecu, pdu, connection);
                            await stream.WriteAsync(new HsfzFrame(header[6], reply, ecu).ToByteArray(), _stop.Token);
                        }
                    }
                }
                catch (IOException) when (_wireFault is FirmwareWireFault.PendingWithoutFinal or FirmwareWireFault.AckWithoutFinal
                    or FirmwareWireFault.UnrelatedPending) { }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private byte[] Respond(byte ecu, byte[] pdu, int connection)
    {
        if (pdu is [0x22, var high, var low])
        {
            ushort did = (ushort)((high << 8) | low);
            return [0x62, high, low, .. Read(ecu, did, connection)];
        }
        if (pdu is [0x31, 1, 2, 3])
            return [0x71, 1, 2, 3];
        if (pdu is [0x31, 1, 2, 6, 0, var minutes, (byte)ProgrammingStatus.Initial])
            return [0x71, 1, 2, 6, 0, minutes, 1];
        if (pdu is [0x10, var requested])
        {
            Assert.IsTrue(SessionRules.Allows(_session[ecu], requested));
            _session[ecu] = requested;
            return [0x50, requested];
        }
        if (pdu is [0x31, 1, 0x0F, 0x0C, 0])
        {
            Assert.AreEqual((byte)3, _session[ecu]);
            Events.Add(ecu == Dme ? "dme_exit" : "ekps_exit");
            _lastExitConnection = connection;
            if ((ecu == Dme && _fault == UpdateFault.DmeCleanupRejected) || (ecu == Ekps && _fault == UpdateFault.EkpsCleanupRejected))
                return [0x7F, 0x31, 0x22];
            _mode[ecu] = 0;
            return [0x71, 1, 0x0F, 0x0C];
        }

        Assert.AreEqual(Dme, ecu);
        Assert.IsTrue(_codingAuthorized);
        if (pdu is [0x2E, var didHi, var didLo, ..])
        {
            ushort did = (ushort)((didHi << 8) | didLo);
            Assert.IsTrue(_coding.ContainsKey(did), $"Unexpected coding DID 0x{did:X4}.");
            if (did == 0x37FE)
                Assert.IsTrue(_codingActive);
            _coding[did] = pdu[3..];
            CodingWrites.Add(did);
            return [0x6E, didHi, didLo];
        }

        CollectionAssert.AreEqual(new byte[] { 0x31, 1, 0x0F, 1 }, pdu);
        Events.Add("coding_activation");
        _codingActive = _fault != UpdateFault.CodingRejected;
        return [0x71, 1, 0x0F, 1, _codingActive ? (byte)0 : (byte)1];
    }

    private byte[] Read(byte ecu, ushort did, int connection)
    {
        switch (did)
        {
            case 0xF190:
                return _installed && _fault == UpdateFault.DifferentVehicleAfterReset
                    ? "WBS00000000000002"u8.ToArray() : "WBS00000000000001"u8.ToArray();
            case 0xF186: return [_session[ecu]];
            case 0xF18B: return [0x26, 1, 1];
            case ModeDid:
                if (_mode[ecu] == 0 && Events.Contains(ecu == Dme ? "dme_exit" : "ekps_exit"))
                    _verifiedModeExits.Add(ecu);
                return [_mode[ecu]];
            case 0xF101:
                if (ecu == Ekps)
                    return Svk(EkpsInventory);
                if (SvkOverride is { } forced)
                    return Svk(forced.Entries, forced.State);
                if (_interruptedInBoot)
                    return Svk([_source[0], _source[1], default, default], 2);
                if (!_installed)
                    return Svk(_source);
                Assert.IsTrue(connection > _resetConnection, "Inventory was read on the pre-reset TCP connection.");
                if (!Events.Contains("post_reset_inventory"))
                    Events.Add("post_reset_inventory");
                bool afterCleanup = _mode[Dme] == 0 && _mode[Ekps] == 0 && _codingActive;
                if (afterCleanup)
                {
                    Assert.IsTrue(connection > _lastExitConnection, "Final verification did not reconnect after mode exit.");
                    Assert.IsTrue(_verifiedModeExits.SetEquals([Dme, Ekps]), "Final verification ran before both mode readbacks.");
                    Events.Add("final_inventory");
                }
                if (_fault == UpdateFault.WrongPostResetInventory || (afterCleanup && _fault == UpdateFault.FinalInventoryChanged))
                    return Svk([new(1, 0xDEAD, 1, 1, 1)]);
                return Svk(_codingActive ? _destination : _destination[..^1]);
            default: return _coding[did].ToArray();
        }
    }

    private static byte[] Svk(SgbmId[] entries, byte state = 1) =>
        [1, state, 0, (byte)entries.Length, .. new byte[13], .. entries.SelectMany(item => item.ToBytes())];

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _uds.Dispose();
        _firmwareUds.Dispose();
        _connection.Dispose();
        try { await _server; }
        finally
        {
            _listener.Stop();
            _firmwareEcu?.Dispose();
            _stop.Dispose();
        }
    }
}
