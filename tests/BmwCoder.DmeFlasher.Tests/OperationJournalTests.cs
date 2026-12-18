using BmwCoder.DmeFlasher.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class OperationJournalTests
{
    [TestMethod]
    public void ReopenedJournalKeepsBothCleanupObligationsAndRejectsStaleUpdates()
    {
        string directory = Directory.CreateTempSubdirectory("bmwcoder-journal-").FullName;
        try
        {
            string path = Path.Combine(directory, "operation.json");
            var start = OperationJournal.Start(path, Guid.NewGuid(), new string('A', 64));
            var firmware = OperationJournal.RecordFirmware(path, start, OperationOutcome.Confirmed);
            Assert.AreEqual("recovery_required", OperationJournal.Read(path).Status);
            Assert.ThrowsException<InvalidOperationException>(() => OperationJournal.RecordCleanup(path,
                start, CleanupModule.Dme, OperationOutcome.Confirmed));

            var coding = OperationJournal.RecordCoding(path, firmware, OperationOutcome.Confirmed);
            var dme = OperationJournal.RecordCleanup(path, coding, CleanupModule.Dme, OperationOutcome.Confirmed);
            Assert.AreEqual("recovery_required", dme.Status);
            var ekps = OperationJournal.RecordCleanup(path, dme, CleanupModule.Ekps, OperationOutcome.Failed);
            Assert.AreEqual(ekps, OperationJournal.Read(path));
            Assert.AreEqual("recovery_required", ekps.Status);
            var reconciled = OperationJournal.RecordCleanup(path, ekps, CleanupModule.Ekps, OperationOutcome.Confirmed);
            Assert.AreEqual("complete", reconciled.Status);
            Assert.ThrowsException<IOException>(() => OperationJournal.Start(path, Guid.NewGuid(), new string('B', 64)));
            Assert.AreEqual(reconciled, OperationJournal.Read(path));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
