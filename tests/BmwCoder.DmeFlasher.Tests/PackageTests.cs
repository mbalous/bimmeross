using System.Text;
using BmwCoder.DmeFlasher.Packages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

[TestClass]
public sealed class PackageTests
{
    [TestMethod]
    public void ReferenceLayoutsExcludeGapsAndCountEachSegmentSeparately()
    {
        var btld = Sample("btld", (0x80000000, 0xFC00), (0x8000FD00, 0x300));
        var pst = Sample("swfl", (0x80020000, 0x15FC00), (0x8017FD00, 0x300),
            (0x80220000, 0x1DFC00), (0x803FFD00, 0x300));
        var dst = Sample("swfl", (0x80180000, 0x7FC00), (0x801FFD00, 0x300));

        var layouts = new[] { btld.Read(), pst.Read(), dst.Read() };
        var audit = LayoutAudit.Calculate(layouts);
        Assert.AreEqual(3_996_672L, audit.MappedBytes);
        Assert.AreEqual(196_608L, audit.OtherUnmappedBytes);
        Assert.AreEqual(1024L, audit.ValidityGapBytes);
        Assert.AreEqual(768L, audit.FillerBytes);
        Assert.AreEqual(2304L, audit.DescriptionTableBytes);
        CollectionAssert.AreEqual(new long[] { 17, 836, 129 },
            layouts.Select(layout => LayoutAudit.Calculate([layout]).ExpectedBlocks).ToArray());
        Assert.AreEqual(audit.MappedBytes, LayoutAudit.Calculate(layouts, messageLimit: 3).ExpectedBlocks);
        Assert.ThrowsException<FormatException>(() => LayoutAudit.Calculate([layouts[0], layouts[0]]));
    }

    [TestMethod]
    public void SameIdentityDoesNotEstablishSameContentOrMapping()
    {
        var sample = Sample("swfl", (0x80180000, 0x7FC00), (0x801FFD00, 0x300));
        var baseline = sample.Read();
        sample.Bin[0] = 1;
        var comparison = PackageComparison.Compare(baseline, sample.Read());
        Assert.IsTrue(comparison.SameIdentity);
        Assert.IsTrue(comparison.SameXml);
        Assert.IsFalse(comparison.SameBinary);
        CollectionAssert.AreEqual(new[] { "different", "equal" }, comparison.Segments.Select(s => s.Status).ToArray());
    }

    [TestMethod]
    public void RejectsGapIntrusionDuplicateTargetOverlapAndIncompleteSourceCoverage()
    {
        var sample = Sample("btld", (0x80000000, 0xFC00), (0x8000FD00, 0x300));
        Assert.ThrowsException<FormatException>(() => (sample with { Xml = sample.Xml.Replace("8000FBFF", "8000FC00") }).Read());
        Assert.ThrowsException<FormatException>(() => (sample with { Xml = sample.Xml.Replace(
            "<TARGET-START-ADDRESS>8000FD00", "<TARGET-START-ADDRESS>80000000") }).Read());
        Assert.ThrowsException<FormatException>(() => (sample with { Xml = sample.Xml.Replace("0000FC00", "00000000") }).Read());
        Assert.ThrowsException<FormatException>(() => (sample with { Bin = [.. sample.Bin, 0] }).Read());
        Assert.ThrowsException<FormatException>(() => (sample with { Bin = sample.Bin[..^1] }).Read());
        Assert.ThrowsException<FormatException>(() => (sample with { Xml = sample.Xml.Replace("UNCOMPRESSED", "COMPRESSED") }).Read());
        sample.Bin[^0x300] = 0xff;
        Assert.ThrowsException<FormatException>(() => sample.Read());
    }

    internal static Fixture Sample(string process, params (uint Start, int Length)[] ranges)
    {
        uint table = ranges[^1].Start;
        var binary = new byte[ranges.Sum(range => range.Length)];
        var segments = new StringBuilder();
        int offset = 0;
        foreach (var range in ranges)
        {
            segments.Append($"""
                <FLASH-SEGMENT COMPRESSION-STATUS="UNCOMPRESSED">
                  <SOURCE-START-ADDRESS>{offset:X8}</SOURCE-START-ADDRESS>
                  <SOURCE-END-ADDRESS>{offset + range.Length - 1:X8}</SOURCE-END-ADDRESS>
                  <TARGET-START-ADDRESS>{range.Start:X8}</TARGET-START-ADDRESS>
                  <TARGET-END-ADDRESS>{range.Start + range.Length - 1:X8}</TARGET-END-ADDRESS>
                </FLASH-SEGMENT>
                """);
            if (range.Start == 0x8017FD00)
                binary.AsSpan(offset, range.Length).Fill(0xC3);
            offset += range.Length;
        }
        Span<byte> descriptor = binary.AsSpan(binary.Length - 768);
        descriptor[0] = process == "btld" ? (byte)6 : (byte)8;
        descriptor[4] = 1;
        descriptor[7] = 1;
        descriptor[8] = 32;
        "#Synthetic"u8.CopyTo(descriptor[0x8c..]);

        string Address(string caption, uint value) => $"""
            <SDG><SDG-CAPTION><SHORT-NAME>{caption}</SHORT-NAME></SDG-CAPTION>
            <SD SI="TARGET-START-ADDRESS">{value:X8}</SD></SDG>
            """;
        return new Fixture($"""
            <BINARY-HEADER xmlns="binary-header.xsd"><BINARY-FLASHBLOCK>
            <SHORT-NAME>{process}_00000001</SHORT-NAME><SDGS>
            <SDG><SDG-CAPTION><SHORT-NAME>Ident</SHORT-NAME></SDG-CAPTION>
            <SD SI="ProcessClass">{process}</SD><SD SI="Identifier">00000001</SD><SD SI="Version">000_000_001</SD></SDG>
            {Address("SWEDescriptionTableStartAddress", table)}
            {Address("SWESignatureAddress", table + 8)}
            {Address("SWEDevelopmentInfoFieldAddress", table + 0x8c)}
            {Address("SWEDescriptionTableEndAddress", table + 0x18b)}
            </SDGS><FLASH-SEGMENTS>{segments}</FLASH-SEGMENTS></BINARY-FLASHBLOCK></BINARY-HEADER>
            """, binary);
    }

    internal sealed record Fixture(string Xml, byte[] Bin)
    {
        public SweLayout Read() => SweLayoutReader.Read(Encoding.UTF8.GetBytes(Xml), Bin);
    }
}
