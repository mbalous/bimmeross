namespace BmwCoder.DmeFlasher.Packages;

public sealed record SegmentComparison(FlashRange Target, string Status, string? BaselineSha256, string? CandidateSha256);

public sealed record PackageComparison(bool SameIdentity, bool SameBinary, bool SameXml,
    IReadOnlyList<SegmentComparison> Segments)
{
    public static PackageComparison Compare(SweLayout baseline, SweLayout candidate)
    {
        var oldSegments = baseline.Segments.ToDictionary(segment => segment.Target);
        var newSegments = candidate.Segments.ToDictionary(segment => segment.Target);
        var changes = oldSegments.Keys.Union(newSegments.Keys).OrderBy(range => range.Start).Select(range =>
        {
            var oldHash = oldSegments.GetValueOrDefault(range)?.Sha256;
            var newHash = newSegments.GetValueOrDefault(range)?.Sha256;
            string status = (oldHash, newHash) switch
            {
                (null, _) => "added",
                (_, null) => "removed",
                _ => oldHash == newHash ? "equal" : "different"
            };
            return new SegmentComparison(range, status, oldHash, newHash);
        }).ToArray();
        return new PackageComparison(baseline.Identity == candidate.Identity,
            baseline.BinarySha256 == candidate.BinarySha256, baseline.XmlSha256 == candidate.XmlSha256,
            Array.AsReadOnly(changes));
    }
}
