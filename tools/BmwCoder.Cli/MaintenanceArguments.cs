using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Operations;

namespace BmwCoder.Cli;

internal sealed class MaintenanceArguments(MaintenanceRequest request, MaintenanceProfile profile, string journal) : IDisposable
{
    public const string CommandUsage = "dme maintenance <energy-mode|operating-mode|dtc-logging|communication|fingerprint|vin|reset|clear-faults|clear-secondary-faults> " +
        "--host <gateway IPv4> --profile <JSON> --journal <new file> --confirm <action> " +
        "[--target <12|17>] [--setting <hex byte>] [--fingerprint-file <13-byte record>] [--bench yes]";

    public MaintenanceRequest Request { get; } = request;
    public MaintenanceProfile Profile { get; } = profile;
    public string Journal { get; } = journal;

    private static readonly JsonSerializerOptions ProfileJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static MaintenanceArguments Parse(string action, Dictionary<string, string> options)
    {
        var type = action switch
        {
            "energy-mode" => MaintenanceAction.EnergyMode,
            "operating-mode" => MaintenanceAction.OperatingMode,
            "dtc-logging" => MaintenanceAction.DtcLogging,
            "communication" => MaintenanceAction.Communication,
            "fingerprint" => MaintenanceAction.Fingerprint,
            "vin" => MaintenanceAction.Vin,
            "reset" => MaintenanceAction.HardReset,
            "clear-faults" => MaintenanceAction.ClearFaults,
            "clear-secondary-faults" => MaintenanceAction.ClearSecondaryFaults,
            _ => throw new CliUsageException(CommandUsage)
        };
        if (DmeCommand.Require(options, "--confirm") != action)
            throw new CliUsageException("--confirm must match the selected maintenance action exactly.");
        if (type == MaintenanceAction.Communication && options.GetValueOrDefault("--bench") != "yes")
            throw new CliUsageException("Communication controls require an isolated stationary bench. Use --bench yes to acknowledge that setup.");

        bool functional = type is MaintenanceAction.ClearFaults or MaintenanceAction.ClearSecondaryFaults;
        if (functional && options.ContainsKey("--target"))
            throw new CliUsageException("Functional clearing uses the profile's complete expected responder set, not --target.");
        byte target = functional ? MaintenanceService.Functional : options.TryGetValue("--target", out string? address)
            ? CliArgs.ParseByte(address, "--target") : MaintenanceService.Dme;
        byte? setting = options.TryGetValue("--setting", out string? number) ? CliArgs.ParseByte(number, "--setting") : null;
        bool hasSetting = type is MaintenanceAction.EnergyMode or MaintenanceAction.OperatingMode or
            MaintenanceAction.DtcLogging or MaintenanceAction.Communication;
        if (hasSetting != setting.HasValue)
            throw new CliUsageException(hasSetting ? "This operation requires --setting." : "This operation does not accept --setting.");
        if (options.ContainsKey("--fingerprint-file") && type != MaintenanceAction.Fingerprint)
            throw new CliUsageException("--fingerprint-file applies only to the fingerprint action.");

        var profile = ReadProfile(DmeCommand.Require(options, "--profile"));
        string path = DmeCommand.Require(options, "--journal");
        if (File.Exists(path))
            throw new CliUsageException("--journal must name a new file.");
        byte[]? fingerprint = type == MaintenanceAction.Fingerprint ?
            ReadFingerprint(DmeCommand.Require(options, "--fingerprint-file")) : null;
        return new MaintenanceArguments(new MaintenanceRequest(type, target, setting, fingerprint), profile, path);
    }

    private static MaintenanceProfile ReadProfile(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 65_536)
            throw new CliUsageException("Invalid maintenance profile file size.");
        var contents = new byte[(int)file.Length];
        file.ReadExactly(contents);
        var profile = JsonSerializer.Deserialize<ProfileInput>(contents, ProfileJson);
        if (profile?.Targets is not { Length: > 0 } || string.IsNullOrEmpty(profile.ExpectedVin))
            throw new CliUsageException("The maintenance profile requires expected_vin and a nonempty targets list.");

        var targets = profile.Targets.Select(input =>
        {
            if (input?.Inventory is not { Length: > 0 } || string.IsNullOrEmpty(input.Address))
                throw new CliUsageException("Each target requires a hex address and a nonempty inventory.");
            return new MaintenanceTarget(CliArgs.ParseByte(input.Address, "profile address"),
                input.Inventory.Select(encoded => SgbmId.Read(Convert.FromHexString(encoded ?? ""))).ToArray(), input.Readbacks);
        }).ToArray();
        return new MaintenanceProfile(profile.ExpectedVin, targets);
    }

    private static byte[] ReadFingerprint(string path)
    {
        using var file = File.OpenRead(path);
        if (file.Length != 13)
            throw new CliUsageException("The fingerprint must be a 13-byte authorized tester record.");
        var bytes = new byte[13];
        file.ReadExactly(bytes);
        return bytes;
    }

    public void Dispose()
    {
        if (Request.Fingerprint is { } fingerprint)
            CryptographicOperations.ZeroMemory(fingerprint);
    }

    private sealed record ProfileInput(string? ExpectedVin, TargetInput[]? Targets);
    private sealed record TargetInput(string? Address, string[]? Inventory, MaintenanceReadbacks? Readbacks);
}
