using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Packages;

namespace BmwCoder.DmeFlasher.Operations;

public enum UpdateScope { CalibrationOnly, FullSoftware }

public sealed record PackageApproval(string Role, string XmlSha256, string BinarySha256, SgbmId Identity);
public sealed record VoltageReading(decimal Volts, DateTimeOffset ObservedAt, string Source);
public sealed record VoltagePolicy(string Source, decimal Minimum, decimal Maximum, int MaximumAgeSeconds);
public sealed record PreflightResult(bool CanStart, IReadOnlyList<string> Blockers);

/// <summary>Profile issued by a qualification authority. This signature is distinct from the firmware signature.</summary>
public sealed class ApprovedUpdateProfile
{
    private const int MaximumManifestBytes = 64 * 1024;
    private readonly ProfileData _profile;
    private ApprovedUpdateProfile(ProfileData profile, string manifestSha256)
    {
        _profile = profile;
        ManifestSha256 = manifestSha256;
    }

    public string ManifestSha256 { get; }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) }
    };

    public static ApprovedUpdateProfile Load(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> signature, RSA authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        if (manifest.Length is <= 0 or > MaximumManifestBytes || authority.KeySize < 2048 ||
            signature.Length != authority.KeySize / 8 ||
            !authority.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("The update manifest is not signed by the configured qualification authority.");

        var profile = JsonSerializer.Deserialize<ProfileData>(manifest, Options);
        if (profile == null || profile.Version != 1 || !Enum.IsDefined(profile.Scope) ||
            !ValidInventory(profile.SourceInventory) || !ValidInventory(profile.DestinationInventory) ||
            profile.Packages is not { Length: > 0 } || profile.Packages.Any(item => item == null ||
                item.Role is not ("btld" or "pst" or "dst") || !ValidDigest(item.XmlSha256) ||
                !ValidDigest(item.BinarySha256) || item.Identity.ProcessClass != (item.Role == "btld" ? 6 : 8) ||
                !profile.DestinationInventory.Contains(item.Identity)) ||
            profile.Packages.GroupBy(item => item.Role).Any(group => group.Count() != 1) ||
            !profile.SourceInventory.Where(id => id.ProcessClass == 1).SequenceEqual(profile.DestinationInventory.Where(id => id.ProcessClass == 1)) ||
            profile.Voltage == null || string.IsNullOrWhiteSpace(profile.Voltage.Source) || profile.Voltage.Minimum <= 0 ||
            profile.Voltage.Maximum <= profile.Voltage.Minimum || profile.Voltage.MaximumAgeSeconds <= 0 ||
            (profile.Scope == UpdateScope.CalibrationOnly && !CalibrationOnly(profile)) ||
            (profile.Scope == UpdateScope.FullSoftware &&
                !(profile.Packages.Any(item => item.Role == "pst") && profile.Packages.Any(item => item.Role == "dst"))))
            throw new FormatException("The signed profile does not describe a supported qualified update.");
        return new ApprovedUpdateProfile(profile with { Packages = profile.Packages.Select(item => item with
        {
            XmlSha256 = item.XmlSha256.ToUpperInvariant(), BinarySha256 = item.BinarySha256.ToUpperInvariant()
        }).ToArray() }, Convert.ToHexString(SHA256.HashData(manifest)));
    }

    public PreflightResult Check(DmeInventory vehicle, IReadOnlyList<SweLayout> packages, ReadinessReport readiness,
        VoltageReading? voltage, VerifiedCodingBackup? backup, string observedVin, DateTimeOffset now)
    {
        var issues = new List<string>();
        if (vehicle.Svk.Value is not { State: 1 } svk || !svk.Entries.SequenceEqual(_profile.SourceInventory))
            issues.Add("source_inventory_mismatch");
        if (!Fresh(vehicle.Svk.ObservedAt, now) || readiness.Preconditions.Status != "ok" ||
            readiness.Preconditions.Value is not { Count: 0 } || !Fresh(readiness.Preconditions.ObservedAt, now))
            issues.Add("preconditions_unconfirmed");
        if (readiness.Power.Value?.Assessment != "ok" || readiness.Power.Status != "ok" || !Fresh(readiness.Power.ObservedAt, now))
            issues.Add("power_approval_missing");
        if (!VoltageAcceptable(voltage, now))
            issues.Add("measured_voltage_unconfirmed");

        if (!MatchesApprovedPackages(packages))
            issues.Add("package_not_approved");
        try { _ = LayoutAudit.Calculate(packages); }
        catch (FormatException) { issues.Add("invalid_combined_layout"); }
        if (backup == null || !backup.MatchesVehicle(observedVin) ||
            !_profile.SourceInventory.Contains(backup.Evidence.Cafd) || !_profile.DestinationInventory.Contains(backup.Evidence.Cafd))
            issues.Add("coding_backup_unconfirmed");

        return new PreflightResult(issues.Count == 0, issues.AsReadOnly());
    }

    internal IReadOnlyList<SgbmId> SourceInventory => _profile.SourceInventory;
    internal IReadOnlyList<SgbmId> DestinationInventory => _profile.DestinationInventory;

    internal bool VoltageAcceptable(VoltageReading? voltage, DateTimeOffset now) =>
        voltage != null && voltage.Source == _profile.Voltage.Source && Fresh(voltage.ObservedAt, now) &&
        voltage.Volts >= _profile.Voltage.Minimum && voltage.Volts <= _profile.Voltage.Maximum;

    public bool MatchesFinalInventory(SoftwareVersionKey svk) =>
        svk.State == 1 && svk.Entries.SequenceEqual(_profile.DestinationInventory);

    internal bool MatchesApprovedPackages(IReadOnlyList<SweLayout> packages) => packages.Count == _profile.Packages.Length &&
        packages.Select(package => new PackageApproval(package.Role, package.XmlSha256, package.BinarySha256, package.Identity))
            .ToHashSet().SetEquals(_profile.Packages);

    internal bool MatchesFirmwareInventory(SoftwareVersionKey svk) => MatchesFinalInventory(svk) ||
        (svk.State == 1 && svk.Entries.SequenceEqual(_profile.DestinationInventory.Where(id => id.ProcessClass != 5)));

    internal bool MatchesSourceInventory(SoftwareVersionKey svk) =>
        svk.State == 1 && svk.Entries.SequenceEqual(_profile.SourceInventory);

    internal bool PermitsCodingRestore(SoftwareVersionKey svk, SgbmId cafd) =>
        _profile.DestinationInventory.Contains(cafd) && MatchesFirmwareInventory(svk);

    private bool Fresh(DateTimeOffset observed, DateTimeOffset now) =>
        observed <= now && now - observed <= TimeSpan.FromSeconds(_profile.Voltage.MaximumAgeSeconds);

    private static bool ValidDigest(string? text) => text is { Length: 64 } && text.All(Uri.IsHexDigit);

    private static bool ValidInventory(SgbmId[]? inventory) => inventory is { Length: > 0 } &&
        inventory.Count(id => id.ProcessClass == 1) == 1 && inventory.Count(id => id.ProcessClass == 6) == 1 &&
        inventory.Count(id => id.ProcessClass == 8) == 2 && inventory.Count(id => id.ProcessClass == 5) == 1;

    private static bool CalibrationOnly(ProfileData profile)
    {
        if (profile.Packages is not [ { Role: "dst" } package ] || profile.SourceInventory.Length != profile.DestinationInventory.Length ||
            profile.DestinationInventory.Count(id => id == package.Identity) != 1)
            return false;
        return profile.SourceInventory.Zip(profile.DestinationInventory).All(pair => pair.First == pair.Second ||
            (pair.First.ProcessClass == 8 && pair.Second == package.Identity));
    }

    private sealed record ProfileData(int Version, UpdateScope Scope, SgbmId[] SourceInventory,
        SgbmId[] DestinationInventory, PackageApproval[] Packages, VoltagePolicy Voltage);
}
