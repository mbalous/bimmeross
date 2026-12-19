using System.Security.Cryptography;
using System.Text;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Packages;
using BmwCoder.Transport;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Operations;

public sealed record UpdateRequest(Guid VehicleReference, ApprovedUpdateProfile Approval, IReadOnlyList<SweLayout> Packages,
    MaintenanceProfile Target, int EstimatedMinutes, string JournalPath, string BackupPath);

/// <summary>Approval and operation identity passed to a separately authorized firmware installer.</summary>
public sealed class AuthorizedInstall
{
    internal AuthorizedInstall(OperationReport operation, IReadOnlyList<SweLayout> packages)
    {
        Operation = operation;
        Packages = packages;
    }

    public OperationReport Operation { get; }
    public IReadOnlyList<SweLayout> Packages { get; }
}

public sealed record InstallReceipt(Guid OperationId, Guid VehicleReference, string ManifestSha256,
    IReadOnlyList<SweOutcome> Software, byte? DependencyVerificationResult, DateTimeOffset? ConfirmedReset);

/// <summary>
/// Installs only the approved signed artifacts using an authorized, owned connection. An implementation must
/// verify the ECU's firmware and dependency results before reset and stop issuing writes before returning or throwing.
/// </summary>
public interface IAuthorizedFirmwareInstaller
{
    Task<InstallReceipt> InstallAsync(AuthorizedInstall approved, CancellationToken token);

    /// <summary>
    /// Re-runs the approved packages on a DME that a previous install left unverified or in boot state. The same
    /// contract applies: verify the ECU's results before reset and stop issuing writes before returning or throwing.
    /// </summary>
    Task<InstallReceipt> RecoverAsync(AuthorizedRecovery approved, CancellationToken token) =>
        throw new NotSupportedException("This installer does not implement recovery.");
}

public sealed record UpdateResult(PreflightResult Preflight, OperationReport? Operation, string? Failure)
{
    public string Status => Operation?.Status ?? "blocked";
}

/// <summary>Coordinates a signed update without treating an installer receipt as final vehicle evidence.</summary>
public sealed partial class AuthorizedUpdateCoordinator(IUdsClient uds, IAuthorizedFirmwareInstaller installer,
    CodingRestore codingRestore, MaintenanceService maintenance, Func<CancellationToken, Task<VoltageReading?>> readVoltage,
    Func<CancellationToken, Task> reconnect)
{
    private const byte Dme = DmeDiagnostics.Address;
    private int _running;

    public async Task<UpdateResult> RunAsync(UpdateRequest request, ReadOnlyMemory<byte> backupKey, CancellationToken token = default)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new InvalidOperationException("The update connection is already in use.");
        var key = backupKey.ToArray();
        try
        {
            return await RunOwnedAsync(request, key, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task<UpdateResult> RunOwnedAsync(UpdateRequest request, byte[] backupKey, CancellationToken token)
    {
        if (request.VehicleReference == Guid.Empty || request.EstimatedMinutes is < 1 or > 255 ||
            backupKey.Length != CodingBackup.KeySize)
            throw new ArgumentException("Supply a vehicle reference, an estimated duration, and a valid backup key.");
        string path = Path.GetFullPath(request.JournalPath);
        string backupPath = Path.GetFullPath(request.BackupPath);
        if (string.Equals(path, backupPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The journal and backup require distinct paths.");
        using var lease = new FileStream(path + ".update.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (File.Exists(path) || File.Exists(backupPath))
            throw new InvalidOperationException("New updates require new journal and backup paths. An existing operation is never replayed.");

        var packages = Array.AsReadOnly(request.Packages.ToArray());
        if (!request.Approval.MatchesApprovedPackages(packages))
            return Blocked("package_not_approved");

        var target = request.Target with { Targets = Array.AsReadOnly(request.Target.Targets.Select(item => item with
        {
            Inventory = Array.AsReadOnly(item.Inventory.ToArray())
        }).ToArray()) };
        var dme = target.Targets.SingleOrDefault(item => item.Address == Dme);
        var ekps = target.Targets.SingleOrDefault(item => item.Address == MaintenanceService.Ekps);
        if (dme?.Readbacks?.EnergyMode == null || ekps?.Readbacks?.EnergyMode == null)
            return Blocked("module_readbacks_missing");

        VerifiedCodingBackup backup;
        PreflightResult preflight;
        try
        {
            await ConfirmVinAsync(target.ExpectedVin, token).ConfigureAwait(false);
            var captured = await CodingBackup.CreateAsync(backupPath, backupKey, ReadDidAsync, token).ConfigureAwait(false);
            backup = CodingBackup.VerifyForPreflight(backupPath, backupKey);
            if (backup.Evidence != captured)
                return Blocked("coding_backup_changed");

            var diagnostics = new DmeDiagnostics(ReadDidAsync, uds);
            var inventory = await diagnostics.ReadInventoryAsync(token).ConfigureAwait(false);
            if (inventory.Session.Value?.Code is not (1 or 3))
                return Blocked("unexpected_diagnostic_session");
            if (!await VerifyInitialModeAsync(dme, inventory.Svk.Value, token).ConfigureAwait(false) ||
                !await VerifyInitialModeAsync(ekps, null, token).ConfigureAwait(false))
                return Blocked("module_baseline_unconfirmed");

            var readiness = await diagnostics.ReadReadinessAsync(request.EstimatedMinutes, ProgrammingStatus.Initial, token)
                .ConfigureAwait(false);
            var voltage = await readVoltage(token).ConfigureAwait(false);
            await ConfirmVinAsync(target.ExpectedVin, token).ConfigureAwait(false);
            var liveSvk = SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(Dme, 0xF101, token).ConfigureAwait(false));
            inventory = inventory with { Svk = new("ok", DateTimeOffset.UtcNow, liveSvk) };
            preflight = request.Approval.Check(inventory, packages, readiness, voltage, backup, target.ExpectedVin,
                DateTimeOffset.UtcNow);
            if (!preflight.CanStart)
                return new UpdateResult(preflight, null, "preflight_blocked");
        }
        catch (Exception ex) when (IsOperationFailure(ex) && !(ex is OperationCanceledException && token.IsCancellationRequested))
        {
            return Blocked("preflight_observation_failed");
        }

        token.ThrowIfCancellationRequested();
        var operation = OperationJournal.Start(path, request.VehicleReference, request.Approval.ManifestSha256, backup.Evidence.Sha256);
        string? failure = null;
        string stage = "firmware";
        try
        {
            var receipt = await installer.InstallAsync(new AuthorizedInstall(operation, packages), token)
                .ConfigureAwait(false);
            var observed = await ReconnectAndVerifyAsync(target.ExpectedVin, token).ConfigureAwait(false);
            if (receipt.OperationId != operation.OperationId || receipt.VehicleReference != operation.VehicleReference ||
                receipt.ManifestSha256 != operation.PackageSha256 || receipt.ConfirmedReset > observed.ObservedAt)
                throw new InvalidOperationException("The installer receipt does not match the authorized operation.");
            var evidence = new FirmwareEvidence(receipt.VehicleReference, receipt.Software, receipt.DependencyVerificationResult,
                receipt.ConfirmedReset, observed);
            operation = FirmwareAcceptance.Record(path, operation, request.Approval, evidence);
            if (operation.Evidence.Firmware != OperationOutcome.Confirmed)
                failure = "firmware_unverified";
            else
            {
                stage = "coding";
                operation = await codingRestore.RestoreAsync(request.Approval, path, backupPath, backupKey, token)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            failure = $"{stage}_interrupted";
            operation = RecordFailedStage(path, stage);
        }
        catch (Exception ex) when (IsOperationFailure(ex))
        {
            failure = $"{stage}_unconfirmed";
            operation = RecordFailedStage(path, stage);
        }
        finally
        {
            try
            {
                // Mode exit is independent of the original request's cancellation. Each module has a bounded wait.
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
        return new UpdateResult(preflight, operation, failure);
    }

    private async Task<bool> VerifyInitialModeAsync(MaintenanceTarget target, SoftwareVersionKey? inventory, CancellationToken token)
    {
        inventory ??= SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(target.Address, 0xF101, token).ConfigureAwait(false));
        return inventory.State == 1 && inventory.Entries.SequenceEqual(target.Inventory) &&
            await uds.ReadDataByIdentifierAsync(target.Address, target.Readbacks!.EnergyMode!.Value, token).ConfigureAwait(false) is [0];
    }

    private async Task<Observation<SoftwareVersionKey>> ReconnectAndVerifyAsync(string vin, CancellationToken token)
    {
        await reconnect(token).ConfigureAwait(false);
        await ConfirmVinAsync(vin, token).ConfigureAwait(false);
        byte[] svk = await uds.ReadDataByIdentifierAsync(Dme, 0xF101, token).ConfigureAwait(false);
        return new Observation<SoftwareVersionKey>("ok", DateTimeOffset.UtcNow, SoftwareVersionKey.Read(svk));
    }

    private async Task ConfirmVinAsync(string vin, CancellationToken token)
    {
        byte[] expected = Encoding.ASCII.GetBytes(vin);
        if (!(await uds.ReadDataByIdentifierAsync(0x10, 0xF190, token).ConfigureAwait(false)).SequenceEqual(expected) ||
            !(await uds.ReadDataByIdentifierAsync(Dme, 0xF190, token).ConfigureAwait(false)).SequenceEqual(expected))
            throw new InvalidOperationException("The gateway and DME must match the intended vehicle.");
    }

    private async Task<DiagnosticReading> ReadDidAsync(byte address, ushort did, CancellationToken token) =>
        DiagnosticDecoder.Raw(address, did, await uds.ReadDataByIdentifierAsync(address, did, token).ConfigureAwait(false));

    private static OperationReport RecordFailedStage(string path, string stage)
    {
        var report = OperationJournal.Read(path);
        return stage == "firmware" ? OperationJournal.RecordFirmware(path, report, OperationOutcome.Failed) :
            OperationJournal.RecordCoding(path, report, OperationOutcome.Failed);
    }

    private static bool IsOperationFailure(Exception ex) => ex is IOException or HsfzException or TimeoutException or
        UdsNegativeResponseException or InvalidOperationException or FormatException or CryptographicException or
        UnauthorizedAccessException or HttpRequestException or OperationCanceledException;

    private static UpdateResult Blocked(string reason) => new(new PreflightResult(false, [reason]), null, "preflight_blocked");
}
