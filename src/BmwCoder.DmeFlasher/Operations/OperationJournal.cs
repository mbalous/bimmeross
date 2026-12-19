using System.Text.Json;
using System.Text.Json.Serialization;

namespace BmwCoder.DmeFlasher.Operations;

public enum OperationOutcome { Pending, Confirmed, Failed }
public enum CleanupModule { Dme, Ekps }

public sealed record OperationEvidence(OperationOutcome Firmware, OperationOutcome Coding, OperationOutcome DmeCleanup,
    OperationOutcome EkpsCleanup)
{
    public OperationOutcome? FinalVerification { get; init; }

    /// <summary>Set only once a recovery attempt has started; null for operations that never needed one.</summary>
    public OperationOutcome? Recovery { get; init; }

    public bool RequiresRecovery => Firmware != OperationOutcome.Confirmed || Coding != OperationOutcome.Confirmed ||
        DmeCleanup != OperationOutcome.Confirmed || EkpsCleanup != OperationOutcome.Confirmed ||
        FinalVerification is OperationOutcome.Pending or OperationOutcome.Failed ||
        Recovery is OperationOutcome.Pending or OperationOutcome.Failed;
}

public sealed record OperationReport(Guid OperationId, Guid VehicleReference, string PackageSha256, long Revision,
    DateTimeOffset UpdatedAt, OperationEvidence Evidence)
{
    public string Status => Evidence.RequiresRecovery ? "recovery_required" : "complete";
    public string? CodingBackupSha256 { get; init; }
}

/// <summary>Persists pre-operation obligations and independently confirmed outcomes. Stores no vehicle identifiers or payloads.</summary>
public static class OperationJournal
{
    private const int Version = 1;
    private const int MaximumSize = 4096;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) },
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static OperationReport Start(string path, Guid vehicleReference, string packageSha256) =>
        Start(path, vehicleReference, packageSha256, codingBackupSha256: null);

    internal static OperationReport Start(string path, Guid vehicleReference, string packageSha256, string? codingBackupSha256)
    {
        var pending = new OperationEvidence(OperationOutcome.Pending, OperationOutcome.Pending, OperationOutcome.Pending,
            OperationOutcome.Pending) { FinalVerification = codingBackupSha256 == null ? null : OperationOutcome.Pending };
        var record = new JournalRecord(Version, Guid.NewGuid(), vehicleReference, packageSha256, 0, DateTimeOffset.UtcNow, pending,
            codingBackupSha256);
        path = Path.GetFullPath(path);
        Validate(record);
        Persist(path, record, overwrite: false);
        return Report(record);
    }

    public static OperationReport Read(string path) => Report(ReadRecord(path));

    public static OperationReport RecordFirmware(string path, OperationReport prior, OperationOutcome outcome) =>
        Update(path, prior, evidence => evidence with { Firmware = outcome });

    public static OperationReport RecordCoding(string path, OperationReport prior, OperationOutcome outcome) =>
        Update(path, prior, evidence => evidence with { Coding = outcome });

    internal static OperationReport RecordFinalVerification(string path, OperationReport prior, OperationOutcome outcome) =>
        Update(path, prior, evidence => evidence with { FinalVerification = outcome });

    internal static OperationReport RecordRecovery(string path, OperationReport prior, OperationOutcome outcome) =>
        Update(path, prior, evidence => evidence with { Recovery = outcome });

    public static OperationReport RecordCleanup(string path, OperationReport prior, CleanupModule module, OperationOutcome outcome) =>
        Update(path, prior, evidence => module switch
        {
            CleanupModule.Dme => evidence with { DmeCleanup = outcome },
            CleanupModule.Ekps => evidence with { EkpsCleanup = outcome },
            _ => throw new ArgumentOutOfRangeException(nameof(module))
        });

    private static OperationReport Update(string path, OperationReport prior, Func<OperationEvidence, OperationEvidence> change)
    {
        path = Path.GetFullPath(path);
        // A separate lease remains valid while the journal file is atomically replaced.
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = ReadRecord(path);
        if (current.OperationId != prior.OperationId || current.VehicleReference != prior.VehicleReference ||
            current.PackageSha256 != prior.PackageSha256 || current.CodingBackupSha256 != prior.CodingBackupSha256 ||
            current.Revision != prior.Revision)
            throw new InvalidOperationException("The operation journal no longer matches the observed revision.");

        var next = current with
        {
            Revision = checked(current.Revision + 1),
            UpdatedAt = DateTimeOffset.UtcNow,
            Evidence = change(current.Evidence)
        };
        Validate(next);
        Persist(path, next, overwrite: true);
        return Report(next);
    }

    private static JournalRecord ReadRecord(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length is <= 0 or > MaximumSize)
            throw new FormatException("The operation journal has an unsupported size.");
        var data = new byte[(int)file.Length];
        file.ReadExactly(data);
        if (file.ReadByte() != -1)
            throw new FormatException("The operation journal changed while being read.");
        try
        {
            var record = JsonSerializer.Deserialize<JournalRecord>(data, JsonOptions)
                ?? throw new FormatException("The operation journal is empty.");
            Validate(record);
            return record;
        }
        catch (JsonException ex)
        {
            throw new FormatException("Malformed or unsupported operation journal.", ex);
        }
    }

    private static void Validate(JournalRecord record)
    {
        if (record.Version != Version || record.OperationId == Guid.Empty || record.VehicleReference == Guid.Empty ||
            record.PackageSha256 is not { Length: 64 } || !record.PackageSha256.All(Uri.IsHexDigit) || record.Revision < 0 ||
            record.UpdatedAt == default || record.Evidence == null || !Enum.IsDefined(record.Evidence.Firmware) ||
            !Enum.IsDefined(record.Evidence.Coding) || !Enum.IsDefined(record.Evidence.DmeCleanup) ||
            !Enum.IsDefined(record.Evidence.EkpsCleanup) ||
            (record.Evidence.FinalVerification is { } final && !Enum.IsDefined(final)) ||
            (record.Evidence.Recovery is { } recovery && !Enum.IsDefined(recovery)) ||
            (record.CodingBackupSha256 is { } digest && (digest.Length != 64 || !digest.All(Uri.IsHexDigit) ||
                record.Evidence.FinalVerification == null)))
            throw new FormatException("Invalid operation journal identity or outcome.");
    }

    private static OperationReport Report(JournalRecord record) => new(record.OperationId, record.VehicleReference,
        record.PackageSha256, record.Revision, record.UpdatedAt, record.Evidence)
        { CodingBackupSha256 = record.CodingBackupSha256 };

    private static void Persist(string path, JournalRecord record, bool overwrite)
    {
        string temporary = Path.Combine(Path.GetDirectoryName(path)!, $".bmwcoder-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, record, JsonOptions);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record JournalRecord(int Version, Guid OperationId, Guid VehicleReference, string PackageSha256,
        long Revision, DateTimeOffset UpdatedAt, OperationEvidence Evidence, string? CodingBackupSha256);
}
