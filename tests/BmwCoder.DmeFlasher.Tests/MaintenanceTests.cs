using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.Transport;
using BmwCoder.Uds;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class MaintenanceTests
{
    private const string Vin = "WBS00000000000001";
    private static readonly byte[] VinBytes = "WBS00000000000001"u8.ToArray();
    private static readonly SgbmId[] Inventory = [new(1, 1, 1, 1, 1), new(6, 2, 1, 1, 1), new(8, 3, 1, 1, 1), new(8, 4, 1, 1, 1)];

    [DataTestMethod]
    [DataRow(MaintenanceAction.EnergyMode, 3, "31010F0C03", "71010F0C")]
    [DataRow(MaintenanceAction.OperatingMode, 1, "3101100301", "71011003")]
    [DataRow(MaintenanceAction.DtcLogging, 2, "8502", "C502")]
    [DataRow(MaintenanceAction.Communication, 1, "280101", "6801")]
    public async Task StateChangeRequiresAnIndependentReadback(MaintenanceAction action, int setting, string request, string reply)
    {
        foreach (bool withReadback in new[] { true, false })
        {
            byte state = 0;
            byte session = 1;
            var profile = Profile(readbacks: withReadback ? new(0x6001, 0x6001, 0x6001, 0x6001) : null);
            if (action == MaintenanceAction.OperatingMode && withReadback)
                profile = Profile(readbacks: new(0x6002, 0x6001));
            var response = await RunAsync(profile, new MaintenanceRequest(action, 0x12, (byte)setting), (_, hex) =>
            {
                if (hex == request)
                {
                    state = (byte)setting;
                    return Hex(reply);
                }
                if (hex == "1003")
                {
                    session = 3;
                    return Hex("5003003201F4");
                }
                return hex switch
                {
                    "22F186" => [0x62, 0xF1, 0x86, session],
                    "226001" => [0x62, 0x60, 1, state],
                    "226002" => [0x62, 0x60, 2, 3],
                    _ => Common(hex)
                };
            });
            Assert.AreEqual(withReadback ? "complete" : "recovery_required", response.Report.Status);
            Assert.AreEqual(withReadback ? "verified" : "accepted_readback_unavailable", response.Report.Results.Single().Outcome);
            Assert.AreEqual(1, response.Requests.Count(item => item == request));
        }
    }

    [TestMethod]
    public async Task FingerprintVerifiesAgainstSvkAndVinCanOnlyBeWrittenToTheSameVehicle()
    {
        byte[] fingerprint = [0x26, 0x01, 0x15, .. new byte[10]];
        string write = "2EF15A" + Convert.ToHexString(fingerprint);
        byte[] current = new byte[13];
        var response = await RunAsync(Profile(), new MaintenanceRequest(MaintenanceAction.Fingerprint, 0x12, Fingerprint: fingerprint),
            (_, hex) =>
            {
                if (hex == write)
                {
                    current = fingerprint;
                    return Hex("6EF15A");
                }
                return hex == "22F101" ? Svk(current) : Common(hex);
            });
        Assert.AreEqual("complete", response.Report.Status);
        Assert.IsFalse(response.Journal.Contains(Convert.ToHexString(fingerprint), StringComparison.Ordinal));

        string writeVin = "2EF190" + Convert.ToHexString(VinBytes);
        var vin = await RunAsync(Profile(), new MaintenanceRequest(MaintenanceAction.Vin, 0x12),
            (_, hex) => hex == writeVin ? Hex("6EF190") : Common(hex));
        Assert.AreEqual("complete", vin.Report.Status);
        Assert.IsFalse(vin.Journal.Contains(Vin, StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ResetRequiresANewConnectionAndFreshIdentity()
    {
        var result = await RunAsync(Profile(), new MaintenanceRequest(MaintenanceAction.HardReset, 0x12),
            (_, hex) => hex switch { "1101" => Hex("5101"), "22F186" => Hex("62F18601"), _ => Common(hex) });
        Assert.AreEqual("complete", result.Report.Status);
        Assert.AreEqual(2, result.Connections);
        CollectionAssert.AreEqual(new[] { "22F190", "22F190", "22F101", "22F186" }, result.Requests.TakeLast(4).ToArray());
    }

    [DataTestMethod]
    [DataRow(1, "complete", "verified")]
    [DataRow(3, "recovery_required", "unconfirmed")]
    public async Task EkpsResetRequiresReconnectAndFreshInventoryAndSession(int postResetSession, string expectedStatus, string expectedOutcome)
    {
        var profile = new MaintenanceProfile(Vin, [new(0x12, Inventory), new(0x17, Inventory)]);
        var result = await RunAsync(profile, new MaintenanceRequest(MaintenanceAction.HardReset, 0x17),
            (ecu, hex) => (ecu, hex) switch
            {
                (0x17, "1101") => Hex("5101"),
                (0x17, "22F186") => [0x62, 0xF1, 0x86, (byte)postResetSession],
                _ => Common(hex)
            });
        Assert.AreEqual(expectedStatus, result.Report.Status);
        Assert.AreEqual(0x17, result.Report.Results.Single().Ecu);
        Assert.AreEqual(expectedOutcome, result.Report.Results.Single().Outcome);
        Assert.AreEqual(2, result.Connections);
        CollectionAssert.AreEqual(new[] { "22F190", "22F190", "22F101", "22F101", "22F186" }, result.Requests.TakeLast(5).ToArray());
    }

    [DataTestMethod]
    [DataRow(MaintenanceAction.ClearFaults, "14FFFFFF", "54", "1902FF", "5902FF12345629", "5902FF")]
    [DataRow(MaintenanceAction.ClearSecondaryFaults, "31010F06", "71010F06", "222000", "62200012345629", "622000")]
    public async Task FunctionalClearingPreservesBeforeEvidenceAndReportsSilentModules(MaintenanceAction action,
        string request, string reply, string read, string before, string after)
    {
        bool cleared = false;
        var profile = new MaintenanceProfile(Vin, [new(0x12, Inventory), new(0x17, Inventory)]);
        var result = await RunAsync(profile, new MaintenanceRequest(action, 0xDF), (_, hex) =>
        {
            if (hex == request)
            {
                cleared = true;
                return Hex(reply);
            }
            return hex == read ? Hex(cleared ? after : before) : Common(hex);
        });

        Assert.AreEqual("recovery_required", result.Report.Status);
        Assert.AreEqual("verified", result.Report.Results.Single(item => item.Ecu == 0x12).Outcome);
        Assert.AreEqual("no_final_reply", result.Report.Results.Single(item => item.Ecu == 0x17).Outcome);
        Assert.AreEqual(2, result.Report.Before.Count);
        Assert.AreEqual("123456", result.Report.Before[0].Records.Single().Code);
        Assert.AreEqual(1, result.Requests.Count(item => item == request));
    }

    [TestMethod]
    public async Task FailedPreconditionsNeverSendMutatingRequests()
    {
        var result = await RunAsync(Profile(), new MaintenanceRequest(MaintenanceAction.EnergyMode, 0x12, 3),
            (_, hex) => hex == "31010203" ? Hex("7101020305") : Common(hex), expectBlock: true);
        CollectionAssert.AreEqual(new[] { "22F190", "22F190", "22F101", "31010203" }, result.Requests.ToArray());
        Assert.AreEqual(string.Empty, result.Journal);
    }

    [TestMethod]
    public async Task ModeExitReconcilesEkpsEvenWhenDmeRejectsItsRequest()
    {
        var profile = new MaintenanceProfile(Vin, [new(0x12, Inventory, new(0x6001)), new(0x17, Inventory, new(0x6001))]);
        var attempts = new List<byte>();
        var result = await ExchangeAsync((ecu, hex) =>
        {
            if (hex == "31010F0C00")
            {
                attempts.Add(ecu);
                return Hex(ecu == 0x12 ? "7F3122" : "71010F0C");
            }
            return hex switch
            {
                "22F186" => Hex("62F18603"),
                "226001" => Hex("62600100"),
                _ => Common(hex)
            };
        }, async (service, path, token) =>
        {
            var start = OperationJournal.Start(path, Guid.NewGuid(), new string('A', 64));
            var programmed = OperationJournal.RecordFirmware(path, start, OperationOutcome.Confirmed);
            _ = OperationJournal.RecordCoding(path, programmed, OperationOutcome.Confirmed);
            return await service.ReconcileFlashModesAsync(profile, path, start.VehicleReference, token);
        });
        CollectionAssert.AreEqual(new byte[] { 0x12, 0x17 }, attempts);
        Assert.AreEqual(OperationOutcome.Failed, result.Report.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, result.Report.Evidence.EkpsCleanup);
        Assert.AreEqual("recovery_required", result.Report.Status);
    }

    private static MaintenanceProfile Profile(MaintenanceReadbacks? readbacks = null) => new(Vin, [new(0x12, Inventory, readbacks)]);
    private static byte[] Hex(string value) => Convert.FromHexString(value);
    private static byte[] Svk(byte[] fingerprint) => [0x62, 0xF1, 1, 1, 1, 0, (byte)Inventory.Length,
        .. fingerprint, .. Inventory.SelectMany(id => id.ToBytes())];

    private static byte[] Common(string hex) => hex switch
    {
        "22F190" => [0x62, 0xF1, 0x90, .. VinBytes],
        "22F101" => Svk(new byte[13]),
        "31010203" => Hex("71010203"),
        _ => throw new AssertFailedException($"Unexpected request: {hex}.")
    };

    private static Task<(MaintenanceReport Report, List<string> Requests, string Journal, int Connections)> RunAsync(
        MaintenanceProfile profile, MaintenanceRequest request, Func<byte, string, byte[]> answer, bool expectBlock = false) =>
        ExchangeAsync<MaintenanceReport>(answer, async (service, path, token) =>
        {
            if (!expectBlock)
                return await service.RunAsync(profile, request, path, token);
            await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => service.RunAsync(profile, request, path, token));
            return null!;
        });

    private static async Task<(T Report, List<string> Requests, string Journal, int Connections)> ExchangeAsync<T>(
        Func<byte, string, byte[]> answer, Func<MaintenanceService, string, CancellationToken, Task<T>> client)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int connections = 0;
        var requests = new List<string>();
        var task = ListenAsync();
        var folder = Directory.CreateTempSubdirectory("dme-maintenance-");
        string path = Path.Combine(folder.FullName, "maintenance.json");
        using var transport = new HsfzConnection { Timeout = TimeSpan.FromMilliseconds(500) };
        using var uds = new UdsClient(transport);
        async Task ReconnectAsync(CancellationToken token)
        {
            transport.Close();
            await transport.ConnectAsync("127.0.0.1", port, token);
        }
        try
        {
            await ReconnectAsync(deadline.Token);
            var service = new MaintenanceService(uds, transport, ReconnectAsync);
            T report = await client(service, path, deadline.Token);
            transport.Close();
            deadline.Cancel();
            await task;
            return (report, requests, File.Exists(path) ? File.ReadAllText(path) : "", connections);
        }
        finally
        {
            deadline.Cancel();
            Directory.Delete(folder.FullName, recursive: true);
        }

        async Task ListenAsync()
        {
            try
            {
                while (true)
                {
                    using var socket = await listener.AcceptTcpClientAsync(deadline.Token);
                    connections++;
                    using var stream = socket.GetStream();
                    while (true)
                    {
                        byte[] header = new byte[8];
                        if (await stream.ReadAsync(header.AsMemory(0, 1), deadline.Token) == 0)
                            break;
                        await stream.ReadExactlyAsync(header.AsMemory(1), deadline.Token);
                        var data = new byte[BinaryPrimitives.ReadUInt32BigEndian(header) - 2];
                        await stream.ReadExactlyAsync(data, deadline.Token);
                        string hex = Convert.ToHexString(data);
                        requests.Add(hex);
                        byte ecu = header[7];
                        byte[] pdu = answer(ecu, hex);
                        await stream.WriteAsync(new HsfzFrame(0xF4, pdu, ecu == 0xDF ? (byte)0x12 : ecu).ToByteArray(), deadline.Token);
                    }
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        }
    }
}
