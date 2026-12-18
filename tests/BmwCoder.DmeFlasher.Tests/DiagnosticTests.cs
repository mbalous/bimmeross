using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BmwCoder.Core;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.Transport;
using BmwCoder.Uds;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class DiagnosticTests
{
    [TestMethod]
    public async Task InventoryReadsOnlyRequestedDidsAndPreservesEmptyBootSlotsAndPartialResults()
    {
        byte[] svk = [1, 2, 0, 3, .. new byte[13], 6, 0, 0, 0, 1, 1, 2, 3, .. new byte[16]];
        var inventory = await ExchangeAsync(true, (diagnostics, token) => diagnostics.ReadInventoryAsync(token),
            ([0x22, 0xF1, 0x01], [0x62, 0xF1, 0x01, .. svk]),
            ([0x22, 0xF1, 0x86], [0x62, 0xF1, 0x86, 2]),
            ([0x22, 0xF1, 0x8B], [0x62, 0xF1, 0x8B, 0x14, 0x02, 0x31]));

        Assert.AreEqual((byte)2, inventory.Svk.Value!.State);
        Assert.AreEqual(3, inventory.Svk.Value.Entries.Count);
        Assert.AreEqual(2, inventory.Svk.Value.Entries.Count(entry => entry.IsEmpty));
        Assert.AreEqual("Programming (0x02)", inventory.Session.Value!.Name);
        Assert.AreEqual("unknown_layout", inventory.ManufacturingDate.Status);
        Assert.IsFalse(inventory.Complete);
    }

    [TestMethod]
    public async Task DevelopmentInfoCorrelatesExactEntriesAndChecksLength()
    {
        byte[] first = [8, 0, 0, 0, 1, 1, 2, 3];
        byte[] second = [8, 0, 0, 0, 1, 1, 2, 4];
        byte[] svk = [1, 1, 0, 3, .. new byte[13], .. first, .. second, .. new byte[8]];
        var report = await ExchangeAsync((diagnostics, token) => diagnostics.ReadDevelopmentInfoAsync(token),
            ([0x22, 0xF1, 0x01], [0x62, 0xF1, 0x01, .. svk]),
            ([0x31, 1, 2, 5, .. first], [0x71, 1, 2, 5, 2, (byte)'O', (byte)'K']),
            ([0x31, 1, 2, 5, .. second], [0x71, 1, 2, 5, 3, 0]));

        Assert.AreEqual(2, report.Results.Count);
        Assert.AreEqual("OK", report.Results[0].Result.Value!.Text);
        Assert.AreEqual((byte)4, report.Results[1].Component.Patch);
        Assert.AreEqual("unknown_layout", report.Results[1].Result.Status);
        Assert.IsFalse(report.Complete);
    }

    [DataTestMethod]
    [DataRow(0, "charger_required", "blocked")]
    [DataRow(1, "ok", "incomplete")]
    [DataRow(2, "terminate", "blocked")]
    [DataRow(255, "unknown", "incomplete")]
    public async Task PowerApprovalNeverSubstitutesForMeasuredVoltage(int code, string approval, string result)
    {
        var report = await ExchangeAsync((diagnostics, token) => diagnostics.ReadReadinessAsync(10, ProgrammingStatus.Initial, token),
            ([0x31, 1, 2, 3], [0x71, 1, 2, 3]),
            ([0x31, 1, 2, 6, 0, 10, 2], [0x71, 1, 2, 6, 0, 10, (byte)code]));

        Assert.AreEqual(result, report.Status);
        Assert.AreEqual(approval, report.Power.Value!.Assessment);
        Assert.AreEqual("unavailable", report.MeasuredVoltage);
    }

    [TestMethod]
    public async Task BlockersArePreservedWhenPowerResponseHasWrongRoutineId()
    {
        var report = await ExchangeAsync((diagnostics, token) => diagnostics.ReadReadinessAsync(10, ProgrammingStatus.Initial, token),
            ([0x31, 1, 2, 3], [0x71, 1, 2, 3, 1, 5, 9, 0xFF]),
            ([0x31, 1, 2, 6, 0, 10, 2], [0x71, 1, 2, 7, 0, 10, 1]));
        CollectionAssert.AreEqual(new byte[] { 1, 5, 9, 0xFF }, report.Preconditions.Value!.Select(b => b.Code).ToArray());
        Assert.AreEqual("unknown_layout", report.Power.Status);
        Assert.AreEqual("blocked", report.Status);
    }

    [DataTestMethod]
    [DataRow(new byte[] { 0x71, 0x01, 0x10, 0x01, 0x00 }, "ok", "00", null)]
    [DataRow(new byte[] { 0x7F, 0x31, 0x22 }, "nrc", null, "0x22")]
    [DataRow(new byte[] { 0x71, 0x01, 0x10, 0x02, 0x00 }, "unknown_layout", null, null)]
    public async Task FemWakeTargetsFemAndValidatesResponse(byte[] response, string expectedStatus, string? expectedValue, string? expectedNrc)
    {
        var result = await ExchangeAsync(false, (diagnostics, token) => diagnostics.WakeFemAsync(token),
            target: 0x40,
            ([0x31, 0x01, 0x10, 0x01, 0x0A, 0x0A, 0x43], response));
        Assert.AreEqual(expectedStatus, result.Status);
        Assert.AreEqual(expectedValue, result.Value);
        Assert.AreEqual(expectedNrc, result.Nrc);
    }

    private static Task<T> ExchangeAsync<T>(Func<DmeDiagnostics, CancellationToken, Task<T>> client,
        params (byte[] Request, byte[] Response)[] exchanges) => ExchangeAsync(false, client, 0x12, exchanges);

    private static Task<T> ExchangeAsync<T>(bool testDiscovery, Func<DmeDiagnostics, CancellationToken, Task<T>> client,
        params (byte[] Request, byte[] Response)[] exchanges) => ExchangeAsync(testDiscovery, client, 0x12, exchanges);

    private static async Task<T> ExchangeAsync<T>(bool testDiscovery, Func<DmeDiagnostics, CancellationToken, Task<T>> client,
        byte target, params (byte[] Request, byte[] Response)[] exchanges)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task server = ServeAsync(listener, target, exchanges, deadline.Token);
        var address = testDiscovery ? await DiscoverAsync(deadline.Token) : IPAddress.Loopback;
        var connection = new HsfzConnection { Timeout = TimeSpan.FromSeconds(2) };
        var uds = new UdsClient(connection, responseWindow: TimeSpan.FromSeconds(1));
        using var session = new CodingSession(connection, uds);
        await session.ConnectAsync(address.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port, deadline.Token);
        var result = await client(new DmeDiagnostics(session.ReadDiagnosticDidAsync, uds), deadline.Token);
        connection.Close();
        await server;
        return result;
    }

    private static async Task<IPAddress> DiscoverAsync(CancellationToken token)
    {
        using var identification = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpTask = IdentifyAsync(identification, token);
        var gateway = new EnetDiscovery(((IPEndPoint)identification.Client.LocalEndPoint!).Port);
        var discovered = await gateway.DiscoverAsync(IPAddress.Loopback, IPAddress.Loopback, TimeSpan.FromSeconds(2), token);
        await udpTask;
        Assert.AreEqual(1, discovered.Gateways.Length, string.Join("; ", discovered.Warnings));
        Assert.AreEqual(IPAddress.Loopback, discovered.Gateways[0].Address);
        return discovered.Gateways[0].Address;
    }

    private static async Task IdentifyAsync(UdpClient gateway, CancellationToken token)
    {
        var query = await gateway.ReceiveAsync(token);
        CollectionAssert.AreEqual(new byte[] { 0, 0, 0, 0, 0, 0x11 }, query.Buffer);
        byte[] response = [0, 0, 0, 4, 0, 0x11, .. "MOCK"u8];
        await gateway.SendAsync(response, query.RemoteEndPoint, token);
    }

    private static async Task ServeAsync(TcpListener listener, byte expectedTarget, (byte[] Request, byte[] Response)[] exchanges, CancellationToken token)
    {
        using var vehicle = await listener.AcceptTcpClientAsync(token);
        using var stream = vehicle.GetStream();
        foreach (var (request, response) in exchanges)
        {
            var header = new byte[8];
            await stream.ReadExactlyAsync(header, token);
            Assert.AreEqual((uint)(request.Length + 2), BinaryPrimitives.ReadUInt32BigEndian(header));
            Assert.AreEqual(expectedTarget, header[7]);
            var pdu = new byte[request.Length];
            await stream.ReadExactlyAsync(pdu, token);
            CollectionAssert.AreEqual(request, pdu);

            var ack = new HsfzFrame(0xF4, [], expectedTarget, HsfzFrame.ControlAcknowledgeTransfer).ToByteArray();
            var pending = new HsfzFrame(0xF4, [0x7F, request[0], 0x78], expectedTarget).ToByteArray();
            var final = new HsfzFrame(0xF4, response, expectedTarget).ToByteArray();
            byte[] frames = [.. ack, .. pending, .. final];
            await stream.WriteAsync(frames.AsMemory(0, 3), token);
            await stream.WriteAsync(frames.AsMemory(3), token);
        }
        Assert.AreEqual(0, await stream.ReadAsync(new byte[1], token));
    }
}
