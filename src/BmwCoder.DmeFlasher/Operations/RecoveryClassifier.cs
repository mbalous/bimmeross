using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.Transport;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Operations;

/// <summary>Read-only. Classifies the DME from its SVK against the signed profile's approved inventories.</summary>
public static class RecoveryClassifier
{
    private const byte BootloaderClass = 6;

    public static async Task<RecoveryAssessment> ReadAsync(IUdsClient uds, ApprovedUpdateProfile profile,
        CancellationToken token = default)
    {
        try
        {
            var svk = SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(DmeDiagnostics.Address, 0xF101, token)
                .ConfigureAwait(false));
            return Classify(svk, profile);
        }
        catch (Exception ex) when (ex is HsfzException or TimeoutException or UdsNegativeResponseException or IOException or
            FormatException)
        {
            return new RecoveryAssessment(RecoveryState.Unreachable, null, $"svk_unreadable:{ex.GetType().Name}");
        }
    }

    public static RecoveryAssessment Classify(SoftwareVersionKey? svk, ApprovedUpdateProfile profile)
    {
        if (svk == null)
            return new(RecoveryState.Unreachable, null, "svk_missing");
        if (svk.State == 1 && profile.MatchesFirmwareInventory(svk))
            return new(RecoveryState.DestinationInstalled, svk, "inventory_matches_destination");
        if (svk.State == 1 && profile.MatchesSourceInventory(svk))
            return new(RecoveryState.SourceIntact, svk, "inventory_matches_source");
        if (svk.State is not (1 or 2))
            return new(RecoveryState.Unreachable, svk, "svk_state_unrecognized");

        var approved = profile.SourceInventory.Concat(profile.DestinationInventory)
            .Where(id => id.ProcessClass == BootloaderClass).ToHashSet();
        var observed = svk.Entries.Where(id => id.ProcessClass == BootloaderClass).ToArray();
        if (observed.Length != 1 || !approved.Contains(observed[0]))
            return new(RecoveryState.BootloaderReplaced, svk, "bootloader_not_approved");
        return svk.State == 2
            ? new(RecoveryState.AppInvalidBootAlive, svk, "boot_state_with_approved_bootloader")
            : new(RecoveryState.PartialSegments, svk, "inventory_mixes_source_and_destination");
    }
}
