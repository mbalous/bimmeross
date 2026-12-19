using System.Security.Cryptography;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

public sealed partial class UpdateCoordinatorTests
{
    private sealed record Interrupted(DirectoryInfo Directory, UpdateRequest Request, byte[] Key, UpdateResult Result, Fixture Fixture,
        UpdateSimulator Simulator)
    {
        public RecoveryRequest Recovery(int attempts = 2, bool allowBootloader = false) => new(Request.VehicleReference, Fixture.Approval,
            Fixture.Packages, Simulator.Profile, Request.JournalPath, Request.BackupPath, attempts, allowBootloader);
    }

    private static async Task<Interrupted> StartAsync(UpdateSimulator simulator, Fixture fixture)
    {
        var directory = Directory.CreateTempSubdirectory("dme-recovery-");
        await simulator.ConnectAsync(default);
        var request = new UpdateRequest(Guid.NewGuid(), fixture.Approval, fixture.Packages, simulator.Profile, 10,
            Path.Combine(directory.FullName, "operation.json"), Path.Combine(directory.FullName, "coding.ncd"));
        byte[] key = RandomNumberGenerator.GetBytes(CodingBackup.KeySize);
        var result = await simulator.Coordinator.RunAsync(request, key);
        return new Interrupted(directory, request, key, result, fixture, simulator);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DropToBootIsRecoveredVerifiedCodedAndCleanedUp(bool fullSoftware)
    {
        var fixture = CreateFixture(fullSoftware);
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            Assert.AreEqual("recovery_required", start.Result.Status);
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(allowBootloader: fullSoftware), start.Key);

            Assert.IsNull(result.Failure);
            Assert.AreEqual(RecoveryState.AppInvalidBootAlive, result.Assessment.State);
            Assert.AreEqual("complete", result.Status);
            var journal = result.Operation!;
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.Firmware);
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.Coding);
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.DmeCleanup);
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.EkpsCleanup);
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.FinalVerification);
            Assert.AreEqual(OperationOutcome.Confirmed, journal.Evidence.Recovery);
            Assert.AreEqual(1, simulator.RecoverCalls);
            Assert.AreEqual(1, simulator.InstallCalls);
            Assert.IsTrue(simulator.CodingWrites.Count > 0);
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task BootloaderPackagesAreNotRewrittenWithoutExplicitPermission()
    {
        var fixture = CreateFixture(fullSoftware: true);
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            var before = OperationJournal.Read(start.Request.JournalPath);
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(), start.Key);

            Assert.AreEqual("blocked", result.Status);
            Assert.AreEqual("bootloader_rewrite_not_authorized", result.Plan.BlockedReason);
            Assert.AreEqual(0, simulator.RecoverCalls);
            Assert.AreEqual(before, OperationJournal.Read(start.Request.JournalPath));
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [DataTestMethod]
    [DataRow(false, "bootloader_unapproved_bench_recovery_required")]
    [DataRow(true, "unreachable_bench_recovery_required")]
    public async Task UnapprovedBootloaderOrUnrecognizedStateGetsNoWrites(bool unrecognizedState, string blocker)
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            simulator.SvkOverride = unrecognizedState
                ? ([], 9)
                : ([fixture.Source[0], new(6, 0xBAD, 1, 1, 1), default, default], 2);
            var events = simulator.Events.ToArray();
            var before = OperationJournal.Read(start.Request.JournalPath);
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(), start.Key);

            Assert.AreEqual("blocked", result.Status);
            Assert.AreEqual(blocker, result.Plan.BlockedReason);
            Assert.AreEqual(0, simulator.RecoverCalls);
            CollectionAssert.AreEqual(events, simulator.Events.ToArray());
            Assert.AreEqual(before, OperationJournal.Read(start.Request.JournalPath));
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task UnconfirmedVoltageBlocksRecoveryBeforeAnyWrite()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            simulator.Voltage = null;
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(), start.Key);
            Assert.AreEqual("measured_voltage_unconfirmed", result.Plan.BlockedReason);
            Assert.AreEqual(0, simulator.RecoverCalls);
            Assert.IsNull(OperationJournal.Read(start.Request.JournalPath).Evidence.Recovery);
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task AnotherDropIsReclassifiedAndRetriedWithinTheAttemptBound()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            simulator.FailRecoveries = 1;
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(attempts: 2), start.Key);
            Assert.IsNull(result.Failure);
            Assert.AreEqual(2, simulator.RecoverCalls);
            Assert.AreEqual(OperationOutcome.Confirmed, result.Operation!.Evidence.Recovery);
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task RecoveryStopsAtTheAttemptBoundWithoutRestoringCoding()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator(wireFault: FirmwareWireFault.DropToBootAfterSecondBlock);
        var start = await StartAsync(simulator, fixture);
        try
        {
            simulator.FailRecoveries = 2;
            var result = await simulator.Coordinator.RecoverAsync(start.Recovery(attempts: 2), start.Key);
            Assert.AreEqual("firmware_unconfirmed", result.Failure);
            Assert.AreEqual(2, simulator.RecoverCalls);
            Assert.AreEqual("recovery_required", result.Status);
            Assert.AreEqual(OperationOutcome.Failed, result.Operation!.Evidence.Recovery);
            Assert.AreEqual(OperationOutcome.Pending, result.Operation.Evidence.Coding);
            Assert.AreEqual(0, simulator.CodingWrites.Count);
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task CompletedOperationsAreNeverRecovered()
    {
        var fixture = CreateFixture();
        await using var simulator = fixture.CreateSimulator();
        var start = await StartAsync(simulator, fixture);
        try
        {
            Assert.AreEqual("complete", start.Result.Status);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => simulator.Coordinator.RecoverAsync(start.Recovery(), start.Key));
            Assert.AreEqual(0, simulator.RecoverCalls);
        }
        finally { start.Directory.Delete(recursive: true); }
    }

    [TestMethod]
    public void ClassifierAndPlannerPermitWritesOnlyWhereTheBootloaderIsApproved()
    {
        var fixture = CreateFixture();
        var (src, dst) = (fixture.Source, fixture.Destination);
        SgbmId[] boot = [src[0], src[1], default, default];
        var pending = new OperationEvidence(OperationOutcome.Failed, OperationOutcome.Pending, OperationOutcome.Failed,
            OperationOutcome.Failed);

        RecoveryAssessment Assess(byte state, SgbmId[] entries) =>
            RecoveryClassifier.Classify(new SoftwareVersionKey(state, entries), fixture.Approval);

        Assert.AreEqual(RecoveryState.Unreachable, RecoveryClassifier.Classify(null, fixture.Approval).State);
        Assert.AreEqual(RecoveryState.Unreachable, Assess(9, boot).State);
        Assert.AreEqual(RecoveryState.DestinationInstalled, Assess(1, dst).State);
        Assert.AreEqual(RecoveryState.DestinationInstalled, Assess(1, dst[..^1]).State);
        Assert.AreEqual(RecoveryState.SourceIntact, Assess(1, src).State);
        Assert.AreEqual(RecoveryState.AppInvalidBootAlive, Assess(2, boot).State);
        Assert.AreEqual(RecoveryState.PartialSegments, Assess(1, [src[0], src[1], src[2], new(8, 0x99, 1, 1, 1), src[4]]).State);
        Assert.AreEqual(RecoveryState.BootloaderReplaced, Assess(2, [src[0], new(6, 0xBAD, 1, 1, 1), default, default]).State);
        Assert.AreEqual(RecoveryState.BootloaderReplaced, Assess(2, [src[0], default, default, default]).State);

        foreach (var blocked in new[] { RecoveryState.Unreachable, RecoveryState.BootloaderReplaced, RecoveryState.SourceIntact })
            Assert.IsFalse(RecoveryPlanner.Plan(new(blocked, null, ""), pending).WritesPermitted, blocked.ToString());
        Assert.IsTrue(RecoveryPlanner.Plan(Assess(2, boot), pending).RequiresInstall);
        Assert.IsTrue(RecoveryPlanner.Plan(Assess(1, [src[0], src[1], src[2], new(8, 0x99, 1, 1, 1), src[4]]), pending).RequiresInstall);
        // Firmware at the destination but never verified is reinstalled; verified firmware only needs coding.
        Assert.IsTrue(RecoveryPlanner.Plan(Assess(1, dst), pending).RequiresInstall);
        var plan = RecoveryPlanner.Plan(Assess(1, dst), pending with { Firmware = OperationOutcome.Confirmed });
        Assert.IsFalse(plan.RequiresInstall);
        CollectionAssert.Contains(plan.Steps.ToArray(), RecoveryStep.RestoreCoding);
    }
}
