using System.Buffers.Binary;
using System.Text;
using BmwCoder.Core.Diagnostics;
using BmwCoder.Transport;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Diagnostics;

public sealed record Observation<T>(string Status, DateTimeOffset ObservedAt, T? Value, string? Nrc = null)
    where T : class;

public sealed record DiagnosticSession(byte Code, string Name);
public sealed record DmeInventory(Observation<SoftwareVersionKey> Svk, Observation<DiagnosticSession> Session,
    Observation<string> ManufacturingDate)
{
    public bool Complete => Svk.Value?.State is 1 or 2 &&
        Session.Value?.Code is 1 or 2 or 3 or 0x41 or 0x42 && ManufacturingDate.Status == "ok";
}

public sealed record ProgrammingBlocker(byte Code, string Description);
public sealed record ProgrammingPower(byte Code, int Minutes, string Assessment);
public sealed record DevelopmentField(string? Text, string DataHex);
public sealed record SweDevelopmentInfo(SgbmId Component, Observation<DevelopmentField> Result);
public sealed record DevelopmentInfoReport(Observation<SoftwareVersionKey> Svk,
    IReadOnlyList<SweDevelopmentInfo> Results)
{
    public bool Complete => Svk.Value?.State is 1 or 2 && Results.Count > 0 && Results.All(item => item.Result.Status == "ok");
}

public enum ProgrammingStatus : byte { Inactive = 0, Active = 1, Initial = 2, Finished = 3 }

public sealed record ReadinessReport(Observation<IReadOnlyList<ProgrammingBlocker>> Preconditions,
    Observation<ProgrammingPower> Power, string MeasuredVoltage, string Status);

/// <summary>MEVD17.2.G inventory and narrowly scoped programming-readiness queries.</summary>
public sealed class DmeDiagnostics(
    Func<byte, ushort, CancellationToken, Task<DiagnosticReading>> readDid, IUdsClient uds, TimeProvider? clock = null)
{
    public const byte Address = 0x12;
    public const byte FemAddress = 0x40;
    public const ushort FemWakeRoutine = 0x1001;
    private static readonly byte[] FemWakeOptions = [0x0A, 0x0A, 0x43];
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Task<Observation<string>> WakeFemAsync(CancellationToken cancellationToken = default) =>
        ObserveAsync<string>(async () =>
        {
            byte[] data = await QueryRoutineAsync(FemWakeRoutine, FemWakeOptions, cancellationToken, FemAddress)
                .ConfigureAwait(false);
            return Convert.ToHexString(data);
        }, cancellationToken);

    public async Task<DmeInventory> ReadInventoryAsync(CancellationToken cancellationToken = default)
    {
        var svk = await ReadSvkAsync(cancellationToken).ConfigureAwait(false);
        var session = await ReadAsync(0xF186, DecodeSession, cancellationToken).ConfigureAwait(false);
        var date = await ReadAsync(0xF18B, DecodeManufacturingDate, cancellationToken).ConfigureAwait(false);
        return new DmeInventory(svk, session, date);
    }

    public async Task<DevelopmentInfoReport> ReadDevelopmentInfoAsync(CancellationToken cancellationToken = default)
    {
        var svk = await ReadSvkAsync(cancellationToken).ConfigureAwait(false);
        var results = new List<SweDevelopmentInfo>();
        if (svk.Value is not { } inventory)
            return new DevelopmentInfoReport(svk, results.AsReadOnly());

        foreach (var item in inventory.Entries.Where(item => !item.IsEmpty))
        {
            var result = await ObserveAsync<DevelopmentField>(async () =>
            {
                var data = await QueryRoutineAsync(0x0205, item.ToBytes(), cancellationToken).ConfigureAwait(false);
                if (data.Length == 0 || data[0] != data.Length - 1)
                    throw new FormatException("Development info length does not match the result record.");
                var bytes = data[1..];
                string? text = bytes.All(b => b is >= 0x20 and <= 0x7E) ? Encoding.ASCII.GetString(bytes) : null;
                return new DevelopmentField(text, Convert.ToHexString(bytes));
            }, cancellationToken).ConfigureAwait(false);
            results.Add(new SweDevelopmentInfo(item, result));
        }
        return new DevelopmentInfoReport(svk, results.AsReadOnly());
    }

    public async Task<ReadinessReport> ReadReadinessAsync(int minutes, ProgrammingStatus programmingStatus,
        CancellationToken cancellationToken = default)
    {
        if (minutes is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(minutes), "Duration must be between 1 and 255 minutes.");
        if (!Enum.IsDefined(programmingStatus))
            throw new ArgumentOutOfRangeException(nameof(programmingStatus));

        // 6MC2DL0B;0, PDF pp. 842–844. The power routine reports an approval, not a voltage.
        var preconditions = await ObserveAsync<IReadOnlyList<ProgrammingBlocker>>(async () =>
        {
            var bytes = await QueryRoutineAsync(0x0203, [], cancellationToken).ConfigureAwait(false);
            return Array.AsReadOnly(bytes.Select(code => new ProgrammingBlocker(code, code switch
            {
                1 => "engine_running",
                5 => "vehicle_moving",
                9 => "ignition_off",
                _ => "unknown_blocker"
            })).ToArray());
        }, cancellationToken).ConfigureAwait(false);

        var power = await ObserveAsync<ProgrammingPower>(async () =>
        {
            var bytes = await QueryRoutineAsync(0x0206, [0, (byte)minutes, (byte)programmingStatus], cancellationToken)
                .ConfigureAwait(false);
            if (bytes.Length != 3 || bytes[0] != 0)
                throw new FormatException("Invalid programming power result length or duration.");
            return new ProgrammingPower(bytes[2], BinaryPrimitives.ReadUInt16BigEndian(bytes), bytes[2] switch
            {
                0 => "charger_required",
                1 => "ok",
                2 => "terminate",
                _ => "unknown"
            });
        }, cancellationToken).ConfigureAwait(false);

        bool blocked = preconditions.Value is { Count: > 0 } || power.Value?.Assessment is "charger_required" or "terminate";
        return new ReadinessReport(preconditions, power, "unavailable", blocked ? "blocked" : "incomplete");
    }

    private Task<Observation<SoftwareVersionKey>> ReadSvkAsync(CancellationToken token) =>
        ReadAsync(0xF101, bytes => SoftwareVersionKey.Read(bytes), token);

    private async Task<Observation<T>> ReadAsync<T>(ushort did, Func<byte[], T> decode, CancellationToken token)
        where T : class
    {
        string? negativeResponse = null;
        var observation = await ObserveAsync<T>(async () =>
        {
            var reading = await readDid(Address, did, token).ConfigureAwait(false);
            if (reading.Ecu != Address || reading.Did != did)
                throw new FormatException("Diagnostic reading did not match the requested ECU and DID.");
            if (reading.Status == "nrc")
            {
                negativeResponse = reading.Nrc;
                return null;
            }
            if (reading.Status != "ok")
                throw new FormatException("Diagnostic reading is unavailable.");
            return decode(Convert.FromHexString(reading.PayloadHex));
        }, token).ConfigureAwait(false);
        return observation with { Nrc = negativeResponse ?? observation.Nrc };
    }

    private async Task<byte[]> QueryRoutineAsync(ushort routine, byte[] options, CancellationToken token, byte target = Address)
    {
        var pdu = new byte[4 + options.Length];
        pdu[0] = 0x31;
        pdu[1] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(pdu.AsSpan(2), routine);
        options.CopyTo(pdu, 4);
        var response = await uds.SendRawAsync(target, pdu, token).ConfigureAwait(false);
        if (response.SourceAddress != target || (response.IsPositive ? response.ResponseSid != 0x71 : response.OriginalSid != 0x31))
            throw new FormatException("Diagnostic response did not match the ECU and routine service.");
        if (!response.IsPositive)
            throw new UdsNegativeResponseException(target, 0x31, response.Nrc ?? Nrc.GeneralReject);
        if (!response.Data.AsSpan().StartsWith(pdu.AsSpan(1, 3)))
            throw new FormatException("Routine response did not echo the start subfunction and routine ID.");
        return response.Data[3..];
    }

    private async Task<Observation<T>> ObserveAsync<T>(Func<Task<T?>> read, CancellationToken token) where T : class
    {
        T? value = null;
        string? nrc = null;
        string status;
        try
        {
            token.ThrowIfCancellationRequested();
            value = await read().ConfigureAwait(false);
            status = value != null ? "ok" : "nrc";
        }
        catch (UdsNegativeResponseException ex)
        {
            status = "nrc";
            nrc = $"0x{(byte)ex.Nrc:X2}";
        }
        catch (TimeoutException) { status = "timeout"; }
        catch (HsfzException) { status = "transport_error"; }
        catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException) { status = "unknown_layout"; }
        return new Observation<T>(status, _clock.GetUtcNow(), value, nrc);
    }

    private static DiagnosticSession DecodeSession(byte[] bytes)
    {
        var decoded = DiagnosticDecoder.Decode(Address, 0xF186, bytes);
        return new DiagnosticSession(bytes[0], decoded.Values["Session"]);
    }

    private static string DecodeManufacturingDate(byte[] bytes) =>
        DiagnosticDecoder.Decode(Address, 0xF18B, bytes).Values["Manufacturing date"];
}
