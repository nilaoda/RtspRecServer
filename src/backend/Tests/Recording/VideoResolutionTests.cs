using RtspRecServer.Server.Recording.TsAnalysis;

namespace RtspRecServer.Tests.Recording;

public class VideoResolutionTests
{
    private static byte[] Hex(string value) => Convert.FromHexString(value);

    [Fact]
    public void DetectsH264ResolutionAndProgressiveFlagAcrossPesAndStreamBoundaries()
    {
        var probe = new TsVideoResolutionProbe(TsStreamTypes.H264);
        var elementaryStream = Hex(
            "0000000167640028ACD940780227E5C044000003000400000300083C60C65800" +
            "0000000168CEE3CB22C0");
        var pes = BuildPesPacket(elementaryStream);

        string? resolution = null;
        for (var offset = 0; offset < pes.Length && resolution is null; offset++)
        {
            resolution = probe.FeedPacket(pes.AsSpan(offset, 1), payloadStart: offset == 0);
        }

        Assert.Equal("1920×1080p", resolution);
    }

    [Fact]
    public void DetectsInterlacedH264Sps()
    {
        var probe = new TsVideoResolutionProbe(TsStreamTypes.H264);
        var elementaryStream = Hex(
            "00000167640028ACEC078044FDE02200000300020000030065C000001575280000ABA95C92501F162D3800");

        var resolution = probe.FeedPacket(BuildPesPacket(elementaryStream), payloadStart: true);

        Assert.Equal("1920×1080i", resolution);
    }

    [Fact]
    public void DetectsHevcResolutionAndScanFlags()
    {
        static byte[] HevcAnnexB(byte scanFlags) => Convert.FromHexString(
            "00000001420101016000000300" + scanFlags.ToString("X2") +
            "000003000003005DA00280802D165959A4932BC05A02000003000200000300021000");

        var progressive = new TsVideoResolutionProbe(TsStreamTypes.Hevc);
        Assert.Equal("1280×720p", FeedChunks(progressive, HevcAnnexB(0x90), 3));

        var interlaced = new TsVideoResolutionProbe(TsStreamTypes.Hevc);
        Assert.Equal("1280×720i", FeedChunks(interlaced, HevcAnnexB(0x40), 5));
    }

    [Fact]
    public void DetectsAvsFamilyResolutionAndScanFlags()
    {
        Assert.Equal("1920×1080i", FeedOnce(TsStreamTypes.Cavs, "000001B048410F0021C2"));
        Assert.Equal("720×576p", FeedOnce(TsStreamTypes.Cavs, "000001B0482285A01202"));
        Assert.Equal("3840×2160p", FeedOnce(TsStreamTypes.Avs2, "000001B022548F0021C1"));
        Assert.Equal("3840×2160i", FeedOnce(TsStreamTypes.Avs2, "000001B022540F0021C1"));
        Assert.Equal("7680×4320p", FeedOnce(TsStreamTypes.Avs3, "000001B022668BC0143814"));
    }

    [Fact]
    public void DetectsMpeg2ResolutionAndProgressiveExtension()
    {
        Assert.Equal("1920×1080i", FeedOnce(
            TsStreamTypes.Mpeg2Video, "000001B3780438000001B5140000"));
        Assert.Equal("1920×1080p", FeedOnce(
            TsStreamTypes.Mpeg2Video, "000001B3780438000001B5140800"));
        Assert.Equal("1920×1080p", FeedOnce(
            TsStreamTypes.Mpeg1Video, "000001B3780438"));
    }

    [Fact]
    public void IgnoresNonTargetNalUnits()
    {
        var probe = new TsVideoResolutionProbe(TsStreamTypes.H264);

        var resolution = probe.FeedPacket(
            BuildPesPacket(Hex("0000000168CEE3CB22C0")), payloadStart: true);

        Assert.Null(resolution);
    }

    private static string? FeedOnce(byte streamType, string elementaryStreamHex)
    {
        var probe = new TsVideoResolutionProbe(streamType);
        return probe.FeedPacket(BuildPesPacket(Hex(elementaryStreamHex)), payloadStart: true);
    }

    private static string? FeedChunks(TsVideoResolutionProbe probe, byte[] elementaryStream, int chunkSize)
    {
        var pes = BuildPesPacket(elementaryStream);
        string? resolution = null;
        for (var offset = 0; offset < pes.Length; offset += chunkSize)
        {
            resolution = probe.FeedPacket(pes.AsSpan(offset, Math.Min(chunkSize, pes.Length - offset)),
                payloadStart: offset == 0);
            if (resolution is not null)
            {
                break;
            }
        }
        return resolution;
    }

    private static byte[] BuildPesPacket(byte[] elementaryStream)
    {
        var pes = new byte[9 + elementaryStream.Length];
        pes[2] = 1;
        pes[3] = 0xE0;
        pes[6] = 0x80;
        elementaryStream.CopyTo(pes, 9);
        return pes;
    }
}
