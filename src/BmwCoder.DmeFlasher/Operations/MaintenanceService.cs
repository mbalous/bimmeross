using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.Transport;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Operations;

[JsonConverter(typeof(JsonStringEnumConverter<MaintenanceAction>))]
public enum MaintenanceAction
{
    EnergyMode, OperatingMode, DtcLogging, Communication, Fingerprint, Vin, HardReset, ClearFaults, ClearSecondaryFaults
}

public sealed record MaintenanceRequest(MaintenanceAction Action, byte Target, byte? Setting = null, byte[]? Fingerprint = null);

/// <summary>Independently observed one-byte diagnostic states from a qualified target profile.</summary>
public sealed record MaintenanceReadbacks(ushort? EnergyMode = null, ushort? OperatingMode = null,
    ushort? DtcLogging = null, ushort? Communication = null);

public sealed record MaintenanceTarget(byte Address, IReadOnlyList<SgbmId> Inventory, MaintenanceReadbacks? Readbacks = null);
public sealed record MaintenanceProfile(string ExpectedVin, IReadOnlyList<MaintenanceTarget> Targets);

public sealed record MaintenanceResult(byte Ecu, string Outcome, string? Nrc = null);
public sealed record FaultSnapshot(byte Ecu, IReadOnlyList<DiagnosticFault> Records);
public sealed record MaintenanceReport(MaintenanceAction Action, byte Target, byte? RequestedSetting, byte? PreviousSetting,
    DateTimeOffset RecordedAt, string Status, IReadOnlyList<MaintenanceResult> Results, IReadOnlyList<FaultSnapshot> Before);

/// <summary>Runs a single documented maintenance action on an explicitly identified vehicle.</summary>
public sealed class MaintenanceService(IUdsClient uds, HsfzConnection transport,
    Func<CancellationToken, Task> reconnect)
{
    public const byte Dme = DmeDiagnostics.Address;
    public const byte Ekps = 0x17;
    public const byte Functional = 0xDF;
    private const byte Gateway = 0x10;

    /// <summary>Reconcile both recorded mode-exit obligations without assuming either ECU is reachable.</summary>
    public Task<OperationReport> ReconcileFlashModesAsync(MaintenanceProfile profile, string operationJournal,
        Guid vehicleReference, CancellationToken token = default) =>
        ReconcileFlashModesAsync(profile, operationJournal, vehicleReference, null, token);

    internal async Task<OperationReport> ReconcileFlashModesAsync(MaintenanceProfile profile, string operationJournal,
        Guid vehicleReference, ApprovedUpdateProfile? update, CancellationToken token)
    {
        string path = Path.GetFullPath(operationJournal);
        using var lease = new FileStream(path + ".cleanup.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var report = OperationJournal.Read(path);
        if (report.VehicleReference != vehicleReference || (update != null && report.PackageSha256 != update.ManifestSha256) ||
            profile.ExpectedVin is not { Length: 17 } ||
            !profile.ExpectedVin.All(IsVinCharacter))
            throw new InvalidOperationException("The operation journal and qualified vehicle profile do not match.");

        foreach (var (address, module) in new[] { (Dme, CleanupModule.Dme), (Ekps, CleanupModule.Ekps) })
        {
            token.ThrowIfCancellationRequested();
            report = OperationJournal.RecordCleanup(path, report, module, OperationOutcome.Pending);
            var outcome = OperationOutcome.Failed;
            using var moduleDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            moduleDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            var moduleToken = moduleDeadline.Token;
            try
            {
                var target = profile.Targets.Single(item => item.Address == address);
                if (!transport.IsConnected)
                    await reconnect(moduleToken).ConfigureAwait(false);
                if (!(await uds.ReadDataByIdentifierAsync(Gateway, 0xF190, moduleToken).ConfigureAwait(false))
                    .SequenceEqual(Encoding.ASCII.GetBytes(profile.ExpectedVin)))
                    throw new InvalidOperationException("The current gateway identity does not match the recorded operation.");
                if (address == Dme && update != null)
                {
                    var observed = SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(Dme, 0xF101, moduleToken).ConfigureAwait(false));
                    if (!update.MatchesSourceInventory(observed) && !update.MatchesFirmwareInventory(observed))
                        throw new InvalidOperationException("DME inventory is not recognized for mode exit.");
                }
                else
                    await VerifyInventoryAsync(target, moduleToken).ConfigureAwait(false);

                byte session = await ReadByteAsync(address, 0xF186, moduleToken).ConfigureAwait(false);
                if (session != 3 && SessionRules.Allows(session, 1) && session != 1)
                    await SendAsync(address, [0x10, 1], [0x50, 1], moduleToken, exact: false).ConfigureAwait(false);
                var result = await ApplyAsync(profile, new MaintenanceRequest(MaintenanceAction.EnergyMode, address, 0),
                    target, target.Readbacks?.EnergyMode, moduleToken).ConfigureAwait(false);
                if (result.Outcome == "verified")
                    outcome = OperationOutcome.Confirmed;
            }
            catch (Exception ex) when (ex is UdsNegativeResponseException or HsfzException or TimeoutException or
                FormatException or InvalidOperationException)
            {
                // A failed observation of one module does not prevent trying the other.
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested && moduleDeadline.IsCancellationRequested)
            {
                // The second ECU gets its own deadline if the first stops responding.
            }
            report = OperationJournal.RecordCleanup(path, report, module, outcome);
        }
        return report;
    }

    public async Task<MaintenanceReport> RunAsync(MaintenanceProfile profile, MaintenanceRequest request,
        string journalPath, CancellationToken token = default)
    {
        ValidateRequest(request);
        journalPath = Path.GetFullPath(journalPath);
        if (File.Exists(journalPath))
            throw new InvalidOperationException("Maintenance requires a new journal; existing records are never overwritten by a new action.");
        var targets = profile.Targets.ToDictionary(item => item.Address);
        if (!targets.TryGetValue(Dme, out var dme) || profile.ExpectedVin is not { Length: 17 } ||
            !profile.ExpectedVin.All(IsVinCharacter) || targets.Values.Any(target => target.Inventory.Count == 0))
            throw new ArgumentException("Supply a verified VIN and complete software inventories for the intended ECUs.", nameof(profile));

        bool functional = request.Target == Functional;
        var affected = functional ? targets.Values.ToArray() :
            [targets.GetValueOrDefault(request.Target) ?? throw new ArgumentException("The selected module is not in the profile.")];
        MaintenanceTarget selected = functional ? dme : affected[0];
        var baseline = await VerifyIdentityAsync(profile, dme, token).ConfigureAwait(false);
        foreach (var target in affected.Where(item => item.Address != Dme))
            await VerifyInventoryAsync(target, token).ConfigureAwait(false);
        if (request.Action is not (MaintenanceAction.Fingerprint or MaintenanceAction.Vin) && baseline.State != 1)
            throw new InvalidOperationException("The maintenance action requires an ECU in application state.");

        if (request.Action is not (MaintenanceAction.Fingerprint or MaintenanceAction.Vin))
        {
            byte[] blockers = await SendAsync(Dme, [0x31, 0x01, 0x02, 0x03], [0x71, 0x01, 0x02, 0x03], token,
                exact: false).ConfigureAwait(false);
            if (blockers.Length != 0)
                throw new InvalidOperationException("The DME reports one or more maintenance precondition blockers.");
        }

        ushort? stateDid = StateDid(selected, request.Action);
        byte? previous = stateDid.HasValue ? await ReadByteAsync(selected.Address, stateDid.Value, token).ConfigureAwait(false) : null;
        if (request.Action == MaintenanceAction.OperatingMode && request.Setting != 0 && selected.Readbacks?.EnergyMode is { } parentDid &&
            await ReadByteAsync(selected.Address, parentDid, token).ConfigureAwait(false) == 0)
            throw new InvalidOperationException("Activate the intended energy mode before changing its submode.");
        if (request.Action == MaintenanceAction.EnergyMode && request.Setting != 0 && previous is > 0 && request.Setting != previous)
            throw new InvalidOperationException("Exit the active energy mode before selecting another one.");

        var before = new List<FaultSnapshot>();
        if (functional)
        {
            bool secondary = request.Action == MaintenanceAction.ClearSecondaryFaults;
            foreach (var target in affected)
                before.Add(await ReadFaultsAsync(target.Address, secondary, token).ConfigureAwait(false));
        }
        token.ThrowIfCancellationRequested();
        var report = new MaintenanceReport(request.Action, request.Target, request.Setting, previous, DateTimeOffset.UtcNow,
            "recovery_required", [], before.AsReadOnly());
        Persist(journalPath, report, overwrite: false);

        IReadOnlyList<MaintenanceResult> results;
        try
        {
            results = functional ? await ClearFaultsAsync(request.Action, affected, profile, dme, token).ConfigureAwait(false) :
                [await ApplyAsync(profile, request, selected, stateDid, token).ConfigureAwait(false)];
        }
        catch (UdsNegativeResponseException ex)
        {
            results = [new(ex.TargetAddress, "rejected", $"0x{(byte)ex.Nrc:X2}")];
        }
        catch (Exception ex) when (ex is HsfzException or TimeoutException or FormatException or InvalidOperationException)
        {
            results = [new(request.Target, "unconfirmed")];
        }

        report = report with { Results = results, RecordedAt = DateTimeOffset.UtcNow,
            Status = results.Count > 0 && results.All(result => result.Outcome == "verified") ? "complete" : "recovery_required" };
        Persist(journalPath, report, overwrite: true);
        return report;
    }

    private async Task<MaintenanceResult> ApplyAsync(MaintenanceProfile profile, MaintenanceRequest request,
        MaintenanceTarget target, ushort? stateDid, CancellationToken token)
    {
        byte setting = request.Setting.GetValueOrDefault();
        if (request.Action is MaintenanceAction.EnergyMode or MaintenanceAction.OperatingMode or
            MaintenanceAction.DtcLogging or MaintenanceAction.Communication)
            await EnsureExtendedAsync(target.Address, token).ConfigureAwait(false);

        switch (request.Action)
        {
            case MaintenanceAction.EnergyMode:
                await SendAsync(target.Address, [0x31, 1, 0x0F, 0x0C, setting], [0x71, 1, 0x0F, 0x0C], token).ConfigureAwait(false);
                break;
            case MaintenanceAction.OperatingMode:
                await SendAsync(target.Address, [0x31, 1, 0x10, 0x03, setting], [0x71, 1, 0x10, 0x03], token).ConfigureAwait(false);
                break;
            case MaintenanceAction.DtcLogging:
                await SendAsync(target.Address, [0x85, setting], [0xC5, setting], token).ConfigureAwait(false);
                break;
            case MaintenanceAction.Communication:
                await SendAsync(target.Address, [0x28, setting, 1], [0x68, setting], token).ConfigureAwait(false);
                break;
            case MaintenanceAction.Fingerprint:
                await SendAsync(Dme, [0x2E, 0xF1, 0x5A, .. request.Fingerprint!], [0x6E, 0xF1, 0x5A], token).ConfigureAwait(false);
                byte[] svk = await uds.ReadDataByIdentifierAsync(Dme, 0xF101, token).ConfigureAwait(false);
                _ = SoftwareVersionKey.Read(svk);
                return new(Dme, CryptographicOperations.FixedTimeEquals(svk.AsSpan(4, 13), request.Fingerprint!) ? "verified" : "unconfirmed");
            case MaintenanceAction.Vin:
                byte[] vin = Encoding.ASCII.GetBytes(profile.ExpectedVin);
                await SendAsync(Dme, [0x2E, 0xF1, 0x90, .. vin], [0x6E, 0xF1, 0x90], token).ConfigureAwait(false);
                await VerifyIdentityAsync(profile, target, token).ConfigureAwait(false);
                return new(Dme, "verified");
            case MaintenanceAction.HardReset:
                await SendAsync(target.Address, [0x11, 1], [0x51, 1], token).ConfigureAwait(false);
                await reconnect(token).ConfigureAwait(false);
                var dmeTarget = profile.Targets.Single(item => item.Address == Dme);
                var dmeInventory = await VerifyIdentityAsync(profile, dmeTarget, token).ConfigureAwait(false);
                var targetInventory = target.Address == Dme ? dmeInventory : await VerifyInventoryAsync(target, token).ConfigureAwait(false);
                byte session = await ReadByteAsync(target.Address, 0xF186, token).ConfigureAwait(false);
                bool stateOk = target.Address == Dme ? targetInventory.State == 1 : targetInventory.State is 1 or 2;
                return new(target.Address, stateOk && session == 1 ? "verified" : "unconfirmed");
            default:
                throw new InvalidOperationException("Unexpected single-module action.");
        }

        if (!stateDid.HasValue)
            return new(target.Address, "accepted_readback_unavailable");
        byte observed = await ReadByteAsync(target.Address, stateDid.Value, token).ConfigureAwait(false);
        return new(target.Address, observed == setting ? "verified" : "unconfirmed");
    }

    private async Task<IReadOnlyList<MaintenanceResult>> ClearFaultsAsync(MaintenanceAction action,
        IReadOnlyList<MaintenanceTarget> affected, MaintenanceProfile profile, MaintenanceTarget dme, CancellationToken token)
    {
        bool secondary = action == MaintenanceAction.ClearSecondaryFaults;
        byte[] request = secondary ? [0x31, 1, 0x0F, 6] : [0x14, 0xFF, 0xFF, 0xFF];
        byte[] positive = secondary ? [0x71, 1, 0x0F, 6] : [0x54];
        var expected = affected.Select(item => item.Address).ToHashSet();
        var replies = new Dictionary<byte, MaintenanceResult>();
        try
        {
            await transport.ObserveFunctionalResponsesAsync(new HsfzFrame(Functional, request), frame =>
            {
                byte ecu = frame.SourceAddress;
                byte[] pdu = frame.Payload;
                if (pdu.SequenceEqual(positive))
                    Record(new(ecu, expected.Contains(ecu) ? "accepted" : "unexpected_responder"));
                else if (pdu.Length == 3 && pdu[0] == 0x7F && pdu[1] == request[0] && pdu[2] != 0x78)
                    Record(new(ecu, "rejected", $"0x{pdu[2]:X2}"));
            }, token).ConfigureAwait(false);
        }
        catch (HsfzException)
        {
            // A disconnect doesn't invalidate prior replies or confirm the silent modules.
        }

        foreach (byte ecu in expected)
            replies.TryAdd(ecu, new(ecu, "no_final_reply"));
        if (replies.Values.Any(result => result.Outcome == "accepted"))
        {
            try
            {
                await reconnect(token).ConfigureAwait(false);
                await VerifyIdentityAsync(profile, dme, token).ConfigureAwait(false);
                foreach (var reply in replies.Values.Where(result => result.Outcome == "accepted").ToArray())
                {
                    var state = await ReadFaultsAsync(reply.Ecu, secondary, token).ConfigureAwait(false);
                    replies[reply.Ecu] = reply with { Outcome = state.Records.Count == 0 ? "verified" : "faults_remain" };
                }
            }
            catch (Exception ex) when (ex is HsfzException or TimeoutException or FormatException or UdsNegativeResponseException)
            {
                // Preserve positive protocol replies and the independent observations already made.
            }
        }
        return replies.Values.OrderBy(result => result.Ecu).ToArray();

        void Record(MaintenanceResult result)
        {
            if (replies.TryGetValue(result.Ecu, out var prior) && prior != result)
                replies[result.Ecu] = new(result.Ecu, "conflicting_replies");
            else
                replies[result.Ecu] = result;
        }
    }

    private async Task<FaultSnapshot> ReadFaultsAsync(byte ecu, bool secondary, CancellationToken token)
    {
        var data = secondary ? await uds.ReadDataByIdentifierAsync(ecu, 0x2000, token).ConfigureAwait(false) :
            await SendAsync(ecu, [0x19, 2, 0xFF], [0x59, 2], token, exact: false).ConfigureAwait(false);
        var decoded = new DiagnosticReading();
        // The primary report carries a status-availability mask; the secondary DID does not.
        DiagnosticDecoder.DecodeFaults(decoded, secondary ? new byte[] { 0xFF }.Concat(data).ToArray() : data);
        return new FaultSnapshot(ecu, decoded.Faults.AsReadOnly());
    }

    private async Task<SoftwareVersionKey> VerifyIdentityAsync(MaintenanceProfile profile, MaintenanceTarget dme, CancellationToken token)
    {
        byte[] expected = Encoding.ASCII.GetBytes(profile.ExpectedVin);
        if (!(await uds.ReadDataByIdentifierAsync(Gateway, 0xF190, token).ConfigureAwait(false)).SequenceEqual(expected) ||
            !(await uds.ReadDataByIdentifierAsync(Dme, 0xF190, token).ConfigureAwait(false)).SequenceEqual(expected))
            throw new InvalidOperationException("The vehicle and DME must both match the approved VIN.");
        return await VerifyInventoryAsync(dme, token).ConfigureAwait(false);
    }

    private async Task<SoftwareVersionKey> VerifyInventoryAsync(MaintenanceTarget target, CancellationToken token)
    {
        var observed = SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(target.Address, 0xF101, token).ConfigureAwait(false));
        if (observed.State is not (1 or 2) || !observed.Entries.SequenceEqual(target.Inventory))
            throw new InvalidOperationException($"ECU 0x{target.Address:X2} does not match the authorized software inventory.");
        return observed;
    }

    private async Task EnsureExtendedAsync(byte ecu, CancellationToken token)
    {
        byte session = await ReadByteAsync(ecu, 0xF186, token).ConfigureAwait(false);
        if (session == 3)
            return;
        if (!SessionRules.Allows(session, 3))
            throw new InvalidOperationException("Return the ECU to default session before starting standalone maintenance.");
        await SendAsync(ecu, [0x10, 3], [0x50, 3], token, exact: false).ConfigureAwait(false);
        if (await ReadByteAsync(ecu, 0xF186, token).ConfigureAwait(false) != 3)
            throw new FormatException("The requested diagnostic session could not be confirmed.");
    }

    private async Task<byte> ReadByteAsync(byte ecu, ushort did, CancellationToken token)
    {
        byte[] data = await uds.ReadDataByIdentifierAsync(ecu, did, token).ConfigureAwait(false);
        return data.Length == 1 ? data[0] : throw new FormatException("Expected a single-byte diagnostic state.");
    }

    private Task<byte[]> SendAsync(byte ecu, byte[] request, byte[] positivePrefix, CancellationToken token, bool exact = true) =>
        ConfirmedResponse.SendAsync(uds, ecu, request, positivePrefix, token, exact);

    private static void ValidateRequest(MaintenanceRequest request)
    {
        bool accepted = request.Action switch
        {
            MaintenanceAction.EnergyMode => request.Target is Dme or Ekps && request.Setting is <= 3,
            MaintenanceAction.OperatingMode => request.Target is Dme or Ekps && request.Setting is <= 0xF,
            MaintenanceAction.DtcLogging => request.Target is Dme or Ekps && request.Setting is 1 or 2,
            MaintenanceAction.Communication => request.Target is Dme or Ekps && request.Setting is 0 or 1,
            MaintenanceAction.Fingerprint => request.Target == Dme && request.Setting is null && request.Fingerprint is { Length: 13 },
            MaintenanceAction.HardReset => request.Target is Dme or Ekps && request.Setting is null,
            MaintenanceAction.Vin => request.Target == Dme && request.Setting is null,
            MaintenanceAction.ClearFaults or MaintenanceAction.ClearSecondaryFaults => request.Target == Functional && request.Setting is null,
            _ => false
        };
        if (!accepted || (request.Action != MaintenanceAction.Fingerprint && request.Fingerprint != null))
            throw new ArgumentException("The maintenance action, target or setting is outside the supported scope.", nameof(request));
        if (request.Fingerprint is { } fingerprint)
            _ = DiagnosticDecoder.Decode(Dme, 0xF18B, fingerprint[..3]); // Date prefix observed in both captures.
    }

    private static ushort? StateDid(MaintenanceTarget target, MaintenanceAction action) => action switch
    {
        MaintenanceAction.EnergyMode => target.Readbacks?.EnergyMode,
        MaintenanceAction.OperatingMode => target.Readbacks?.OperatingMode,
        MaintenanceAction.DtcLogging => target.Readbacks?.DtcLogging,
        MaintenanceAction.Communication => target.Readbacks?.Communication,
        _ => null
    };

    private static bool IsVinCharacter(char value) => (char.IsAsciiLetterUpper(value) || char.IsAsciiDigit(value)) &&
        value is not ('I' or 'O' or 'Q');

    private static void Persist(string path, MaintenanceReport report, bool overwrite)
    {
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".bmwcoder-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, report);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
