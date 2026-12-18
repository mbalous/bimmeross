using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Packages;

namespace BmwCoder.DmeFlasher.Operations;

public sealed record SegmentOutcome(FlashRange Target, TransferAudit Transfer);
public sealed record SweOutcome(SweLayout Package, IReadOnlyList<SegmentOutcome> Segments, byte? MemoryVerificationResult);
public sealed record FirmwareEvidence(Guid VehicleReference, IReadOnlyList<SweOutcome> Software,
    byte? DependencyVerificationResult, DateTimeOffset? ConfirmedReset, Observation<SoftwareVersionKey> FinalInventory);

/// <summary>Reconciles results obtained by an authorized programming session; does not drive the session.</summary>
public static class FirmwareAcceptance
{
    public static OperationReport Record(string path, OperationReport prior, ApprovedUpdateProfile profile, FirmwareEvidence evidence)
    {
        if (prior.PackageSha256 != profile.ManifestSha256 || evidence.VehicleReference != prior.VehicleReference)
            throw new InvalidOperationException("The firmware evidence is for a different operation profile or vehicle.");
        bool confirmed = profile.MatchesApprovedPackages(evidence.Software.Select(item => item.Package).ToArray()) &&
            evidence.Software.All(VerifiedSoftware) && evidence.DependencyVerificationResult == 1 &&
            evidence.ConfirmedReset is { } reset && reset >= prior.UpdatedAt &&
            evidence.FinalInventory.ObservedAt >= reset && evidence.FinalInventory.Status == "ok" &&
            evidence.FinalInventory.Value is { } inventory && profile.MatchesFirmwareInventory(inventory);
        return OperationJournal.RecordFirmware(path, prior, confirmed ? OperationOutcome.Confirmed : OperationOutcome.Failed);
    }

    private static bool VerifiedSoftware(SweOutcome result)
    {
        if (result.MemoryVerificationResult != 0 || result.Segments.Count != result.Package.Segments.Count)
            return false;
        var seen = result.Segments.ToLookup(item => item.Target, item => item.Transfer);
        return result.Package.Segments.All(segment => seen[segment.Target].Count() == 1 &&
            seen[segment.Target].All(transfer => transfer.Complete && transfer.AcceptedBytes == segment.Target.Length));
    }

    public static string AssessInterruptedUpdate(string lastSoftwareRole, Observation<SoftwareVersionKey> inventory)
    {
        if (lastSoftwareRole == "btld")
            return "bench_recovery_assessment_required";
        if (inventory.Status != "ok" || inventory.Value == null)
            return "ecu_state_unknown";
        return inventory.Value.State switch
        {
            1 => "verify_installed_software",
            2 => "bootloader_responded_reassess",
            _ => "ecu_state_unknown"
        };
    }
}
