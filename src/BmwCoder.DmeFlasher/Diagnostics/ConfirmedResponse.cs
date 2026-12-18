using BmwCoder.Uds;

namespace BmwCoder.DmeFlasher.Diagnostics;

internal static class ConfirmedResponse
{
    public static async Task<byte[]> SendAsync(IUdsClient uds, byte ecu, byte[] request, byte[] positivePrefix,
        CancellationToken token, bool exact = true)
    {
        var reply = await uds.SendRawAsync(ecu, request, token).ConfigureAwait(false);
        if (reply.SourceAddress != ecu || (!reply.IsPositive && reply.OriginalSid != request[0]))
            throw new FormatException("Unexpected diagnostic response address or service.");
        if (!reply.IsPositive)
            throw new UdsNegativeResponseException(ecu, request[0], reply.Nrc ?? Nrc.GeneralReject);
        if (reply.ResponseSid != positivePrefix[0] || !reply.Data.AsSpan().StartsWith(positivePrefix.AsSpan(1)) ||
            (exact && reply.Data.Length != positivePrefix.Length - 1))
            throw new FormatException("The response did not confirm the requested diagnostic service.");
        return reply.Data[(positivePrefix.Length - 1)..];
    }
}
