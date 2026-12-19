namespace BmwCoder.DmeFlasher.Operations;

/// <summary>Maps an assessment and the journal to the only steps the coordinator may take. Pure; performs no I/O.</summary>
public static class RecoveryPlanner
{
    private static readonly RecoveryStep[] Reinstall =
    [
        RecoveryStep.ReenterProgramming, RecoveryStep.Erase, RecoveryStep.Download, RecoveryStep.Verify, RecoveryStep.Reset,
        RecoveryStep.ConfirmInventory, RecoveryStep.RestoreCoding
    ];

    public static RecoveryPlan Plan(RecoveryAssessment assessment, OperationEvidence evidence) => assessment.State switch
    {
        RecoveryState.Unreachable => Blocked("unreachable_bench_recovery_required"),
        RecoveryState.BootloaderReplaced => Blocked("bootloader_unapproved_bench_recovery_required"),
        RecoveryState.SourceIntact => Blocked("source_intact_use_normal_update"),
        RecoveryState.DestinationInstalled when evidence.Firmware == OperationOutcome.Confirmed =>
            evidence.Coding == OperationOutcome.Confirmed
                ? new RecoveryPlan([RecoveryStep.ConfirmInventory], null)
                : new RecoveryPlan([RecoveryStep.ConfirmInventory, RecoveryStep.RestoreCoding], null),
        // Firmware is present but was never independently verified, so the verified path is repeated.
        RecoveryState.DestinationInstalled or RecoveryState.AppInvalidBootAlive or RecoveryState.PartialSegments =>
            new RecoveryPlan(Reinstall, null),
        _ => Blocked("state_unrecognized")
    };

    private static RecoveryPlan Blocked(string reason) => new([], reason);
}
