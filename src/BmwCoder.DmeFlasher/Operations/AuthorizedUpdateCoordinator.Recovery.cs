using System.Security.Cryptography;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Packages;

namespace BmwCoder.DmeFlasher.Operations;

/// <param name="MaxAttempts">Bounded install attempts. Each attempt reconnects and re-classifies the DME first.</param>
/// <param name="AllowBootloaderRewrite">
/// Required before a recovery may re-write a bootloader package. A working bootloader is the only thing that makes
/// the ECU recoverable over the diagnostic link, so rewriting it must be an explicit decision.
/// </param>
public sealed record RecoveryRequest(Guid VehicleReference, ApprovedUpdateProfile Approval, IReadOnlyList<SweLayout> Packages,
    MaintenanceProfile Target, string JournalPath, string BackupPath, int MaxAttempts = 2, bool AllowBootloaderRewrite = false);

/// <summary>Approval, observed ECU state and the permitted plan, passed to a separately authorized installer.</summary>
public sealed class AuthorizedRecovery
{
    internal AuthorizedRecovery(OperationReport operation, IReadOnlyList<SweLayout> packages, RecoveryAssessment assessment,
        RecoveryPlan plan, int attempt)
    {
        Operation = operation;
        Packages = packages;
        Assessment = assessment;
        Plan = plan;
        Attempt = attempt;
    }

    public OperationReport Operation { get; }
    public IReadOnlyList<SweLayout> Packages { get; }
    public RecoveryAssessment Assessment { get; }
    public RecoveryPlan Plan { get; }
    public int Attempt { get; }
}

public sealed record RecoveryResult(RecoveryAssessment Assessment, RecoveryPlan Plan, OperationReport? Operation, string? Failure)
{
    public string Status => Operation?.Status ?? "blocked";
}

public sealed partial class AuthorizedUpdateCoordinator
{
    /// <summary>
    /// Recovers an operation the journal still lists as unresolved. Classifies the DME read-only first and writes only
    /// in states the planner permits; unreachable or unapproved-bootloader ECUs get no writes at all.
    /// </summary>
    public async Task<RecoveryResult> RecoverAsync(RecoveryRequest request, ReadOnlyMemory<byte> backupKey,
        CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("The update connection is already in use.");
        var key = backupKey.ToArray();
        try
        {
            return await RecoverOwnedAsync(request, key, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<RecoveryResult> RecoverOwnedAsync(RecoveryRequest request, byte[] backupKey, CancellationToken token)
    {
        if (request.VehicleReference == Guid.Empty || request.MaxAttempts is < 1 or > 5 || backupKey.Length != CodingBackup.KeySize)
            throw new ArgumentException("Supply a vehicle reference, 1-5 attempts, and a valid backup key.");
        string path = Path.GetFullPath(request.JournalPath);
        string backupPath = Path.GetFullPath(request.BackupPath);
        if (string.Equals(path, backupPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The journal and backup require distinct paths.");
        using var lease = new FileStream(path + ".update.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (!File.Exists(path) || !File.Exists(backupPath))
            throw new InvalidOperationException("Recovery requires the journal and coding backup of the interrupted operation.");

        var operation = OperationJournal.Read(path);
        if (operation.VehicleReference != request.VehicleReference || operation.PackageSha256 != request.Approval.ManifestSha256 ||
            operation.CodingBackupSha256 == null)
            throw new InvalidOperationException("The journal does not belong to this vehicle and signed profile.");
        if (!operation.Evidence.RequiresRecovery)
            throw new InvalidOperationException("A completed operation is never replayed.");

        var packages = Array.AsReadOnly(request.Packages.ToArray());
        if (!request.Approval.MatchesApprovedPackages(packages))
            return Refused("package_not_approved");
        var target = request.Target with { Targets = Array.AsReadOnly(request.Target.Targets.Select(item => item with
        {
            Inventory = Array.AsReadOnly(item.Inventory.ToArray())
        }).ToArray()) };
        if (target.Targets.SingleOrDefault(item => item.Address == Dme)?.Readbacks?.EnergyMode == null ||
            target.Targets.SingleOrDefault(item => item.Address == MaintenanceService.Ekps)?.Readbacks?.EnergyMode == null)
            return Refused("module_readbacks_missing");

        RecoveryAssessment assessment;
        RecoveryPlan plan;
        try
        {
            await reconnect(token).ConfigureAwait(false);
            await ConfirmVinAsync(target.ExpectedVin, token).ConfigureAwait(false);
            var backup = CodingBackup.VerifyForPreflight(backupPath, backupKey);
            if (!backup.MatchesVehicle(target.ExpectedVin) || backup.Evidence.Sha256 != operation.CodingBackupSha256)
                return Refused("coding_backup_unconfirmed");
            assessment = await RecoveryClassifier.ReadAsync(uds, request.Approval, token).ConfigureAwait(false);
            plan = PermitBootloader(RecoveryPlanner.Plan(assessment, operation.Evidence), packages, request);
            if (!plan.WritesPermitted)
                return new RecoveryResult(assessment, plan, null, "recovery_blocked");
            var voltage = await readVoltage(token).ConfigureAwait(false);
            if (!request.Approval.VoltageAcceptable(voltage, DateTimeOffset.UtcNow))
                return new RecoveryResult(assessment, new RecoveryPlan([], "measured_voltage_unconfirmed"), null, "recovery_blocked");
        }
        catch (Exception ex) when (IsOperationFailure(ex) && !(ex is OperationCanceledException && token.IsCancellationRequested))
        {
            return Refused("preflight_observation_failed");
        }

        token.ThrowIfCancellationRequested();
        operation = OperationJournal.RecordRecovery(path, operation, OperationOutcome.Pending);
        string? failure = null;
        string stage = "firmware";
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                failure = null;
                stage = "firmware";
                try
                {
                    operation = plan.RequiresInstall
                        ? await InstallAttemptAsync(request, packages, target, path, operation, assessment, plan, attempt, token)
                            .ConfigureAwait(false)
                        : operation;
                    if (!plan.RequiresInstall)
                    {
                        var observed = await ReconnectAndVerifyAsync(target.ExpectedVin, token).ConfigureAwait(false);
                        if (!request.Approval.MatchesFirmwareInventory(observed.Value!))
                            throw new InvalidOperationException("The DME inventory is not the approved destination.");
                    }
                    if (operation.Evidence.Coding != OperationOutcome.Confirmed)
                    {
                        stage = "coding";
                        operation = await codingRestore.RestoreAsync(request.Approval, path, backupPath, backupKey, token)
                            .ConfigureAwait(false);
                    }
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    failure = $"{stage}_interrupted";
                    operation = RecordFailedStage(path, stage);
                    break;
                }
                catch (Exception ex) when (IsOperationFailure(ex))
                {
                    failure = $"{stage}_unconfirmed";
                    operation = RecordFailedStage(path, stage);
                }

                // Only a firmware failure is retried, and only after observing what state the failure left behind.
                if (stage != "firmware" || attempt >= request.MaxAttempts)
                    break;
                try
                {
                    await reconnect(token).ConfigureAwait(false);
                    await ConfirmVinAsync(target.ExpectedVin, token).ConfigureAwait(false);
                    assessment = await RecoveryClassifier.ReadAsync(uds, request.Approval, token).ConfigureAwait(false);
                    plan = PermitBootloader(RecoveryPlanner.Plan(assessment, operation.Evidence), packages, request);
                }
                catch (Exception ex) when (IsOperationFailure(ex) && !token.IsCancellationRequested)
                {
                    break;
                }
                if (!plan.WritesPermitted)
                {
                    failure = "recovery_blocked_after_failure";
                    break;
                }
            }
        }
        finally
        {
            try
            {
                operation = await maintenance.ReconcileFlashModesAsync(target, path, request.VehicleReference,
                    request.Approval, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsOperationFailure(ex))
            {
                failure ??= "cleanup_unconfirmed";
            }
        }

        if (operation.Evidence.DmeCleanup != OperationOutcome.Confirmed || operation.Evidence.EkpsCleanup != OperationOutcome.Confirmed)
            failure ??= "cleanup_unconfirmed";
        if (failure == null)
        {
            try
            {
                var final = await ReconnectAndVerifyAsync(target.ExpectedVin, token).ConfigureAwait(false);
                if (!request.Approval.MatchesFinalInventory(final.Value!))
                    failure = "final_inventory_mismatch";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                failure = "final_verification_interrupted";
            }
            catch (Exception ex) when (IsOperationFailure(ex))
            {
                failure = "final_verification_unconfirmed";
            }
            operation = OperationJournal.RecordFinalVerification(path, operation,
                failure == null ? OperationOutcome.Confirmed : OperationOutcome.Failed);
        }
        operation = OperationJournal.RecordRecovery(path, operation, failure == null ? OperationOutcome.Confirmed : OperationOutcome.Failed);
        return new RecoveryResult(assessment, plan, operation, failure);

        RecoveryResult Refused(string reason) => new(
            new RecoveryAssessment(RecoveryState.Unreachable, null, reason), new RecoveryPlan([], reason), null, "recovery_blocked");
    }

    private async Task<OperationReport> InstallAttemptAsync(RecoveryRequest request, IReadOnlyList<SweLayout> packages,
        MaintenanceProfile target, string path, OperationReport operation, RecoveryAssessment assessment, RecoveryPlan plan,
        int attempt, CancellationToken token)
    {
        var receipt = await installer.RecoverAsync(new AuthorizedRecovery(operation, packages, assessment, plan, attempt), token)
            .ConfigureAwait(false);
        var observed = await ReconnectAndVerifyAsync(target.ExpectedVin, token).ConfigureAwait(false);
        if (receipt.OperationId != operation.OperationId || receipt.VehicleReference != operation.VehicleReference ||
            receipt.ManifestSha256 != operation.PackageSha256 || receipt.ConfirmedReset > observed.ObservedAt)
            throw new InvalidOperationException("The installer receipt does not match the authorized operation.");
        var evidence = new FirmwareEvidence(receipt.VehicleReference, receipt.Software, receipt.DependencyVerificationResult,
            receipt.ConfirmedReset, observed);
        operation = FirmwareAcceptance.Record(path, operation, request.Approval, evidence);
        if (operation.Evidence.Firmware != OperationOutcome.Confirmed)
            throw new InvalidOperationException("The recovered firmware could not be verified.");
        return operation;
    }

    private static RecoveryPlan PermitBootloader(RecoveryPlan plan, IReadOnlyList<SweLayout> packages, RecoveryRequest request) =>
        plan.WritesPermitted && plan.RequiresInstall && !request.AllowBootloaderRewrite && packages.Any(item => item.Role == "btld")
            ? new RecoveryPlan([], "bootloader_rewrite_not_authorized")
            : plan;
}
