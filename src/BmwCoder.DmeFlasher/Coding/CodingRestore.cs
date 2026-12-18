using System.Security.Cryptography;
using System.Text;
using BmwCoder.Core.Diagnostics;
using BmwCoder.DmeFlasher.Diagnostics;
using BmwCoder.DmeFlasher.Operations;
using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Coding;

/// <summary>Obtains vendor-authorized access to the coding session on the same owned connection.</summary>
public interface ICodingSessionAuthorization
{
    Task AuthorizeAsync(CancellationToken cancellationToken);
}

public sealed class CodingRestore(IUdsClient uds, ICodingSessionAuthorization authorization)
{
    private const byte Dme = DmeDiagnostics.Address;

    public async Task<OperationReport> RestoreAsync(ApprovedUpdateProfile profile, string journalPath,
        string backupPath, ReadOnlyMemory<byte> backupKey, CancellationToken token = default)
    {
        journalPath = Path.GetFullPath(journalPath);
        using var lease = new FileStream(journalPath + ".coding.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var operation = OperationJournal.Read(journalPath);
        if (!string.Equals(operation.PackageSha256, profile.ManifestSha256, StringComparison.OrdinalIgnoreCase) ||
            operation.Evidence.Firmware != OperationOutcome.Confirmed || operation.Evidence.Coding == OperationOutcome.Confirmed)
            throw new InvalidOperationException("Coding restore requires confirmed firmware and an unresolved coding obligation.");

        using var coding = CodingBackup.ReadForRestore(backupPath, backupKey.Span, operation.CodingBackupSha256);
        await ConfirmVinAsync(coding.Vin, token).ConfigureAwait(false);
        var cafd = SgbmId.Read(coding.Cafd);
        if (!profile.PermitsCodingRestore(await ReadSvkAsync(token).ConfigureAwait(false), cafd))
            throw new InvalidOperationException("The current inventory or the saved CAFD does not match the authorized update profile.");
        byte[] blockers = await ConfirmedResponse.SendAsync(uds, Dme, [0x31, 1, 2, 3], [0x71, 1, 2, 3], token,
            exact: false).ConfigureAwait(false);
        if (blockers.Length != 0)
            throw new InvalidOperationException("Vehicle conditions prevent coding restoration.");

        operation = OperationJournal.RecordCoding(journalPath, operation, OperationOutcome.Pending);
        try
        {
            await authorization.AuthorizeAsync(token).ConfigureAwait(false);
            byte[] session = await uds.ReadDataByIdentifierAsync(Dme, 0xF186, token).ConfigureAwait(false);
            if (session is not [0x41])
                throw new InvalidOperationException("The authorized client did not establish the coding session.");
            await ConfirmVinAsync(coding.Vin, token).ConfigureAwait(false);

            await WriteAsync(0x3320, coding.Block, token).ConfigureAwait(false);
            await WriteAsync(0x3350, coding.Cafd, token).ConfigureAwait(false);
            await WriteAsync(0x3351, coding.Signature, token).ConfigureAwait(false);
            // A positive response with a signature check failure is not activation.
            await ConfirmedResponse.SendAsync(uds, Dme, [0x31, 1, 0x0F, 1], [0x71, 1, 0x0F, 1, 0], token).ConfigureAwait(false);
            await WriteAsync(0x37FE, coding.Stamp, token).ConfigureAwait(false);

            await ReadbackAsync(0x3320, coding.Block, token).ConfigureAwait(false);
            await ReadbackAsync(0x3350, coding.Cafd, token).ConfigureAwait(false);
            await ReadbackAsync(0x3351, coding.Signature, token).ConfigureAwait(false);
            await ReadbackAsync(0x37FE, coding.Stamp, token).ConfigureAwait(false);
            await ConfirmVinAsync(coding.Vin, token).ConfigureAwait(false);
            if (!profile.MatchesFinalInventory(await ReadSvkAsync(token).ConfigureAwait(false)))
                throw new InvalidOperationException("The final inventory does not include the expected restored coding.");
        }
        catch
        {
            OperationJournal.RecordCoding(journalPath, operation, OperationOutcome.Failed);
            throw;
        }
        return OperationJournal.RecordCoding(journalPath, operation, OperationOutcome.Confirmed);
    }

    private async Task WriteAsync(ushort did, byte[] data, CancellationToken token)
    {
        byte high = (byte)(did >> 8);
        byte low = unchecked((byte)did);
        byte[] request = [0x2E, high, low, .. data];
        try { await ConfirmedResponse.SendAsync(uds, Dme, request, [0x6E, high, low], token).ConfigureAwait(false); }
        finally { CryptographicOperations.ZeroMemory(request); }
    }

    private async Task ReadbackAsync(ushort did, byte[] expected, CancellationToken token)
    {
        byte[] actual = await uds.ReadDataByIdentifierAsync(Dme, did, token).ConfigureAwait(false);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
                throw new InvalidOperationException($"Coding DID 0x{did:X4} did not match the saved value.");
        }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    private async Task ConfirmVinAsync(string vin, CancellationToken token)
    {
        byte[] expected = Encoding.ASCII.GetBytes(vin);
        await ConfirmEcuAsync(0x10).ConfigureAwait(false);
        await ConfirmEcuAsync(Dme).ConfigureAwait(false);

        async Task ConfirmEcuAsync(byte ecu)
        {
            var data = await uds.ReadDataByIdentifierAsync(ecu, 0xF190, token).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(data, expected))
                throw new InvalidOperationException("The protected backup belongs to a different vehicle.");
        }
    }

    private async Task<SoftwareVersionKey> ReadSvkAsync(CancellationToken token) =>
        SoftwareVersionKey.Read(await uds.ReadDataByIdentifierAsync(Dme, 0xF101, token).ConfigureAwait(false));
}
