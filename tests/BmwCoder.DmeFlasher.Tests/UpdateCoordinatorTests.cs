using System.Security.Cryptography;
using System.Text.Json;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.DmeFlasher.Packages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class UpdateCoordinatorTests
{
    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task SignedUpdateCompletesOnlyAfterFirmwareCodingCleanupAndIndependentFinalReadback(bool fullSoftware)
    {
        var fixture = CreateFixture(fullSoftware);
        await using var simulator = fixture.CreateSimulator();
        var (result, journal) = await RunAsync(simulator, fixture, isolatedBench: fullSoftware);

        Assert.AreEqual("complete", result.Status);
        Assert.AreEqual(journal, result.Operation);
        Assert.AreEqual(OperationOutcome.Confirmed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.FinalVerification);
        Assert.IsNotNull(journal.CodingBackupSha256);
        Assert.AreEqual(1, simulator.InstallCalls);
        var wire = simulator.FirmwareEcu!;
        Assert.AreEqual(fixture.Packages.Length, wire.EraseRequests);
        Assert.AreEqual(fixture.Packages.Length, wire.VerifyRequests);
        Assert.AreEqual(1, wire.ResetRequests);
        var segments = fixture.Packages.SelectMany(item => item.Segments).ToArray();
        Assert.AreEqual(segments.Length, wire.DownloadRequests);
        Assert.AreEqual(segments.Length, wire.ExitRequests);
        Assert.AreEqual(segments.Sum(item => (long)item.Target.Length), wire.Blocks.Sum(item => (long)item.Length));
        Assert.IsTrue(wire.Blocks.Any(item => item.Counter == 0));
        foreach (var group in wire.Blocks.GroupBy(item => item.Slot))
        {
            var lengths = group.Select(block => block.Length).ToArray();
            int payloadLimit = SyntheticFirmwareEcu.MessageLimit - 2;
            int expectedLength = (int)segments[group.Key - 1].Target.Length;
            Assert.AreEqual(expectedLength, lengths.Sum());
            Assert.AreEqual((expectedLength + payloadLimit - 1) / payloadLimit, lengths.Length);
            CollectionAssert.AreEqual(Enumerable.Range(1, lengths.Length).Select(i => unchecked((byte)i)).ToArray(),
                group.Select(item => item.Counter).ToArray());
            Assert.IsTrue(lengths.Take(lengths.Length - 1).All(length => length == payloadLimit));
            Assert.IsTrue(lengths[^1] > 0 && lengths[^1] <= payloadLimit);
        }
        Assert.AreEqual(fixture.Packages.Sum(item => item.MappedBytes), simulator.InstalledSegments.Values.Sum(bytes => (long)bytes.Length));
        foreach (var segment in fixture.Packages.SelectMany(item => item.Segments))
            Assert.AreEqual(segment.Sha256, Convert.ToHexString(SHA256.HashData(simulator.InstalledSegments[segment.Target])));
        CollectionAssert.AreEqual(new ushort[] { 0x3320, 0x3350, 0x3351, 0x37FE }, simulator.CodingWrites.ToArray());
        CollectionAssert.AreEqual(new[] { "install", "post_reset_inventory", "coding_authorization", "coding_activation",
            "dme_exit", "ekps_exit", "final_inventory" }, simulator.Events.ToArray());
    }

    [TestMethod]
    public async Task CorrelatedPendingFramesAllowAnEraseToOutlastTheResponseWindow()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DelayedErase);
        var (result, _) = await RunAsync(simulator, fixture);

        Assert.AreEqual("complete", result.Status);
        Assert.AreEqual(6, simulator.PendingFrames);
        Assert.AreEqual(1, simulator.EraseFrames);
        Assert.IsTrue(simulator.InstallElapsed > UpdateSimulator.FirmwareResponseWindow);
    }

    [DataTestMethod]
    [DataRow(FirmwareWireFault.AckWithoutFinal)]
    [DataRow(FirmwareWireFault.UnrelatedPending)]
    [DataRow(FirmwareWireFault.PendingWithoutFinal)]
    public async Task AcknowledgmentsAndPendingTrafficCannotKeepAFailedEraseAliveIndefinitely(FirmwareWireFault wireFault)
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: wireFault);
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.IsTrue(simulator.FirmwareTimedOut);
        Assert.AreEqual(1, simulator.EraseFrames);
        Assert.AreEqual(0, simulator.FirmwareEcu!.DownloadRequests);
        Assert.AreEqual("firmware_unconfirmed", result.Failure);
        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(OperationOutcome.Pending, journal!.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        if (wireFault == FirmwareWireFault.PendingWithoutFinal)
        {
            Assert.IsTrue(simulator.PendingFrames > 6, "Correlated pending frames must extend the short response window.");
            Assert.IsTrue(simulator.InstallElapsed >= TimeSpan.FromSeconds(2));
            Assert.IsTrue(simulator.InstallElapsed < TimeSpan.FromSeconds(7));
        }
        else
        {
            Assert.IsTrue(simulator.InstallElapsed < TimeSpan.FromSeconds(2), "Only correlated pending may renew the response window.");
            if (wireFault == FirmwareWireFault.UnrelatedPending)
                Assert.IsTrue(simulator.PendingFrames > 0);
        }
    }

    [DataTestMethod]
    [DataRow(FirmwareWireFault.DropAfterSecondBlock, 2)]
    [DataRow(FirmwareWireFault.WrongBlockEcho, 1)]
    [DataRow(FirmwareWireFault.InvalidDownloadLimit, 0)]
    public async Task InterruptedOrInvalidTransferIsNotRetriedVerifiedOrActivated(FirmwareWireFault wireFault, int blocks)
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: wireFault);
        var (result, journal) = await RunAsync(simulator, fixture);

        var wire = simulator.FirmwareEcu!;
        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(1, simulator.EraseFrames);
        Assert.AreEqual(1, wire.DownloadRequests);
        Assert.AreEqual(blocks, wire.Blocks.Count);
        Assert.AreEqual(blocks * (SyntheticFirmwareEcu.MessageLimit - 2), wire.BufferedBytes);
        Assert.AreEqual(0, wire.ExitRequests);
        Assert.AreEqual(0, wire.VerifyRequests);
        Assert.AreEqual(0, wire.ResetRequests);
        Assert.AreEqual(0, simulator.InstalledSegments.Count);
        Assert.AreEqual(0, simulator.CodingWrites.Count);
        Assert.AreEqual(OperationOutcome.Confirmed, journal!.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
    }

    [TestMethod]
    public async Task LoopbackEcuRejectsAnInvalidArtifactSignatureBeforeDownload()
    {
        var fixture = CreateFixture();
        fixture.Artifacts.Signatures[fixture.Packages[0].BinarySha256][0] ^= 0x80;
        await using var simulator = fixture.CreateSimulator();
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("firmware_unconfirmed", result.Failure);
        Assert.AreEqual(1, simulator.EraseFrames);
        Assert.AreEqual(0, simulator.FirmwareEcu!.DownloadRequests);
        Assert.AreEqual(0, simulator.FirmwareEcu.ResetRequests);
        Assert.AreEqual(OperationOutcome.Failed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Pending, journal.Evidence.Coding);
    }

    [TestMethod]
    public async Task BootInventoryAfterInterruptionLeavesDmeUnresolvedAndStillAllowsEkpsModeExit()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(OperationOutcome.Failed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Pending, journal.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Failed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        CollectionAssert.AreEqual(new[] { "install", "ekps_exit" }, simulator.Events.ToArray());
        Assert.AreEqual(0, simulator.FirmwareEcu!.ResetRequests);
        Assert.AreEqual(1, simulator.EraseFrames);
    }

    [DataTestMethod]
    [DataRow(UpdateFault.IncompleteSegment)]
    [DataRow(UpdateFault.MemoryUnverified)]
    [DataRow(UpdateFault.DependencyRejected)]
    [DataRow(UpdateFault.WrongPostResetInventory)]
    [DataRow(UpdateFault.WrongReceipt)]
    [DataRow(UpdateFault.StaleResetReceipt)]
    public async Task UnverifiedFirmwareNeverStartsCodingAndStillAttemptsBothModeExits(UpdateFault fault)
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(fault);
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(OperationOutcome.Failed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Pending, journal.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        Assert.AreEqual(fault == UpdateFault.WrongPostResetInventory ? OperationOutcome.Failed : OperationOutcome.Confirmed,
            journal.Evidence.DmeCleanup);
        bool verificationFailed = fault is UpdateFault.IncompleteSegment or UpdateFault.MemoryUnverified or UpdateFault.DependencyRejected;
        Assert.AreEqual(verificationFailed ? 0 : 1, simulator.FirmwareEcu!.ResetRequests);
        Assert.AreEqual(0, simulator.CodingWrites.Count);
        Assert.IsFalse(simulator.Events.Contains("coding_authorization"));
    }

    [DataTestMethod]
    [DataRow(UpdateFault.CodingRejected, "coding_unconfirmed")]
    [DataRow(UpdateFault.DmeCleanupRejected, "cleanup_unconfirmed")]
    [DataRow(UpdateFault.EkpsCleanupRejected, "cleanup_unconfirmed")]
    [DataRow(UpdateFault.FinalInventoryChanged, "final_inventory_mismatch")]
    public async Task LateFailuresPreserveConfirmedStagesAndNeverReportCompletion(UpdateFault fault, string failure)
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(fault);
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(failure, result.Failure);
        Assert.AreEqual(OperationOutcome.Confirmed, journal!.Evidence.Firmware);
        Assert.AreEqual(fault == UpdateFault.CodingRejected ? OperationOutcome.Failed : OperationOutcome.Confirmed,
            journal.Evidence.Coding);
        Assert.AreEqual(fault == UpdateFault.DmeCleanupRejected ? OperationOutcome.Failed : OperationOutcome.Confirmed,
            journal.Evidence.DmeCleanup);
        Assert.AreEqual(fault == UpdateFault.EkpsCleanupRejected ? OperationOutcome.Failed : OperationOutcome.Confirmed,
            journal.Evidence.EkpsCleanup);
        Assert.AreEqual(fault == UpdateFault.FinalInventoryChanged ? OperationOutcome.Failed : OperationOutcome.Pending,
            journal.Evidence.FinalVerification);
        if (fault == UpdateFault.CodingRejected)
            Assert.IsFalse(simulator.CodingWrites.Contains((ushort)0x37FE));
    }

    [TestMethod]
    public async Task CancellationDuringInstallDoesNotCancelModeCleanupOrReplayInstall()
    {
        var fixture = CreateFixture();
        using var cancel = new CancellationTokenSource();
        await using var simulator = fixture.CreateSimulator();
        simulator.InterruptInstall = cancel.Cancel;
        var (result, journal) = await RunAsync(simulator, fixture, token: cancel.Token);

        Assert.AreEqual("firmware_interrupted", result.Failure);
        Assert.AreEqual("recovery_required", result.Status);
        Assert.AreEqual(OperationOutcome.Failed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Pending, journal.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        Assert.AreEqual(1, simulator.InstallCalls);
    }

    [TestMethod]
    public async Task ASecondValidSameVehicleBackupCannotReplaceTheApprovedSnapshot()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator();
        var (result, journal) = await RunAsync(simulator, fixture, replaceBackup: true);

        Assert.AreEqual("coding_unconfirmed", result.Failure);
        Assert.AreEqual(OperationOutcome.Confirmed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Failed, journal.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
        Assert.IsFalse(simulator.Events.Contains("coding_authorization"));
        Assert.AreEqual(0, simulator.CodingWrites.Count);
    }

    [TestMethod]
    public async Task ChangedArtifactBytesCannotBeInstalledUnderTheApprovedLayout()
    {
        var fixture = CreateFixture();
        fixture.Artifacts.Images[fixture.Packages[0].BinarySha256][0] ^= 0x01;
        await using var simulator = fixture.CreateSimulator();
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("firmware_unconfirmed", result.Failure);
        Assert.AreEqual(OperationOutcome.Failed, journal!.Evidence.Firmware);
        Assert.AreEqual(OperationOutcome.Pending, journal.Evidence.Coding);
        Assert.AreEqual(0, simulator.EraseFrames);
        Assert.AreEqual(0, simulator.InstalledSegments.Count);
        Assert.AreEqual(0, simulator.CodingWrites.Count);
    }

    [TestMethod]
    public async Task ReconnectingToAnotherVehicleLeavesBothModeObligationsUnresolvedWithoutSendingWrites()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(UpdateFault.DifferentVehicleAfterReset);
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("firmware_unconfirmed", result.Failure);
        Assert.AreEqual(OperationOutcome.Pending, journal!.Evidence.Coding);
        Assert.AreEqual(OperationOutcome.Failed, journal.Evidence.DmeCleanup);
        Assert.AreEqual(OperationOutcome.Failed, journal.Evidence.EkpsCleanup);
        CollectionAssert.AreEqual(new[] { "install" }, simulator.Events.ToArray());
    }

    [DataTestMethod]
    [DataRow(false, "measured_voltage_unconfirmed")]
    [DataRow(true, "bootloader_requires_isolated_bench")]
    public async Task BlockedPreflightNeverCallsInstallerOrChangesModes(bool fullSoftware, string blocker)
    {
        var fixture = CreateFixture(fullSoftware);
        await using var simulator = fixture.CreateSimulator();
        simulator.Voltage = null;
        var (result, journal) = await RunAsync(simulator, fixture);

        Assert.AreEqual("blocked", result.Status);
        CollectionAssert.Contains(result.Preflight.Blockers.ToArray(), blocker);
        Assert.IsNull(journal);
        Assert.AreEqual(0, simulator.InstallCalls);
        CollectionAssert.AreEqual(Array.Empty<string>(), simulator.Events.ToArray());
    }

    private static async Task<(UpdateResult Result, OperationReport? Journal)> RunAsync(UpdateSimulator simulator, Fixture fixture,
        bool isolatedBench = false, bool replaceBackup = false, CancellationToken token = default)
    {
        var directory = Directory.CreateTempSubdirectory("dme-coordinator-");
        try
        {
            await simulator.ConnectAsync(token);
            string journal = Path.Combine(directory.FullName, "operation.json");
            string backup = Path.Combine(directory.FullName, "coding.ncd");
            var request = new UpdateRequest(Guid.NewGuid(), fixture.Approval, fixture.Packages, simulator.Profile,
                10, isolatedBench, journal, backup);
            byte[] key = RandomNumberGenerator.GetBytes(CodingBackup.KeySize);
            if (replaceBackup)
            {
                string alternate = Path.Combine(directory.FullName, "alternate.ncd");
                await CodingBackup.CreateAsync(alternate, key, (ecu, did, _) => Task.FromResult(CodingBackupTests.Reading(ecu, did)), token);
                simulator.BeforeReceipt = () => File.Move(alternate, backup, overwrite: true);
            }
            var result = await simulator.Coordinator.RunAsync(request, key, token);
            var saved = File.Exists(journal) ? OperationJournal.Read(journal) : null;
            if (saved != null)
            {
                string authenticatedDigest = CodingBackup.Verify(backup, key).Sha256;
                if (replaceBackup)
                    Assert.AreNotEqual(authenticatedDigest, saved.CodingBackupSha256);
                else
                    Assert.AreEqual(authenticatedDigest, saved.CodingBackupSha256);
                await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => simulator.Coordinator.RunAsync(request, key));
            }
            return (result, saved);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Fixture CreateFixture(bool fullSoftware = false)
    {
        SgbmId[] source = [new(1, 1, 1, 1, 1), new(6, 2, 1, 1, 1), new(8, 3, 1, 1, 1), new(8, 4, 1, 1, 1), new(5, 1, 0, 0, 1)];
        var dstSample = PackageTests.Sample("swfl", (0x80180000, 0x7FC00), (0x801FFD00, 0x300));
        var dst = dstSample.Read();
        var images = new Dictionary<string, byte[]> { [dst.BinarySha256] = dstSample.Bin };
        SweLayout[] packages = [dst];
        SgbmId[] destination = [.. source.Take(3), dst.Identity, source[^1]];
        if (fullSoftware)
        {
            var btldSample = PackageTests.Sample("btld", (0x80000000, 0xFC00), (0x8000FD00, 0x300));
            var btld = btldSample.Read();
            var pstSample = PackageTests.Sample("swfl", (0x80020000, 0x15FC00), (0x8017FD00, 0x300),
                (0x80220000, 0x1DFC00), (0x803FFD00, 0x300));
            pstSample.Bin[pstSample.Bin.Length - 0x300 + 4] = 9;
            var pst = (pstSample with { Xml = pstSample.Xml.Replace("00000001", "00000009", StringComparison.Ordinal) }).Read();
            images.Add(btld.BinarySha256, btldSample.Bin);
            images.Add(pst.BinarySha256, pstSample.Bin);
            packages = [btld, pst, dst];
            destination = [source[0], btld.Identity, pst.Identity, dst.Identity, source[^1]];
        }
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            scope = fullSoftware ? "full_software" : "calibration_only",
            source_inventory = source,
            destination_inventory = destination,
            packages = packages.Select(item => new PackageApproval(item.Role, item.XmlSha256, item.BinarySha256, item.Identity)),
            voltage = new VoltagePolicy("simulated bench", 13m, 14.5m, 15)
        }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower });
        using var authority = RSA.Create(2048);
        var signature = authority.SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        var signatures = images.ToDictionary(image => image.Key,
            image => authority.SignData(image.Value, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        var artifacts = new SyntheticFirmwareArtifacts(images, authority.ExportParameters(false), signatures);
        return new Fixture(ApprovedUpdateProfile.Load(manifest, signature, authority), packages, source, destination, artifacts);
    }

    private sealed record Fixture(ApprovedUpdateProfile Approval, SweLayout[] Packages, SgbmId[] Source,
        SgbmId[] Destination, SyntheticFirmwareArtifacts Artifacts)
    {
        public UpdateSimulator CreateSimulator(UpdateFault fault = UpdateFault.None, FirmwareWireFault wireFault = FirmwareWireFault.None) =>
            new(Source, Destination, Artifacts, fault, wireFault);
    }
}
