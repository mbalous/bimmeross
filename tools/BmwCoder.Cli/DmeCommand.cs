using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using BmwCoder.Core;
using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.DmeFlasher.Packages;
using BmwCoder.Transport;
using BmwCoder.Uds;

namespace BmwCoder.Cli;

internal static class DmeCommand
{
    private const string Usage = "dme inventory|development-info|readiness|wake --host <gateway IPv4> [--port <port>] [--timeout <ms>]; " +
        "readiness also requires --minutes <1..255> --programming-status <inactive|active|initial|finished>; " +
        "dme package inspect --xml <path> --bin <path>; dme package compare --xml <baseline XML> --bin <baseline BIN> " +
        "--candidate-xml <path> --candidate-bin <path>; dme coding backup --host <gateway IPv4> --out <new file> --key-file <key>; " +
        "dme coding verify --file <backup> --key-file <key>; " +
        "dme coding restore --host <gateway IPv4> [--port <port>] [--timeout <ms>] --manifest <path> --manifest-signature <path> " +
        "--authority-key <PEM public key> --journal <existing journal> --backup <coding backup> --key-file <backup key> " +
        "--auth-keys-xml <authentication-keys.xml> --active-bootloader-id <id> [--key-bootloader-id <id>]; " +
        "dme security-access unlock --host <gateway IPv4> [--port <port>] [--timeout <ms>] --level <coding|programming> " +
        "--auth-keys-xml <authentication-keys.xml> --active-bootloader-id <id> [--key-bootloader-id <id>]; " +
        "dme operation report --file <journal>; dme capabilities";

    public static async Task<int> RunAsync(string[] args)
    {
        string command = "dme";
        try
        {
            string mode = args.FirstOrDefault()?.ToLowerInvariant() ?? string.Empty;
            if (mode is "help" or "--help" or "-h")
            {
                Console.WriteLine(JsonEnvelope.Ok(command, new { usage = Usage, maintenance = MaintenanceArguments.CommandUsage }));
                return 0;
            }
            if (mode == "package" && args.Length >= 2)
            {
                string packageAction = args[1].ToLowerInvariant();
                command = $"dme package {packageAction}";
                object result = packageAction switch
                {
                    "inspect" => Inspect(ParseOptions(args[2..], "--xml", "--bin")),
                    "compare" => Compare(ParseOptions(args[2..], "--xml", "--bin", "--candidate-xml", "--candidate-bin")),
                    _ => throw new CliUsageException(Usage)
                };
                Console.WriteLine(JsonEnvelope.Ok(command, result));
                return 0;
            }

            if (mode == "capabilities" && args.Length == 1)
            {
                Console.WriteLine(JsonEnvelope.Ok("dme capabilities", new
                {
                    available = new[] { "svk", "active_session", "manufacturing_date", "programming_preconditions",
                        "development_info", "programming_power", "fem_wake", "package_inspect", "package_compare", "coding_backup",
                        "coding_backup_verify", "coding_restore", "security_access_unlock", "operation_report" },
                    bench_qualified = false,
                    maintenance = new[] { "energy_mode", "extended_operating_mode", "dtc_setting", "communication_control",
                        "programming_fingerprint", "vin_maintenance", "hard_reset", "clear_dtc", "clear_secondary_fault_memory" },
                    library_components = new[] { "signed_preflight", "authorized_update_coordinator", "firmware_evidence",
                        "authorized_coding_restore", "authorized_programming_access", "module_cleanup" },
                    pending_v1 = new[] { "live_programming", "live_signing", "bench_qualification" }
                }));
                return 0;
            }

            if (mode == "operation" && args.ElementAtOrDefault(1) == "report")
            {
                command = "dme operation report";
                var reportOptions = ParseOptions(args[2..], "--file");
                var report = OperationJournal.Read(Require(reportOptions, "--file"));
                return WriteResult(command, new
                {
                    report.OperationId, report.PackageSha256, report.Revision, report.UpdatedAt, report.Status,
                    firmware = OutcomeName(report.Evidence.Firmware), coding = OutcomeName(report.Evidence.Coding),
                    dme_cleanup = OutcomeName(report.Evidence.DmeCleanup), ekps_cleanup = OutcomeName(report.Evidence.EkpsCleanup),
                    final_verification = report.Evidence.FinalVerification is { } final ? OutcomeName(final) : null,
                    current_vehicle_state_verified = false
                }, !report.Evidence.RequiresRecovery, report.Status);
            }

            bool codingBackup = mode == "coding" && args.ElementAtOrDefault(1) == "backup";
            bool maintenance = mode == "maintenance";
            if (mode == "coding" && args.ElementAtOrDefault(1) == "verify")
            {
                command = "dme coding verify";
                var verify = ParseOptions(args[2..], "--file", "--key-file");
                var evidence = WithKey(Require(verify, "--key-file"), key => CodingBackup.Verify(Require(verify, "--file"), key));
                return WriteResult(command, evidence, complete: true, "ok");
            }
            if (mode == "coding" && args.ElementAtOrDefault(1) == "restore")
            {
                command = "dme coding restore";
                return await CodingRestoreAsync(args[2..]).ConfigureAwait(false);
            }
            if (mode == "security-access" && args.ElementAtOrDefault(1) == "unlock")
            {
                command = "dme security-access unlock";
                return await SecurityAccessUnlockAsync(args[2..]).ConfigureAwait(false);
            }
            if (mode is not ("inventory" or "development-info" or "readiness" or "wake") && !codingBackup && !maintenance)
                throw new CliUsageException(Usage);
            command = codingBackup ? "dme coding backup" : $"dme {mode}";
            string? action = maintenance ? args.ElementAtOrDefault(1) : null;
            if (maintenance && action == null)
                throw new CliUsageException(MaintenanceArguments.CommandUsage);

            string[] common = ["--host", "--port", "--timeout"];
            var options = ParseOptions(codingBackup || maintenance ? args[2..] : args[1..], mode switch
            {
                "readiness" => [.. common, "--minutes", "--programming-status"],
                "coding" => [.. common, "--out", "--key-file"],
                "maintenance" => [.. common, "--profile", "--journal", "--confirm", "--target", "--setting", "--fingerprint-file", "--bench"],
                _ => common
            });
            if (!IPAddress.TryParse(Require(options, "--host"), out var address) ||
                address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.Broadcast))
                throw new CliUsageException("--host must be a selected gateway IPv4 address.");
            int port = Number(options, "--port", 6801, 1, 65535);
            int timeout = Number(options, "--timeout", 5000, 100, 120000);
            int minutes = 0;
            ProgrammingStatus status = ProgrammingStatus.Inactive;
            if (mode == "readiness")
            {
                minutes = Number(options, "--minutes", null, 1, 255);
                status = Require(options, "--programming-status").ToLowerInvariant() switch
                {
                    "inactive" => ProgrammingStatus.Inactive,
                    "active" => ProgrammingStatus.Active,
                    "initial" => ProgrammingStatus.Initial,
                    "finished" => ProgrammingStatus.Finished,
                    _ => throw new CliUsageException("Unknown --programming-status (expected inactive, active, initial or finished).")
                };
            }

            using var maintenanceArgs = maintenance ? MaintenanceArguments.Parse(action!, options) : null;
            byte[]? backupKey = null;
            string? backupPath = null;
            if (codingBackup)
            {
                backupPath = Require(options, "--out");
                if (File.Exists(backupPath))
                    throw new CliUsageException("--out must name a new file.");
                backupKey = ReadKey(Require(options, "--key-file"));
            }
            using var cancel = new CancellationTokenSource();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
            budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(60_000L, timeout * 4L)));
            var token = budget.Token;
            ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
            Console.CancelKeyPress += handler;
            try
            {
                var responseWindow = TimeSpan.FromMilliseconds(timeout);
                var connection = new HsfzConnection { Timeout = responseWindow * 3 };
                var uds = new PacedUdsClient(new UdsClient(connection, responseWindow: responseWindow), Program.MinRequestGapMs);
                using var session = new CodingSession(connection, uds);
                await session.ConnectAsync(address.ToString(), port, token).ConfigureAwait(false);
                if (maintenanceArgs != null)
                {
                    async Task ReconnectAsync(CancellationToken cancellation)
                    {
                        connection.Close();
                        await session.ConnectAsync(address.ToString(), port, cancellation).ConfigureAwait(false);
                    }
                    var service = new MaintenanceService(uds, connection, ReconnectAsync);
                    var result = await service.RunAsync(maintenanceArgs.Profile, maintenanceArgs.Request,
                        maintenanceArgs.Journal, token).ConfigureAwait(false);
                    return WriteResult(command, result, result.Status == "complete", result.Status);
                }
                if (backupKey != null)
                {
                    var result = await CodingBackup.CreateAsync(backupPath!, backupKey, session.ReadDiagnosticDidAsync, token)
                        .ConfigureAwait(false);
                    return WriteResult(command, result, complete: true, "ok");
                }
                var diagnostics = new DmeDiagnostics(session.ReadDiagnosticDidAsync, uds);
                if (mode == "readiness")
                {
                    var result = await diagnostics.ReadReadinessAsync(minutes, status, token).ConfigureAwait(false);
                    return WriteResult(command, result, result.Status == "checks_passed", result.Status);
                }
                if (mode == "development-info")
                {
                    var result = await diagnostics.ReadDevelopmentInfoAsync(token).ConfigureAwait(false);
                    return WriteResult(command, result, result.Complete, "incomplete");
                }
                if (mode == "wake")
                {
                    var result = await diagnostics.WakeFemAsync(token).ConfigureAwait(false);
                    return WriteResult(command, new
                    {
                        ecu = $"0x{DmeDiagnostics.FemAddress:X2}",
                        routine = $"0x{DmeDiagnostics.FemWakeRoutine:X4}",
                        result
                    }, result.Status == "ok", result.Status);
                }

                var inventory = await diagnostics.ReadInventoryAsync(token).ConfigureAwait(false);
                return WriteResult(command, inventory, inventory.Complete, "incomplete");
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested && budget.IsCancellationRequested)
            {
                return Error(command, "TIMEOUT", "The DME command exceeded its overall time budget.");
            }
            finally
            {
                Console.CancelKeyPress -= handler;
                if (backupKey != null)
                    CryptographicOperations.ZeroMemory(backupKey);
            }
        }
        catch (CliUsageException ex) { return Error(command, "USAGE", ex.Message, 2); }
        catch (OperationCanceledException) { return Error(command, "CANCELLED", "Command cancelled."); }
        catch (TimeoutException) { return Error(command, "TIMEOUT", "The gateway did not respond in time."); }
        catch (HsfzException) { return Error(command, "TRANSPORT", "Could not communicate with the selected gateway."); }
        catch (UdsNegativeResponseException ex) { return Error(command, "UDS_NRC", $"ECU 0x{ex.TargetAddress:X2} returned NRC 0x{(byte)ex.Nrc:X2}."); }
        catch (InvalidOperationException ex) when (command == "dme maintenance") { return Error(command, "MAINTENANCE_BLOCKED", ex.Message); }
        catch (InvalidOperationException ex) when (command == "dme coding restore") { return Error(command, "CODING_RESTORE_BLOCKED", ex.Message); }
        catch (InvalidOperationException ex) when (command == "dme security-access unlock") { return Error(command, "SECURITY_ACCESS_BLOCKED", ex.Message); }
        catch (ArgumentException) when (command == "dme maintenance") { return Error(command, "INVALID_MAINTENANCE", "Invalid maintenance request or profile.", 2); }
        catch (FormatException ex)
        {
            string code = command switch
            {
                "dme operation report" => "INVALID_JOURNAL",
                "dme coding backup" or "dme coding verify" or "dme coding restore" or "dme security-access unlock" => "INVALID_CODING",
                "dme maintenance" => "INVALID_MAINTENANCE",
                _ => "INVALID_PACKAGE"
            };
            return Error(command, code, ex.Message);
        }
        catch (CryptographicException)
        {
            return Error(command, "CODING_AUTHENTICATION", command switch
            {
                "dme coding restore" => "Could not authenticate the update manifest, authority key or coding backup.",
                "dme security-access unlock" => "Could not decrypt the key material in the authentication-keys XML.",
                _ => "Could not authenticate the coding backup with the supplied key."
            });
        }
        catch (JsonException) { return Error(command, "INVALID_PROFILE", "The maintenance profile is malformed or contains an unsupported field."); }
        catch (XmlException ex) { return Error(command, "INVALID_PACKAGE", $"Invalid XML at line {ex.LineNumber}."); }
        catch (ArgumentException ex) when (command is "dme coding restore" or "dme security-access unlock") { return Error(command, "INVALID_CODING", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Error(command, "IO", "Could not read or write the requested files.");
        }
    }

    private static object Inspect(Dictionary<string, string> options)
    {
        var layout = OpenPackage(options, "");
        return new { layout, audit = LayoutAudit.Calculate([layout]), authenticity = "not_verified", compatibility = "not_verified" };
    }

    private static object Compare(Dictionary<string, string> options) =>
        PackageComparison.Compare(OpenPackage(options, ""), OpenPackage(options, "candidate-"));

    private static SweLayout OpenPackage(Dictionary<string, string> options, string prefix) =>
        SweLayoutReader.ReadFiles(Require(options, $"--{prefix}xml"), Require(options, $"--{prefix}bin"));

    private static async Task<int> CodingRestoreAsync(string[] args)
    {
        const string command = "dme coding restore";
        var options = ParseOptions(args, "--host", "--port", "--timeout", "--manifest", "--manifest-signature",
            "--authority-key", "--journal", "--backup", "--key-file", "--auth-keys-xml",
            "--active-bootloader-id", "--key-bootloader-id");
        if (!IPAddress.TryParse(Require(options, "--host"), out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.Broadcast))
            throw new CliUsageException("--host must be a selected gateway IPv4 address.");
        int port = Number(options, "--port", 6801, 1, 65535);
        int timeout = Number(options, "--timeout", 5000, 100, 120000);

        byte[] manifest = File.ReadAllBytes(Require(options, "--manifest"));
        byte[] signature = File.ReadAllBytes(Require(options, "--manifest-signature"));
        using var authority = RSA.Create();
        authority.ImportFromPem(File.ReadAllText(Require(options, "--authority-key")));
        var profile = ApprovedUpdateProfile.Load(manifest, signature, authority);

        string journalPath = Require(options, "--journal");
        string backupPath = Require(options, "--backup");
        string authKeysXmlPath = Require(options, "--auth-keys-xml");
        string activeBootloaderId = Require(options, "--active-bootloader-id");
        string? keyBootloaderId = options.GetValueOrDefault("--key-bootloader-id");
        byte[] backupKey = ReadKey(Require(options, "--key-file"));

        using var cancel = new CancellationTokenSource();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(60_000L, timeout * 4L)));
        var token = budget.Token;
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            var responseWindow = TimeSpan.FromMilliseconds(timeout);
            var connection = new HsfzConnection { Timeout = responseWindow * 3 };
            var uds = new PacedUdsClient(new UdsClient(connection, responseWindow: responseWindow), Program.MinRequestGapMs);
            using var session = new CodingSession(connection, uds);
            await session.ConnectAsync(address.ToString(), port, token).ConfigureAwait(false);

            var keyProvider = new XmlSecurityAccessKeyProvider(authKeysXmlPath, activeBootloaderId, keyBootloaderId);
            var securityClient = new SecurityAccessClient(uds, keyProvider);
            var authorization = new SecurityAccessCodingAuthorization(securityClient);
            var restore = new CodingRestore(uds, authorization);

            var report = await restore.RestoreAsync(profile, journalPath, backupPath, backupKey, token).ConfigureAwait(false);
            return WriteResult(command, new
            {
                report.OperationId, report.PackageSha256, report.Revision, report.UpdatedAt, report.Status,
                coding = OutcomeName(report.Evidence.Coding)
            }, report.Evidence.Coding == OperationOutcome.Confirmed, report.Status);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return Error(command, "TIMEOUT", "The DME command exceeded its overall time budget.");
        }
        finally
        {
            Console.CancelKeyPress -= handler;
            CryptographicOperations.ZeroMemory(backupKey);
        }
    }

    private static async Task<int> SecurityAccessUnlockAsync(string[] args)
    {
        const string command = "dme security-access unlock";
        var options = ParseOptions(args, "--host", "--port", "--timeout", "--level", "--auth-keys-xml",
            "--active-bootloader-id", "--key-bootloader-id");
        if (!IPAddress.TryParse(Require(options, "--host"), out var address) ||
            address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.Broadcast))
            throw new CliUsageException("--host must be a selected gateway IPv4 address.");
        int port = Number(options, "--port", 6801, 1, 65535);
        int timeout = Number(options, "--timeout", 5000, 100, 120000);
        SecurityAccessLevel level = Require(options, "--level").ToLowerInvariant() switch
        {
            "coding" => SecurityAccessLevel.Coding,
            "programming" => SecurityAccessLevel.Programming,
            _ => throw new CliUsageException("--level must be coding or programming.")
        };
        string authKeysXmlPath = Require(options, "--auth-keys-xml");
        string activeBootloaderId = Require(options, "--active-bootloader-id");
        string? keyBootloaderId = options.GetValueOrDefault("--key-bootloader-id");

        using var cancel = new CancellationTokenSource();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Max(60_000L, timeout * 4L)));
        var token = budget.Token;
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancel.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            var responseWindow = TimeSpan.FromMilliseconds(timeout);
            var connection = new HsfzConnection { Timeout = responseWindow * 3 };
            var uds = new PacedUdsClient(new UdsClient(connection, responseWindow: responseWindow), Program.MinRequestGapMs);
            using var session = new CodingSession(connection, uds);
            await session.ConnectAsync(address.ToString(), port, token).ConfigureAwait(false);

            var keyProvider = new XmlSecurityAccessKeyProvider(authKeysXmlPath, activeBootloaderId, keyBootloaderId);
            var securityClient = new SecurityAccessClient(uds, keyProvider);
            await securityClient.UnlockAsync(level, token).ConfigureAwait(false);

            return WriteResult(command, new { level = level.ToString().ToLowerInvariant(), unlocked = true }, complete: true, "ok");
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return Error(command, "TIMEOUT", "The DME command exceeded its overall time budget.");
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }

    private static byte[] ReadKey(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length != CodingBackup.KeySize)
            throw new CliUsageException("--key-file must contain exactly 32 raw key bytes.");
        var key = new byte[CodingBackup.KeySize];
        try
        {
            stream.ReadExactly(key);
            if (stream.ReadByte() == -1)
                return key;
            throw new CliUsageException("--key-file length changed while reading it.");
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private static T WithKey<T>(string path, Func<byte[], T> action)
    {
        var key = ReadKey(path);
        try { return action(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static int WriteResult(string command, object result, bool complete, string status)
    {
        var error = complete ? null : new JsonEnvelope.ErrorBody(status.ToUpperInvariant(), "See the individual check results.", null);
        Console.WriteLine(JsonEnvelope.Serialize(new JsonEnvelope.Envelope(JsonEnvelope.Schema, command, complete,
            DateTime.UtcNow, result, [], error)));
        return complete ? 0 : 1;
    }

    private static Dictionary<string, string> ParseOptions(string[] args, params string[] permitted)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i += 2)
        {
            string option = args[i];
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !permitted.Contains(option) || !options.TryAdd(option, args[i + 1]))
                throw new CliUsageException($"Unexpected, incomplete or duplicate option: {option}. {Usage}");
        }
        return options;
    }

    internal static string Require(Dictionary<string, string> options, string key) =>
        options.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new CliUsageException($"{key} is required.");

    private static int Number(Dictionary<string, string> options, string key, int? fallback, int minimum, int maximum)
    {
        if (!options.ContainsKey(key) && fallback.HasValue)
            return fallback.Value;
        if (int.TryParse(Require(options, key), NumberStyles.None, CultureInfo.InvariantCulture, out int result) &&
            result >= minimum && result <= maximum)
            return result;
        throw new CliUsageException($"{key} must be an integer between {minimum} and {maximum}.");
    }

    private static int Error(string command, string code, string message, int exitCode = 1)
    {
        Console.Error.WriteLine(JsonEnvelope.Fail(command, code, message));
        return exitCode;
    }

    private static string OutcomeName(OperationOutcome outcome) => outcome.ToString().ToLowerInvariant();
}
