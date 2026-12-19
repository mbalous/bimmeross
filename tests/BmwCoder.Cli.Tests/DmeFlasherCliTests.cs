using System.CommandLine;
using System.CommandLine.Completions;
using DmeProgram = DmeFlasher.Cli.Program;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.Cli.Tests;

[TestClass]
public sealed class DmeFlasherCliTests
{
    [TestMethod]
    public void SuggestDirectiveIsEnabledSoDotnetSuggestCanAskForCompletions()
    {
        var root = DmeProgram.BuildRoot();
        Assert.IsTrue(root.Directives.Any(directive => directive is SuggestDirective));
    }

    [DataTestMethod]
    [DataRow("readiness --programming-status ", "inactive,active,initial,finished")]
    [DataRow("security-access unlock --level ", "coding,programming")]
    [DataRow("maintenance reset --confirm ", "reset")]
    [DataRow("coding ", "backup,verify,restore")]
    public void CompletionsListTheDocumentedChoices(string line, string expected)
    {
        var root = DmeProgram.BuildRoot();
        var labels = root.Parse(line).GetCompletions(line.Length).Select(item => item.Label).ToHashSet();
        foreach (string choice in expected.Split(','))
            Assert.IsTrue(labels.Contains(choice), $"'{choice}' missing from completions of '{line}'.");
    }

    [DataTestMethod]
    [DataRow("inventory")]
    [DataRow("inventory --host 0.0.0.0")]
    [DataRow("inventory --host 255.255.255.255")]
    [DataRow("inventory --host ::1")]
    [DataRow("inventory --host 10.0.0.1 --port 0")]
    [DataRow("inventory --host 10.0.0.1 --timeout 50")]
    [DataRow("readiness --host 10.0.0.1 --minutes 256 --programming-status initial")]
    [DataRow("readiness --host 10.0.0.1 --minutes 5 --programming-status bogus")]
    [DataRow("maintenance reset --host 10.0.0.1 --profile p --journal j --confirm vin")]
    public void InvalidInputIsRejectedBeforeAnyHandlerRuns(string line)
    {
        var parsed = DmeProgram.BuildRoot().Parse(line);
        Assert.IsTrue(parsed.Errors.Count > 0, line);
    }

    [TestMethod]
    public void ValidMaintenanceAndRestoreCommandsParse()
    {
        var root = DmeProgram.BuildRoot();
        Assert.AreEqual(0, root.Parse("inventory --host 169.254.16.17 --port 6801 --timeout 5000").Errors.Count);
        Assert.AreEqual(0, root.Parse(
            "maintenance energy-mode --host 10.0.0.1 --profile p.json --journal j.json --confirm energy-mode --setting 03 --target 12")
            .Errors.Count);
        Assert.AreEqual(0, root.Parse("package inspect --xml a.xml --bin a.bin").Errors.Count);
    }

    [TestMethod]
    public async Task UsageErrorsKeepTheJsonEnvelopeAndExitCodeTwo()
    {
        var error = Console.Error;
        using var captured = new StringWriter();
        Console.SetError(captured);
        try
        {
            int exit = await DmeProgram.Invoke(DmeProgram.BuildRoot(), ["inventory"]);
            Assert.AreEqual(2, exit);
            StringAssert.Contains(captured.ToString(), "\"schema\":\"bmwcoder/1\"");
            StringAssert.Contains(captured.ToString(), "\"code\":\"USAGE\"");
        }
        finally { Console.SetError(error); }
    }

    [TestMethod]
    public async Task OfflineCommandsRunThroughTheExistingHandler()
    {
        var output = Console.Out;
        using var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            Assert.AreEqual(0, await DmeProgram.Invoke(DmeProgram.BuildRoot(), ["capabilities"]));
            StringAssert.Contains(captured.ToString(), "\"command\":\"dme capabilities\"");
        }
        finally { Console.SetOut(output); }
    }
}
