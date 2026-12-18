using System.Security.Cryptography;
using System.Text.Json;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.Uds;
using BmwCoder.DmeFlasher.Packages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class ProgrammingPreflightTests
{
    [TestMethod]
    public async Task SignedApprovalRequiresFreshVoltageAndExactPackageAndBackup()
    {
        var current = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var cafd = new SgbmId(5, 1, 0, 0, 1);
        var stock = new SgbmId(8, 4, 1, 1, 1);
        var fixture = PackageTests.Sample("swfl", (0x80180000, 0x7FC00), (0x801FFD00, 0x300));
        var package = fixture.Read();
        var candidate = package.Identity;
        SgbmId[] old = [new(1, 1, 1, 1, 1), new(6, 2, 1, 1, 1), new(8, 3, 1, 1, 1), stock, cafd];
        SgbmId[] next = [.. old.Take(3), candidate, cafd];
        using var signing = RSA.Create(2048);
        var manifest = CreateManifest(old, next, package);
        var signature = signing.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        var profile = ApprovedUpdateProfile.Load(manifest, signature, signing);
        byte[] altered = [.. manifest, 0x20];
        Assert.ThrowsException<CryptographicException>(() => ApprovedUpdateProfile.Load(altered, signature, signing));

        var vehicle = new DmeInventory(new("ok", current, new SoftwareVersionKey(1, old)),
            new("ok", current, new DiagnosticSession(3, "extended")), new("ok", current, "2026-01-01"));
        var readiness = new ReadinessReport(new("ok", current, []), new("ok", current, new ProgrammingPower(1, 10, "ok")),
            "unavailable", "incomplete");
        var voltage = new VoltageReading(13.5m, current, "isolated_fixture");

        string directory = Directory.CreateTempSubdirectory("dme-preflight-").FullName;
        try
        {
            string path = Path.Combine(directory, "backup");
            byte[] key = RandomNumberGenerator.GetBytes(CodingBackup.KeySize);
            await CodingBackup.CreateAsync(path, key, (ecu, did, _) => Task.FromResult(CodingBackupTests.Reading(ecu, did)));
            var backup = CodingBackup.VerifyForPreflight(path, key);
            const string vin = "WBS00000000000001";

            Assert.IsTrue(profile.Check(vehicle, [package], readiness, voltage, backup, vin, current, false).CanStart);
            Assert.IsTrue(profile.MatchesFinalInventory(new SoftwareVersionKey(1, next)));
            Assert.IsFalse(profile.MatchesFinalInventory(new SoftwareVersionKey(2, next)));
            CollectionAssert.Contains(profile.Check(vehicle, [package], readiness, null, backup, vin, current, false)
                .Blockers.ToArray(), "measured_voltage_unconfirmed");
            CollectionAssert.Contains(profile.Check(vehicle, [package], readiness, voltage with { ObservedAt = current.AddSeconds(-6) },
                backup, vin, current, false).Blockers.ToArray(), "measured_voltage_unconfirmed");
            fixture.Bin[0] = 1;
            CollectionAssert.Contains(profile.Check(vehicle, [fixture.Read()], readiness,
                voltage, backup, vin, current, false).Blockers.ToArray(), "package_not_approved");
            CollectionAssert.Contains(profile.Check(vehicle, [package], readiness, voltage, backup,
                "WBS00000000000002", current, false).Blockers.ToArray(), "coding_backup_unconfirmed");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task CodingRestoreUsesOnlySavedSignedBlocksAndRequiresActivation(bool activationAccepted)
    {
        const string vin = "WBS00000000000001";
        var cafd = new SgbmId(5, 1, 0, 0, 1);
        var package = PackageTests.Sample("swfl", (0x80180000, 0x7FC00), (0x801FFD00, 0x300)).Read();
        SgbmId[] old = [new(1, 1, 1, 1, 1), new(6, 2, 1, 1, 1), new(8, 3, 1, 1, 1), new(8, 4, 1, 1, 1), cafd];
        SgbmId[] next = [.. old.Take(3), package.Identity, cafd];
        using var signer = RSA.Create(2048);
        byte[] manifest = CreateManifest(old, next, package);
        var profile = ApprovedUpdateProfile.Load(manifest, signer.SignData(manifest, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pss), signer);
        string directory = Directory.CreateTempSubdirectory("dme-restore-").FullName;
        try
        {
            string backup = Path.Combine(directory, "backup");
            string journal = Path.Combine(directory, "operation.json");
            byte[] key = RandomNumberGenerator.GetBytes(CodingBackup.KeySize);
            await CodingBackup.CreateAsync(backup, key, (ecu, did, _) => Task.FromResult(CodingBackupTests.Reading(ecu, did)));
            var start = OperationJournal.Start(journal, Guid.NewGuid(), profile.ManifestSha256);
            var swe = new SweOutcome(package, package.Segments.Select(CompleteSegment).ToArray(), 0);
            var reset = DateTimeOffset.UtcNow;
            var evidence = new FirmwareEvidence(start.VehicleReference, [swe], 1, reset,
                new Observation<SoftwareVersionKey>("ok", reset, new SoftwareVersionKey(1, next[..^1])));
            var rejected = FirmwareAcceptance.Record(journal, start, profile, evidence with { Software = [swe with { MemoryVerificationResult = null }] });
            Assert.AreEqual(OperationOutcome.Failed, rejected.Evidence.Firmware);
            using (var untouched = new CodingEcu(vin, next, activationAccepted))
            {
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => new CodingRestore(untouched, untouched)
                    .RestoreAsync(profile, journal, backup, key));
                Assert.AreEqual(0, untouched.Writes.Count);
            }
            reset = DateTimeOffset.UtcNow;
            var confirmed = FirmwareAcceptance.Record(journal, rejected, profile, evidence with
            {
                ConfirmedReset = reset,
                FinalInventory = evidence.FinalInventory with { ObservedAt = reset }
            });
            Assert.AreEqual(OperationOutcome.Confirmed, confirmed.Evidence.Firmware);
            using var ecu = new CodingEcu(vin, next, activationAccepted);
            var restore = new CodingRestore(ecu, ecu);
            if (activationAccepted)
            {
                var result = await restore.RestoreAsync(profile, journal, backup, key);
                Assert.AreEqual(OperationOutcome.Confirmed, result.Evidence.Coding);
                Assert.AreEqual("recovery_required", result.Status, "Mode cleanup remains a separate obligation.");
            }
            else
            {
                await Assert.ThrowsExceptionAsync<FormatException>(() => restore.RestoreAsync(profile, journal, backup, key));
                Assert.AreEqual(OperationOutcome.Failed, OperationJournal.Read(journal).Evidence.Coding);
            }
            ushort[] expected = activationAccepted ? [0x3320, 0x3350, 0x3351, 0x37FE] : [0x3320, 0x3350, 0x3351];
            CollectionAssert.AreEqual(expected, ecu.Writes.Keys.ToArray());
            Assert.IsTrue(File.Exists(backup));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SegmentOutcome CompleteSegment(SweSegment segment)
    {
        int length = (int)segment.Target.Length;
        var audit = new TransferAudit(length, length + 2);
        audit.ObserveRequest(1, length);
        audit.ObserveAcceptance(1);
        audit.ObserveSuccessfulExit();
        return new SegmentOutcome(segment.Target, audit);
    }

    private static byte[] CreateManifest(SgbmId[] source, SgbmId[] destination, SweLayout package) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            scope = "calibration_only",
            source_inventory = source,
            destination_inventory = destination,
            packages = new[] { new PackageApproval(package.Role, package.XmlSha256, package.BinarySha256, package.Identity) },
            voltage = new VoltagePolicy("isolated_fixture", 13m, 14.5m, 5)
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });

    private sealed class CodingEcu(string vin, SgbmId[] inventory, bool activationAccepted) : IUdsClient, ICodingSessionAuthorization
    {
        public Dictionary<ushort, byte[]> Writes { get; } = new();
        private bool _authorized;
        private bool _activated;

        public Task AuthorizeAsync(CancellationToken cancellationToken)
        {
            _authorized = true;
            return Task.CompletedTask;
        }

        public Task<UdsResponse> SendRawAsync(byte target, byte[] pdu, CancellationToken cancellationToken = default)
        {
            Assert.AreEqual((byte)0x12, target);
            byte[] response;
            if (pdu.SequenceEqual(new byte[] { 0x31, 1, 2, 3 }))
                response = [0x71, 1, 2, 3];
            else
            {
                Assert.IsTrue(_authorized);
                if (pdu[0] == 0x2E)
                {
                    ushort did = (ushort)((pdu[1] << 8) | pdu[2]);
                    Assert.AreNotEqual(0x3300, did);
                    Writes.Add(did, pdu[3..]);
                    response = [0x6E, pdu[1], pdu[2]];
                }
                else
                {
                    CollectionAssert.AreEqual(new byte[] { 0x31, 1, 0x0F, 1 }, pdu);
                    _activated = activationAccepted;
                    response = [0x71, 1, 0x0F, 1, _activated ? (byte)0 : (byte)1];
                }
            }
            return Task.FromResult(UdsResponse.FromPdu(target, response));
        }

        public Task<byte[]> ReadDataByIdentifierAsync(byte target, ushort did, CancellationToken cancellationToken = default)
        {
            var svk = _activated ? inventory : inventory[..^1];
            byte[] response = did switch
            {
                0xF190 => System.Text.Encoding.ASCII.GetBytes(vin),
                0xF186 => _authorized ? [0x41] : [3],
                0xF101 => [1, 1, 0, (byte)svk.Length, .. new byte[13], .. svk.SelectMany(item => item.ToBytes())],
                _ => Writes[did].ToArray()
            };
            return Task.FromResult(response);
        }

        public void Dispose() { }
        public Task<UdsResponse> SendAsync(UdsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DiagnosticSessionControlAsync(byte target, byte sessionType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task WriteDataByIdentifierAsync(byte target, ushort did, byte[] data, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RoutineControlAsync(byte target, byte routineControlType, ushort routineId, byte[]? optionRecord = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task EcuResetAsync(byte target, byte resetType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TesterPresentAsync(byte target, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public void StartKeepAlive(byte target, TimeSpan? interval = null) => throw new NotSupportedException();
        public void StopKeepAlive() => throw new NotSupportedException();
    }

    [TestMethod]
    public void TransferAccountingRejectsDuplicatesIncompleteExitAndOversizeBlocksAcrossRollover()
    {
        var segment = new TransferAudit(2 * 256 + 1, 4);
        for (int ordinal = 1; ordinal <= 256; ordinal++)
        {
            byte counter = unchecked((byte)ordinal);
            segment.ObserveRequest(counter, 2);
            segment.ObserveAcceptance(counter);
        }
        Assert.ThrowsException<InvalidOperationException>(segment.ObserveSuccessfulExit);
        Assert.ThrowsException<InvalidOperationException>(() => segment.ObserveRequest(1, 2));
        segment.ObserveRequest(1, 1);
        Assert.ThrowsException<InvalidOperationException>(() => segment.ObserveAcceptance(0));
        Assert.AreEqual(512, segment.AcceptedBytes);
        segment.ObserveAcceptance(1);
        Assert.ThrowsException<InvalidOperationException>(() => segment.ObserveAcceptance(1));
        segment.ObserveSuccessfulExit();
        Assert.AreEqual(257, segment.AcceptedBlocks);
        Assert.AreEqual(513, segment.AcceptedBytes);
        Assert.IsTrue(segment.Complete);
    }

    [TestMethod]
    public void SessionRulesRequireDefaultBetweenProgrammingAndExtended()
    {
        Assert.IsFalse(SessionRules.Allows(0x02, 0x03));
        Assert.IsTrue(SessionRules.Allows(0x02, 0x01));
        Assert.IsTrue(SessionRules.Allows(0x01, 0x03));
        Assert.IsTrue(SessionRules.Allows(0x03, 0x02));
    }
}
