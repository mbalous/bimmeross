using BmwCoder.DmeFlasher.Operations;
using BmwCoder.Uds;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class SecurityAccessTests
{
    [DataTestMethod]
    [DataRow(SecurityAccessLevel.Programming, (byte)0x11, (byte)0x12)]
    [DataRow(SecurityAccessLevel.Coding, (byte)0x01, (byte)0x02)]
    public async Task UnlockPerformsSeedAndKeyExchangeForSupportedLevels(SecurityAccessLevel level, byte seedSub, byte keySub)
    {
        byte[] syntheticSeed = [0xDE, 0xAD, 0xBE, 0xEF];
        byte[] syntheticKey = [0x01, 0x02, 0x03, 0x04];
        var seen = new List<byte[]>();

        var client = new SecurityAccessClient(new FakeUds((ecu, pdu) =>
        {
            Assert.AreEqual((byte)0x12, ecu);
            seen.Add(pdu);
            if (pdu[1] == seedSub)
                return UdsResponse.FromPdu(ecu, [0x67, seedSub, .. syntheticSeed]);
            CollectionAssert.AreEqual((byte[])[0x27, keySub, .. syntheticKey], pdu);
            return UdsResponse.FromPdu(ecu, [0x67, keySub]);
        }), new FixedKeyProvider(syntheticKey));

        await client.UnlockAsync(level);
        Assert.AreEqual(2, seen.Count);
        CollectionAssert.AreEqual(new byte[] { 0x27, seedSub }, seen[0]);
    }

    [TestMethod]
    public async Task UnlockRejectsEmptySeedAndNegativeKeyResponse()
    {
        var emptySeedClient = new SecurityAccessClient(
            new FakeUds((ecu, _) => UdsResponse.FromPdu(ecu, [0x67, 0x11])),
            new FixedKeyProvider([0x01]));
        await Assert.ThrowsExceptionAsync<FormatException>(() => emptySeedClient.UnlockAsync(SecurityAccessLevel.Programming));

        var rejectedKeyClient = new SecurityAccessClient(
            new FakeUds((ecu, pdu) => pdu[1] == 0x11
                ? UdsResponse.FromPdu(ecu, [0x67, 0x11, 0xAA, 0xBB])
                : UdsResponse.FromPdu(ecu, [0x7F, 0x27, (byte)Nrc.InvalidKey])),
            new FixedKeyProvider([0x01, 0x02]));
        var ex = await Assert.ThrowsExceptionAsync<UdsNegativeResponseException>(
            () => rejectedKeyClient.UnlockAsync(SecurityAccessLevel.Programming));
        Assert.AreEqual(Nrc.InvalidKey, ex.Nrc);
    }

    [TestMethod]
    public async Task StubAuthorizersThrowNotSupported()
    {
        await Assert.ThrowsExceptionAsync<NotSupportedException>(
            () => new UnimplementedSecurityAccessKeyProvider().ComputeKeyAsync(SecurityAccessLevel.Programming, new byte[] { 1 }, default));
        await Assert.ThrowsExceptionAsync<NotSupportedException>(
            () => new StubProgrammingSessionAuthorization().AuthorizeAsync(default));
        await Assert.ThrowsExceptionAsync<NotSupportedException>(
            () => new StubCodingSessionAuthorization().AuthorizeAsync(default));
    }

    private sealed class FixedKeyProvider(byte[] key) : ISecurityAccessKeyProvider
    {
        public Task<byte[]> ComputeKeyAsync(SecurityAccessLevel level, ReadOnlyMemory<byte> seed,
            CancellationToken cancellationToken) => Task.FromResult(key.ToArray());
    }

    private sealed class FakeUds(Func<byte, byte[], UdsResponse> handler) : IUdsClient
    {
        public Task<UdsResponse> SendRawAsync(byte targetAddress, byte[] requestPdu,
            CancellationToken cancellationToken = default) => Task.FromResult(handler(targetAddress, requestPdu));
        public Task<UdsResponse> SendAsync(UdsRequest request,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DiagnosticSessionControlAsync(byte targetAddress, byte sessionType,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> ReadDataByIdentifierAsync(byte targetAddress, ushort did,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteDataByIdentifierAsync(byte targetAddress, ushort did, byte[] data,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RoutineControlAsync(byte targetAddress, byte subFunction, ushort routineId,
            byte[]? optionRecord = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EcuResetAsync(byte targetAddress, byte resetType,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TesterPresentAsync(byte targetAddress,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void StartKeepAlive(byte targetAddress, TimeSpan? interval = null) => throw new NotSupportedException();
        public void StopKeepAlive() => throw new NotSupportedException();
        public void Dispose() { }
    }
}
