using System.Security.Cryptography;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Coding;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class CodingBackupTests
{
    [TestMethod]
    public async Task BackupIsBoundToOneCafdAndTheStoredBytesAreAuthenticated()
    {
        string directory = Directory.CreateTempSubdirectory("bmwcoder-test-").FullName;
        try
        {
            string path = Path.Combine(directory, "backup.bin");
            byte[] key = RandomNumberGenerator.GetBytes(CodingBackup.KeySize);
            var emitted = await CodingBackup.CreateAsync(path, key, (ecu, did, _) => Task.FromResult(Reading(ecu, did)));
            Assert.AreEqual(emitted, CodingBackup.Verify(path, key));
            Assert.AreEqual(4, emitted.BlockCount);
            Assert.AreEqual("00000001", emitted.Cafd.Id);
            Assert.ThrowsException<AuthenticationTagMismatchException>(() => CodingBackup.Verify(path, new byte[32]));

            var bytes = File.ReadAllBytes(path);
            Assert.IsFalse(bytes.AsSpan().IndexOf("WBS00000000000001"u8) >= 0);
            bytes[^1] ^= 0xFF;
            File.WriteAllBytes(path, bytes);
            Assert.ThrowsException<AuthenticationTagMismatchException>(() => CodingBackup.Verify(path, key));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [DataTestMethod]
    [DataRow(0x3351)]
    [DataRow(0x37FE)]
    public async Task MissingSignatureOrMismatchedStampProducesNoBackup(int brokenDid)
    {
        string directory = Directory.CreateTempSubdirectory("bmwcoder-test-").FullName;
        try
        {
            string path = Path.Combine(directory, "backup.bin");
            await Assert.ThrowsExceptionAsync<FormatException>(() => CodingBackup.CreateAsync(path, new byte[32], (ecu, did, _) =>
                Task.FromResult(did == brokenDid ? DiagnosticDecoder.Raw(ecu, did, new byte[7]) : Reading(ecu, did))));
            Assert.IsFalse(File.Exists(path));
            Assert.AreEqual(0, Directory.GetFiles(directory).Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    internal static DiagnosticReading Reading(byte ecu, ushort did)
    {
        byte[] cafd = [5, 0, 0, 0, 1, 0, 0, 1];
        byte[] response = did switch
        {
            0xF190 => "WBS00000000000001"u8.ToArray(),
            0xF101 => [1, 1, 0, 1, .. new byte[13], .. cafd],
            0x3320 => new byte[45],
            0x3350 => cafd,
            0x3351 => [0, 0, 0, 0x20, .. new byte[128]],
            0x37FE => "0000001"u8.ToArray(),
            _ => throw new AssertFailedException($"Unexpected DID {did:X4}.")
        };
        return DiagnosticDecoder.Raw(ecu, did, response);
    }
}
