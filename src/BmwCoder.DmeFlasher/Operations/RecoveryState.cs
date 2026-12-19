using BmwCoder.Core.Diagnostics;

namespace BmwCoder.DmeFlasher.Operations;

/// <summary>What the DME looks like over the diagnostic link after an interrupted or unverified update.</summary>
public enum RecoveryState
{
    /// <summary>Application state; the inventory is the approved destination (firmware present).</summary>
    DestinationInstalled,
    /// <summary>Application state; the inventory is the approved source. The update never took effect.</summary>
    SourceIntact,
    /// <summary>Boot state (SVK state 2) with an approved bootloader and empty application slots.</summary>
    AppInvalidBootAlive,
    /// <summary>Application state with an inventory that is neither the approved source nor destination.</summary>
    PartialSegments,
    /// <summary>The bootloader entry matches neither approved bootloader. Diagnostic-link writes are not permitted.</summary>
    BootloaderReplaced,
    /// <summary>No usable SVK. Diagnostic-link writes are not permitted.</summary>
    Unreachable
}

public enum RecoveryStep { ReenterProgramming, Erase, Download, Verify, Reset, ConfirmInventory, RestoreCoding }

public sealed record RecoveryAssessment(RecoveryState State, SoftwareVersionKey? Svk, string Reason);

/// <summary>Ordered recovery steps, or the reason no write is allowed and the ECU needs bench or specialist recovery.</summary>
public sealed record RecoveryPlan(IReadOnlyList<RecoveryStep> Steps, string? BlockedReason)
{
    public bool WritesPermitted => BlockedReason == null && Steps.Count > 0;
    public bool RequiresInstall => Steps.Contains(RecoveryStep.Erase);
}
