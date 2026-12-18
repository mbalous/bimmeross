using BmwCoder.DmeFlasher.Coding;
using BmwCoder.DmeFlasher.Operations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BmwCoder.DmeFlasher.Tests;

/// <summary>
/// Exact regression vectors ported from test_captured_signatures.py.
/// Service prefixes and positive-response service bytes (0x27/0x67 and 0x2E/0x6E) are omitted.
/// </summary>
[TestClass]
[TestCategory("CapturedSignatures")]
public sealed class CapturedSecurityResponseTests
{
    private readonly ISecurityResponseGenerator _generator = CreateGenerator();

    private static ISecurityResponseGenerator CreateGenerator()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "authentication-keys.xml"));
        return new XmlSecurityResponseGenerator(path);
    }

    public static IEnumerable<object[]> SecurityCaptures =>
    [
        [
            "programming unlock with stock BTLD",
            "00001A83",
            "D6A480000D340851",
            "00000020298315F169E313F62D2ECFCEBEC5A9BE7DC168462E1D09E9FB91B8DB24530E0760F4330E8C483BEE3F946672F5FEABBFF78B6BF66CBAC4D5377DC3A22C88997E99CCE41623094FC1A5B890325C97458F12628CDD528E3306C7B5B431A909978AD399003F9E91AB0EA29CAD754F489AB9708EE4D74ADB89A44BD0F0862CE0DDB7"
        ],
        [
            "programming unlock after replacement BTLD pass 1",
            "00001A90",
            "74A6D0018E0B6C0F",
            "00000020B45BB15E7A60A52FA705E4C7006E02DD5B3CAD8968B094A5E2A4D3E493507B2546262E5431EC33BD4A329041B1AB53765D019DA60E58F90AA06D8EF9747CFF307C1DF5BDE13E1FB2B9CAAD98E169F12272C51D0FD0F542C2A5819715F7B0FE6EEA954A1DA048457277F57300E5C36B0CE1A41AA9AC14439AAE9ABC6339CC2F12"
        ],
        [
            "programming unlock for PST/DST",
            "00001A90",
            "76EB00007FD5C17D",
            "0000002025D74E2FE611767A64E509BF03F4C9E574AF024BAFC1DC39D193978BF59400159CFD1DED32BCD2FF74891B1360E61108B8685E2050FFB2A9FFEA6F2987CACD4C2FDAD38B6224F845262122946A33621200CD07DE570BFDA7F8556DA85E07E8F56F789AF02D7064E809209952BAE4C9A6C83C03C1858A90EAAD9246310D3FCD88"
        ],
        [
            "first-time coding unlock",
            "00001A90",
            "E69140049B840681",
            "000000202CFC8574990C0C12EDA2AFF49A9FE059462B44D338318B1C4B76FBDD607F40E166BBD4C4F5F2B12632B4DE782FBF0DFF0E7A8B94969FE3D52DE985B480D7BF25E166169F194EE36FDDA58D2E6EF1F72D50085FB1B2EA9C81692C551DED5566384A71CB2916358E642CFF840A1EF081B29D7D18F4AD7E840CBAC678F13D6CB64A"
        ],
        [
            "subsequent programming unlock A",
            "00001A90",
            "A0C8902452041B7B",
            "00000020EE90F70063FD5DCC4147FA8A8C92046ED45E54B02597922FB0814C48AAFE366D5F2BB920A9347B1FF15084F270238E0F69F9CBAB6A1E9E7D185BE229C6C7E15F5CCAE577D1D8D29E78364D767C52CDB46BEF66680CC4F70CA406B0A212DB4A2E8643DE6BED6DE99A3B016A728D5A74530837275C8DC9F6AB570586DE1EE1A024"
        ],
        [
            "subsequent coding unlock A",
            "00001A90",
            "A8CD2002E4926443",
            "00000020A7EA7B1E2ECD1B9A8D21CA5CF9BD2846E7317529665433A7A524B7F3C1036D83C55A1D450DED8D991D90CA3AA81CC2FB337854141EC0C4333551E16ABD477796E9DF7A6767F788F23A4B22A71486115580BFD843189E3025F4ADC04E231650D098D93285A5E125DA8D91C33708BB2E018F5065AD953E19FF7B2AF9E219E7DF1B"
        ],
        [
            "subsequent programming unlock B",
            "00001A90",
            "35DF00000D3871B1",
            "00000020A7982B3DFEA1A7C7808775096E62201E65F9313C4790E123A4B7A6DFDF39A729CB698390133473C7E09096FC99671582443A7F3F1C65E5F47EE377E49DAFC5C52C21D2C19A11E5606A818A3DB68197A4C4FE6C0A9A5F8F724153B06C7FDA590CD7C86B7DFC48671AE398893F6E3A9A6CC6BA4A3B12418F29D2E5998060322530"
        ],
        [
            "subsequent coding unlock B",
            "00001A90",
            "E6214002526974EF",
            "000000200C1C153FDFCC61A4D9EC7DC0DEBF12F12C7EC2250D8D99FA82672CDC793CCCCAC6322C697A9D789AB28052145FEAC1FA46BC2062148F01F898EFE895A1D80680F2CBE2CD6096885BF0153A8C449DC6C7E2D2CEA964ADCA24C64803B6E5D8144D08BC12F8F495E52944F73A85A33033E896126122E435EDC74D1989912A30DD35"
        ],
        [
            "subsequent coding unlock C",
            "00001A90",
            "A6BDE0000F6E0F99",
            "000000207FECEA2FB1B5253E73B43B0069ADCF9432F14977123AEB368256CEAD5CF9EE6FB00FC491BAEBACDC8BFB808F24A2D28D107200FF52358D72428B09C5E29FD0C7444A6C699DC0C5D9B6052F0F848546EFC329ED1345EAE6BF6800BAF447D07CC90094CE144BDDA6978383357E457270773DF1137D33512AA7727E2426544723AE"
        ]
    ];

    [DataTestMethod]
    [DynamicData(nameof(SecurityCaptures))]
    public void EveryCapturedSeedAndResponse(string vectorName, string activeId, string seedHex, string expectedHex)
    {
        byte[] actual = _generator.GenerateResponse(
            activeId,
            Convert.FromHexString(seedHex),
            // BTLD_00001A90 uses the stock BTLD_00001A83 key domain,
            // but includes 00001A90 in the signed message.
            keyBootloaderId: "00001A83");

        Assert.AreEqual(expectedHex, Convert.ToHexString(actual), vectorName);
        Assert.AreEqual(132, actual.Length, vectorName);
        CollectionAssert.AreEqual(new byte[] { 0x00, 0x00, 0x00, 0x20 }, actual[..4], vectorName);
    }

    [DataTestMethod]
    [DataRow("00001A83")]
    [DataRow("btld-00001A83-00.00.00")]
    [DataRow("BTLD_00001A83_010_059_002")]
    public void SupportedBootloaderLabelFormsAreEquivalent(string value)
    {
        byte[] seed = Convert.FromHexString("D6A480000D340851");
        string expectedHex = (string)SecurityCaptures.First()[3];
        byte[] actual = _generator.GenerateResponse(value, seed);
        Assert.AreEqual(expectedHex, Convert.ToHexString(actual));
    }
}

[TestClass]
[TestCategory("CapturedSignatures")]
public sealed class CapturedCodingSignatureTests
{
    private const string Did3300 = "0000CB070200000100000000000000000000000000000000000000000000000000000000";
    private const string Did3320 = "786401000000000000000000000100002501000001FF0700000000000000000000000000000000000000000000";
    private const string Did3350 = "0500000B0A007302";
    private const string CodingSignature = "000000209D3B25B528CDB6AD3D833F46243B0EE89EF7EB767A1585CD5F9210304193B28C9E089E110D6B84281F7130529F22FB25F90B73C8870D13FB0AEC576E8E6BD52D4E39F2862DFEF5DAA5C13601A1189534B405EC5C3D85179507ADFCF602DEFF489C3C68BBC8FB0E10A56568B061ACBCFF6DF7B6B2E701111A617C53993141B25B";

    private readonly ICodingSignatureGenerator _generator = CreateGenerator();

    private static ICodingSignatureGenerator CreateGenerator()
    {
        string path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "ncod-sig-keys.xml"));
        return new XmlCodingSignatureGenerator(path);
    }

    [DataTestMethod]
    [DataRow("first-time flash")]
    [DataRow("subsequent calibration flash")]
    [DataRow("revmatch flash")]
    [DataRow("revmatch/no-eco flash")]
    public void EveryCapturedCodingExchange(string vectorName)
    {
        byte[] actual = _generator.GenerateSignature(
            "BTLD_00001A90_060_000_001",
            Convert.FromHexString(Did3300),
            Convert.FromHexString(Did3320),
            Convert.FromHexString(Did3350),
            keyBootloaderId: "00001A83");

        Assert.AreEqual(CodingSignature, Convert.ToHexString(actual), vectorName);
        Assert.AreEqual(132, actual.Length, vectorName);
        CollectionAssert.AreEqual(new byte[] { 0x00, 0x00, 0x00, 0x20 }, actual[..4], vectorName);
    }

    [TestMethod]
    public void InputOrderIsPartOfSignature()
    {
        byte[] did3300 = Convert.FromHexString(Did3300);
        byte[] did3320 = Convert.FromHexString(Did3320);
        byte[] did3350 = Convert.FromHexString(Did3350);

        byte[] correct = _generator.GenerateSignature("00001A83", did3300, did3320, did3350);
        byte[] without3300 = _generator.GenerateSignature("00001A83", [], did3320, did3350);
        byte[] reversedBlocks = _generator.GenerateSignature("00001A83", did3320, did3300, did3350);

        Assert.AreEqual(CodingSignature, Convert.ToHexString(correct));
        CollectionAssert.AreNotEqual(without3300, correct);
        CollectionAssert.AreNotEqual(reversedBlocks, correct);
    }

    [TestMethod]
    public void CafdLabelAndBinaryInputForms()
    {
        CollectionAssert.AreEqual(Convert.FromHexString(Did3350), CodingSignatureLabels.ParseCafdId("CAFD_00000B0A_000_115_002"));
        CollectionAssert.AreEqual(Convert.FromHexString("00001A90"), CodingSignatureLabels.ParseBootloaderId("BTLD_00001A90_060_000_001"));
    }
}
