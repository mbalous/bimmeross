namespace BmwCoder.DmeFlasher.Packages;

public sealed record LayoutAudit(long MappedBytes, long ValidityGapBytes, long OtherUnmappedBytes,
    long FillerBytes, long DescriptionTableBytes, long ExpectedBlocks)
{
    public const int ReferenceMessageLimit = 4094;

    public static LayoutAudit Calculate(IEnumerable<SweLayout> layouts, int messageLimit = ReferenceMessageLimit)
    {
        if (messageLimit < 3)
            throw new ArgumentOutOfRangeException(nameof(messageLimit), "The message limit must allow at least one data byte.");
        long payloadLimit = messageLimit - 2L;
        var packages = layouts.ToArray();
        var segments = packages.SelectMany(layout => layout.Segments).ToArray();
        var gaps = packages.SelectMany(layout => layout.ValidityGaps).ToArray();
        uint end = 0;
        foreach (var range in segments.Select(segment => segment.Target).Concat(gaps).OrderBy(range => range.Start))
        {
            if (range.Start < 0x80000000 || range.EndExclusive > 0x80400000 || range.Start >= range.EndExclusive || range.Start < end)
                throw new FormatException("The selected packages have overlapping or invalid segments or gaps.");
            end = range.EndExclusive;
        }

        long mappedBytes = segments.Sum(segment => (long)segment.Target.Length);
        long validityGapBytes = gaps.Sum(gap => (long)gap.Length);
        return new LayoutAudit(mappedBytes, validityGapBytes, SweLayoutReader.FlashSize - mappedBytes - validityGapBytes,
            segments.Where(segment => segment.Role == "filler").Sum(segment => (long)segment.Target.Length),
            segments.Where(segment => segment.Role == "description_table").Sum(segment => (long)segment.Target.Length),
            segments.Sum(segment => (segment.Target.Length + payloadLimit - 1) / payloadLimit));
    }
}
