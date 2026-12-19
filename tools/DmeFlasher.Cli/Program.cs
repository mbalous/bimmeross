using System.CommandLine;
using System.CommandLine.Completions;
using System.CommandLine.Invocation;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using BmwCoder.Cli;

namespace DmeFlasher.Cli;

/// <summary>
/// `dmeflasher`: System.CommandLine front end for the DmeFlasher library's diagnostic and maintenance commands.
/// Parsing, help and shell completion (including the `[suggest]` directive used by dotnet-suggest) come from
/// System.CommandLine. Execution and the `bmwcoder/1` JSON envelopes are the existing BmwCoder.Cli DME handlers.
/// </summary>
public static class Program
{
    public static Task<int> Main(string[] args) => Invoke(BuildRoot(), args);

    internal static async Task<int> Invoke(RootCommand root, string[] args)
    {
        var parsed = root.Parse(args);
        // Keep the CLI's machine-readable contract for usage errors, but let help, version and [suggest] pass through.
        if (parsed.Action is ParseErrorAction)
        {
            Console.Error.WriteLine(JsonEnvelope.Fail("dmeflasher", "USAGE", string.Join(" ", parsed.Errors.Select(e => e.Message))));
            return 2;
        }
        return await parsed.InvokeAsync().ConfigureAwait(false);
    }

    internal static RootCommand BuildRoot()
    {
        var root = new RootCommand("Read, back up and maintain a BMW DME (MEVD17.2.G) over ENET. Output is bmwcoder/1 JSON.");
        // dotnet-suggest asks the app for completions through this directive.
        if (!root.Directives.Any(directive => directive is SuggestDirective))
            root.Directives.Add(new SuggestDirective());

        foreach (string name in new[] { "inventory", "development-info", "wake" })
            root.Add(Leaf(name, name switch
            {
                "inventory" => "Read the SVK, active session and manufacturing date.",
                "development-info" => "Read SWE development info.",
                _ => "Wake the FEM so the DME can be reached."
            }, [name], Connection()));

        var readiness = Connection();
        readiness.Add(Int("--minutes", "Estimated programming time in minutes.", 1, 255, required: true));
        readiness.Add(Text("--programming-status", "Programming status to check against.", required: true,
            choices: ["inactive", "active", "initial", "finished"]));
        root.Add(Leaf("readiness", "Check programming preconditions and power.", ["readiness"], readiness));

        var package = new Command("package", "Inspect or compare SWE packages offline.");
        package.Add(Leaf("inspect", "Validate a package's XML and BIN layout.", ["package", "inspect"],
            [Path("--xml", "Package XML.", true), Path("--bin", "Package BIN.", true)]));
        package.Add(Leaf("compare", "Compare a baseline package with a candidate.", ["package", "compare"],
        [
            Path("--xml", "Baseline XML.", true), Path("--bin", "Baseline BIN.", true),
            Path("--candidate-xml", "Candidate XML.", true), Path("--candidate-bin", "Candidate BIN.", true)
        ]));
        root.Add(package);

        var coding = new Command("coding", "Back up, verify or restore coding.");
        coding.Add(Leaf("backup", "Create an encrypted coding backup.", ["coding", "backup"],
            [.. Connection(), Path("--out", "New backup file; must not exist.", true), Path("--key-file", "Backup key file.", true)]));
        coding.Add(Leaf("verify", "Authenticate an existing coding backup.", ["coding", "verify"],
            [Path("--file", "Backup file.", true), Path("--key-file", "Backup key file.", true)]));
        coding.Add(Leaf("restore", "Restore coding after a verified update.", ["coding", "restore"],
        [
            .. Connection(), Path("--manifest", "Signed update manifest.", true),
            Path("--manifest-signature", "Manifest signature.", true), Path("--authority-key", "Authority PEM public key.", true),
            Path("--journal", "Existing operation journal.", true), Path("--backup", "Coding backup.", true),
            Path("--key-file", "Backup key file.", true), Path("--auth-keys-xml", "authentication-keys.xml.", true),
            Text("--active-bootloader-id", "Active bootloader id.", true), Text("--key-bootloader-id", "Key bootloader id.")
        ]));
        root.Add(coding);

        var security = new Command("security-access", "Vendor-authorized security access.");
        security.Add(Leaf("unlock", "Unlock the coding or programming level.", ["security-access", "unlock"],
        [
            .. Connection(), Text("--level", "Access level.", true, choices: ["coding", "programming"]),
            Path("--auth-keys-xml", "authentication-keys.xml.", true), Text("--active-bootloader-id", "Active bootloader id.", true),
            Text("--key-bootloader-id", "Key bootloader id.")
        ]));
        root.Add(security);

        var operation = new Command("operation", "Inspect an operation journal.");
        operation.Add(Leaf("report", "Report journal outcomes. Does not verify the vehicle.", ["operation", "report"],
            [Path("--file", "Operation journal.", true)]));
        root.Add(operation);

        root.Add(Leaf("capabilities", "List implemented and pending capabilities.", ["capabilities"], []));
        root.Add(Maintenance());
        return root;
    }

    private static Command Maintenance()
    {
        var maintenance = new Command("maintenance", "Run one documented maintenance action. Each requires --confirm <action>.");
        (string Name, string Help, bool Setting, bool Target, bool Fingerprint)[] actions =
        [
            ("energy-mode", "Select or exit a flash energy mode.", true, true, false),
            ("operating-mode", "Set the extended operating mode.", true, true, false),
            ("dtc-logging", "Control DTC logging.", true, true, false),
            ("communication", "Restrict normal communication.", true, true, false),
            ("fingerprint", "Write the programming fingerprint.", false, true, true),
            ("vin", "Write the VIN.", false, true, false),
            ("reset", "Hard-reset a module.", false, true, false),
            ("clear-faults", "Clear faults functionally.", false, false, false),
            ("clear-secondary-faults", "Clear secondary fault memory functionally.", false, false, false)
        ];
        foreach (var action in actions)
        {
            var options = Connection();
            options.Add(Path("--profile", "Qualified vehicle profile JSON.", true));
            options.Add(Path("--journal", "New journal file.", true));
            options.Add(Text("--confirm", $"Must equal '{action.Name}'.", true, choices: [action.Name]));
            if (action.Target)
                options.Add(Text("--target", "Module address.", choices: ["12", "17"]));
            if (action.Setting)
                options.Add(Text("--setting", "Setting as a hex byte.", true));
            if (action.Fingerprint)
                options.Add(Path("--fingerprint-file", "13-byte tester record.", true));
            options.Add(Text("--bench", "Bench acknowledgement.", choices: ["yes"]));
            maintenance.Add(Leaf(action.Name, action.Help, ["maintenance", action.Name], options));
        }
        return maintenance;
    }

    /// <summary>One CLI option plus the way its value is handed to the existing handler.</summary>
    private sealed record Flag(Option Option, string Name, Func<ParseResult, string?> Read);

    private static Command Leaf(string name, string description, string[] path, IEnumerable<Flag> flags)
    {
        var command = new Command(name, description);
        var list = flags.ToArray();
        foreach (var flag in list)
            command.Add(flag.Option);
        command.SetAction((parse, token) =>
        {
            var argv = path.Concat(list.SelectMany(flag => flag.Read(parse) is { } value ? new[] { flag.Name, value } : [])).ToArray();
            return DmeCommand.RunAsync(argv);
        });
        return command;
    }

    private static List<Flag> Connection() =>
    [
        Host(),
        Int("--port", "Gateway HSFZ port (default 6801).", 1, 65535),
        Int("--timeout", "Response window in ms (default 5000).", 100, 120000)
    ];

    private static Flag Host()
    {
        var option = new Option<string>("--host") { Description = "Selected gateway IPv4 address.", Required = true, HelpName = "ipv4" };
        option.Validators.Add(result =>
        {
            string? value = result.GetValueOrDefault<string>();
            if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork ||
                address.Equals(IPAddress.Any) || address.Equals(IPAddress.Broadcast))
                result.AddError("--host must be a selected gateway IPv4 address.");
        });
        return new Flag(option, "--host", parse => parse.GetResult(option) is null ? null : parse.GetValue(option));
    }

    private static Flag Int(string name, string description, int min, int max, bool required = false)
    {
        var option = new Option<int>(name) { Description = description, Required = required, HelpName = $"{min}..{max}" };
        option.Validators.Add(result =>
        {
            int value = result.GetValueOrDefault<int>();
            if (value < min || value > max)
                result.AddError($"{name} must be an integer between {min} and {max}.");
        });
        return new Flag(option, name, parse => parse.GetResult(option) is null
            ? null : parse.GetValue(option).ToString(CultureInfo.InvariantCulture));
    }

    private static Flag Text(string name, string description, bool required = false, string[]? choices = null)
    {
        var option = new Option<string>(name) { Description = description, Required = required };
        if (choices != null)
            option.AcceptOnlyFromAmong(choices);
        return new Flag(option, name, parse => parse.GetResult(option) is null ? null : parse.GetValue(option));
    }

    private static Flag Path(string name, string description, bool required = false)
    {
        var flag = Text(name, description, required);
        flag.Option.HelpName = "path";
        return flag;
    }
}
