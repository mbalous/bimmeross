using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using BmwCoder.Core.Diagnostics;

namespace BmwCoder.DmeFlasher.Packages;

public sealed record FlashRange(uint Start, uint EndExclusive)
{
    public uint Length => EndExclusive - Start;
}

public sealed record SweSegment(FlashRange Source, FlashRange Target, string Role, string Sha256);

public sealed record SweDescriptor(uint Address, string SignatureFormat, uint? SignatureBits,
    string DevelopmentInfo, string ChecksumFieldHex);

public sealed class SweLayout
{
    internal SweLayout(SgbmId identity, string role, string xmlSha256, string binarySha256,
        SweDescriptor descriptor, IReadOnlyList<SweSegment> segments, IReadOnlyList<FlashRange> validityGaps)
    {
        Identity = identity;
        Role = role;
        XmlSha256 = xmlSha256;
        BinarySha256 = binarySha256;
        Descriptor = descriptor;
        Segments = segments;
        ValidityGaps = validityGaps;
    }

    public SgbmId Identity { get; }
    public string Role { get; }
    public string XmlSha256 { get; }
    public string BinarySha256 { get; }
    public SweDescriptor Descriptor { get; }
    public IReadOnlyList<SweSegment> Segments { get; }
    public IReadOnlyList<FlashRange> ValidityGaps { get; }
    public long MappedBytes => Segments.Sum(segment => (long)segment.Source.Length);
    public long ValidityGapBytes => ValidityGaps.Sum(gap => (long)gap.Length);
    public long OtherUnmappedBytes => SweLayoutReader.FlashSize - MappedBytes - ValidityGapBytes;
}

/// <summary>Inspects uncompressed packages matching the reference MEVD17.2.G geometry.</summary>
public static class SweLayoutReader
{
    public const int FlashSize = 4 * 1024 * 1024;
    private const int MaxXmlBytes = 1024 * 1024;
    private static readonly XNamespace HeaderNamespace = "binary-header.xsd";

    public static SweLayout ReadFiles(string xmlPath, string binaryPath) =>
        Read(ReadFile(xmlPath, MaxXmlBytes), ReadFile(binaryPath, FlashSize));

    public static SweLayout Read(byte[] xml, byte[] binary)
    {
        if (xml.Length is 0 or > MaxXmlBytes || binary.Length is 0 or > FlashSize)
            throw new FormatException("Package XML or binary length is outside the supported limits.");

        // Inspect and hash the same snapshot even if a caller reuses its input buffers.
        xml = (byte[])xml.Clone();
        binary = (byte[])binary.Clone();
        var ns = HeaderNamespace;
        using var stream = new MemoryStream(xml, writable: false);
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBytes
        });
        var root = XDocument.Load(reader).Root!;
        if (root.Name != ns + "BINARY-HEADER")
            throw new FormatException("Expected a PSdZData BINARY-HEADER.");
        var block = RequireOne(root.Elements(ns + "BINARY-FLASHBLOCK"), "BINARY-FLASHBLOCK");
        var groups = RequireOne(block.Elements(ns + "SDGS"), "SDGS").Elements(ns + "SDG");
        XElement Group(string name) => RequireOne(groups.Where(group =>
            group.Element(ns + "SDG-CAPTION")?.Element(ns + "SHORT-NAME")?.Value == name), name);
        string Field(XElement group, string field) => RequireOne(group.Elements(ns + "SD").Where(
            element => (string?)element.Attribute("SI") == field), field).Value.Trim();

        var ident = Group("Ident");
        var process = Field(ident, "ProcessClass");
        var idText = Field(ident, "Identifier");
        var version = Field(ident, "Version").Split('_');
        if (idText.Length != 8 || version.Length != 3 || version.Any(part => part.Length != 3))
            throw new FormatException("Invalid PSdZData package identity.");
        byte processClass = process switch
        {
            "btld" => 0x06,
            "swfl" => 0x08,
            _ => throw new FormatException("Only BTLD and SWFL flash packages are supported.")
        };
        var identity = new SgbmId(processClass, Hex(idText), DecimalByte(version[0]), DecimalByte(version[1]), DecimalByte(version[2]));
        string name = RequireOne(block.Elements(ns + "SHORT-NAME"), "SHORT-NAME").Value.Trim();
        if (!string.Equals(name, $"{process}_{idText}", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Package name and identity disagree.");

        uint DescriptorAddress(string label) => Hex(Field(Group(label), "TARGET-START-ADDRESS"));
        uint table = DescriptorAddress("SWEDescriptionTableStartAddress");
        var profile = (processClass, table) switch
        {
            (0x06, 0x8000FD00) => Btld,
            (0x08, 0x803FFD00) => Pst,
            (0x08, 0x801FFD00) => Dst,
            _ => throw new FormatException($"{name}: unsupported description table location for the process class.")
        };

        var list = RequireOne(block.Elements(ns + "FLASH-SEGMENTS"), "FLASH-SEGMENTS")
            .Elements(ns + "FLASH-SEGMENT").ToArray();
        if (list.Length != profile.Ranges.Length)
            throw new FormatException($"{name}: unexpected segment count for {profile.Role}.");

        var segments = new List<SweSegment>(list.Length);
        var expectedRanges = profile.Ranges.ToDictionary(range => range.Start);
        foreach (var (element, index) in list.Select((element, index) => (element, index)))
        {
            try
            {
                if ((string?)element.Attribute("COMPRESSION-STATUS") != "UNCOMPRESSED")
                    throw new FormatException("Only uncompressed segments are supported.");
                uint Address(string field) => Hex(RequireOne(element.Elements(ns + field), field).Value.Trim());
                var source = Range(Address("SOURCE-START-ADDRESS"), Address("SOURCE-END-ADDRESS"));
                var target = Range(Address("TARGET-START-ADDRESS"), Address("TARGET-END-ADDRESS"));
                if (source.Length != target.Length || source.EndExclusive > binary.Length)
                    throw new FormatException("Mapped segment lengths or binary bounds disagree.");
                if (!expectedRanges.Remove(target.Start, out var expected) || target.Length != expected.Length)
                    throw new FormatException("Target range is outside the reference layout, duplicated, or intrudes into a gap.");

                var bytes = binary.AsSpan((int)source.Start, (int)source.Length);
                if (expected.Role == "filler" && bytes.IndexOfAnyExcept((byte)0xC3) >= 0)
                    throw new FormatException("Reference filler segment is not uniformly 0xC3.");
                segments.Add(new SweSegment(source, target, expected.Role, Digest(bytes)));
            }
            catch (FormatException ex)
            {
                throw new FormatException($"{name}, segment {index + 1}: {ex.Message}", ex);
            }
        }

        uint covered = 0;
        foreach (var segment in segments.OrderBy(s => s.Source.Start))
        {
            if (segment.Source.Start != covered)
                throw new FormatException($"{name}: overlapping source segments or incomplete binary coverage.");
            covered = segment.Source.EndExclusive;
        }
        if (covered != binary.Length)
            throw new FormatException($"{name}: unreferenced bytes after the last source segment.");

        var trailer = segments.Single(segment => segment.Role == "description_table");
        uint end = DescriptorAddress("SWEDescriptionTableEndAddress");
        if (DescriptorAddress("SWESignatureAddress") != table + 8 ||
            DescriptorAddress("SWEDevelopmentInfoFieldAddress") != table + 0x8C ||
            end < table + 0x8C || end >= table + 0x1FC)
            throw new FormatException($"{name}: unsupported description table fields.");
        var descriptor = ReadDescriptor(identity, table, binary.AsSpan((int)trailer.Source.Start, (int)trailer.Source.Length),
            (int)(end - table - 0x8C + 1));
        var gaps = segments.Where(s => s.Role != "main")
            .Select(s => new FlashRange(s.Target.Start - 256, s.Target.Start)).OrderBy(g => g.Start).ToArray();
        return new SweLayout(identity, profile.Role, Digest(xml), Digest(binary), descriptor,
            Array.AsReadOnly(segments.OrderBy(segment => segment.Target.Start).ToArray()), Array.AsReadOnly(gaps));
    }

    private static SweDescriptor ReadDescriptor(SgbmId identity, uint address, ReadOnlySpan<byte> trailer, int devCapacity)
    {
        if (SgbmId.Read(trailer[..SgbmId.Width]) != identity)
            throw new FormatException("Binary description table identity disagrees with XML.");
        uint signatureWords = BinaryPrimitives.ReadUInt32LittleEndian(trailer[8..]);
        var development = trailer.Slice(0x8C, devCapacity);
        int separator = development.IndexOf((byte)'#');
        string text = string.Empty;
        if (separator >= 0)
        {
            var candidate = development[separator..];
            int length = 0;
            while (length < candidate.Length && candidate[length] is >= 0x20 and <= 0x7E)
                length++;
            text = Encoding.ASCII.GetString(candidate[..length]);
        }
        return new SweDescriptor(address, signatureWords == 32 ? "reference_rsa_layout" : "unknown",
            signatureWords == 32 ? 1024u : null, text, Convert.ToHexString(trailer.Slice(0x1FC, 4)));
    }

    private static XElement RequireOne(IEnumerable<XElement> nodes, string label)
    {
        var matches = nodes.Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : throw new FormatException($"Expected exactly one {label}.");
    }

    private static uint Hex(string text) => uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint value)
        ? value : throw new FormatException("Expected a hexadecimal address or identifier.");

    private static byte DecimalByte(string text) => byte.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out byte value)
        ? value : throw new FormatException("Version components must be decimal byte values.");

    private static FlashRange Range(uint first, uint last) => first <= last && last < uint.MaxValue
        ? new FlashRange(first, last + 1) : throw new FormatException("Invalid inclusive segment bounds.");

    private static byte[] ReadFile(string path, int maximumLength)
    {
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length is <= 0 || length > maximumLength)
            throw new FormatException("Package file length is outside the supported limits.");
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new IOException("Package file changed length while being read.");
        return bytes;
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private sealed record Profile(string Role, (uint Start, uint Length, string Role)[] Ranges);

    private static readonly Profile Btld = new("btld",
        [(0x80000000, 0xFC00, "main"), (0x8000FD00, 0x300, "description_table")]);
    private static readonly Profile Pst = new("pst",
        [(0x80020000, 0x15FC00, "main"), (0x8017FD00, 0x300, "filler"),
         (0x80220000, 0x1DFC00, "main"), (0x803FFD00, 0x300, "description_table")]);
    private static readonly Profile Dst = new("dst",
        [(0x80180000, 0x7FC00, "main"), (0x801FFD00, 0x300, "description_table")]);
}
