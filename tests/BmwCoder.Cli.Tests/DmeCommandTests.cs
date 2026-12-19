using System.Text.Json;
using BmwCoder.Cli;
using BmwCoder.DmeFlasher.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.Cli.Tests;

[TestClass]
[DoNotParallelize]
public sealed class DmeCommandTests
{
    [TestMethod]
    public async Task OfflineOperationReportReturnsPartialDataAndNonSuccessForPendingCleanup()
    {
        string directory = Directory.CreateTempSubdirectory("bmwcoder-cli-").FullName;
        var standard = Console.Out;
        using var output = new StringWriter();
        try
        {
            string file = Path.Combine(directory, "operation.json");
            var prior = OperationJournal.Start(file, Guid.NewGuid(), new string('A', 64));
            OperationJournal.RecordCleanup(file, prior, CleanupModule.Dme, OperationOutcome.Confirmed);
            Console.SetOut(output);
            Assert.AreEqual(1, await Program.Main(["dme", "operation", "report", "--file", file]));
            using var json = JsonDocument.Parse(output.ToString());
            var root = json.RootElement;
            Assert.AreEqual(JsonEnvelope.Schema, root.GetProperty("schema").GetString());
            Assert.IsFalse(root.GetProperty("ok").GetBoolean());
            var data = root.GetProperty("data");
            Assert.AreEqual("recovery_required", data.GetProperty("status").GetString());
            Assert.AreEqual("confirmed", data.GetProperty("dme_cleanup").GetString());
            Assert.AreEqual("pending", data.GetProperty("ekps_cleanup").GetString());
            Assert.IsFalse(data.GetProperty("current_vehicle_state_verified").GetBoolean());
            Assert.IsFalse(data.TryGetProperty("vehicle_reference", out _));
        }
        finally
        {
            Console.SetOut(standard);
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task LiveInventoryRequiresAnExplicitHost()
    {
        var standard = Console.Error;
        using var error = new StringWriter();
        try
        {
            Console.SetError(error);
            Assert.AreEqual(2, await Program.Main(["dme", "inventory"]));
            using var json = JsonDocument.Parse(error.ToString());
            Assert.AreEqual("USAGE", json.RootElement.GetProperty("error").GetProperty("code").GetString());
        }
        finally
        {
            Console.SetError(standard);
        }
    }
}
