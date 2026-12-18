namespace BmwCoder.DmeFlasher.Diagnostics;

/// <summary>Counts accepted blocks in one declared segment. Transport acknowledgments and pending replies have no effect.</summary>
public sealed class TransferAudit
{
    private readonly int _segmentLength;
    private readonly int _payloadLimit;
    private int _awaitingLength;
    private bool _exited;

    public TransferAudit(int segmentLength, int maxDiagnosticMessage)
    {
        if (segmentLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(segmentLength));
        if (maxDiagnosticMessage < 3)
            throw new ArgumentOutOfRangeException(nameof(maxDiagnosticMessage));
        _segmentLength = segmentLength;
        _payloadLimit = maxDiagnosticMessage - 2;
    }

    public int AcceptedBlocks { get; private set; }
    public int AcceptedBytes { get; private set; }
    public bool Complete => _exited;
    private byte NextCounter => unchecked((byte)(AcceptedBlocks + 1));

    public void ObserveRequest(byte counter, int payloadBytes)
    {
        if (_exited || _awaitingLength != 0 || counter != NextCounter || payloadBytes <= 0 ||
            payloadBytes > Math.Min(_payloadLimit, _segmentLength - AcceptedBytes))
            throw new InvalidOperationException("Invalid block counter, overlap, payload size or transfer state.");
        _awaitingLength = payloadBytes;
    }

    public void ObserveAcceptance(byte echoedCounter)
    {
        if (_awaitingLength == 0 || echoedCounter != NextCounter)
            throw new InvalidOperationException("The acceptance does not match the outstanding transfer block.");
        AcceptedBytes += _awaitingLength;
        AcceptedBlocks++;
        _awaitingLength = 0;
    }

    public void ObserveSuccessfulExit()
    {
        if (_exited || _awaitingLength != 0 || AcceptedBytes != _segmentLength)
            throw new InvalidOperationException("A segment cannot finish until all declared bytes are accepted.");
        _exited = true;
    }
}
