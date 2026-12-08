using RtspRecServer.Server.Recording;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Recording;

public class RtpPayloadParserTests
{
    [Fact]
    public void TryGetRtpHeaderLength_ReturnsBaseHeaderLength()
    {
        var payload = new byte[12];
        payload[0] = 0x80;

        Assert.True(RtpPayloadParser.TryGetRtpHeaderLength(payload, out var headerLength));
        Assert.Equal(12, headerLength);
    }

    [Fact]
    public void TryGetRtpHeaderLength_IncludesCsrc()
    {
        var payload = new byte[20];
        payload[0] = 0x82;

        Assert.True(RtpPayloadParser.TryGetRtpHeaderLength(payload, out var headerLength));
        Assert.Equal(20, headerLength);
    }

    [Fact]
    public void TryGetRtpHeaderLength_IncludesExtension()
    {
        var payload = new byte[24];
        payload[0] = 0x90;
        payload[14] = 0;
        payload[15] = 2;

        Assert.True(RtpPayloadParser.TryGetRtpHeaderLength(payload, out var headerLength));
        Assert.Equal(24, headerLength);
    }

    [Fact]
    public void TryGetRtpHeaderLength_ReturnsFalse_WhenPayloadIsShorterThanBaseHeader()
    {
        Assert.False(RtpPayloadParser.TryGetRtpHeaderLength(new byte[11], out _));
    }

    [Fact]
    public void TryGetRtpHeaderLength_ReturnsFalse_WhenCsrcExceedsPayload()
    {
        var payload = new byte[12];
        payload[0] = 0x81;

        Assert.False(RtpPayloadParser.TryGetRtpHeaderLength(payload, out _));
    }

    [Fact]
    public void TryGetRtpHeaderLength_ReturnsFalse_WhenExtensionHeaderIsMissing()
    {
        var payload = new byte[15];
        payload[0] = 0x90;

        Assert.False(RtpPayloadParser.TryGetRtpHeaderLength(payload, out _));
    }

    [Fact]
    public void TryGetRtpHeaderLength_ReturnsFalse_WhenExtensionDataIsTruncated()
    {
        var payload = new byte[23];
        payload[0] = 0x90;
        payload[14] = 0;
        payload[15] = 2;

        Assert.False(RtpPayloadParser.TryGetRtpHeaderLength(payload, out _));
    }

    [Fact]
    public void TryResolvePayloadSegment_ReturnsWholePayload_WhenRtpIsDisabled()
    {
        var payload = new byte[200];
        long? first = null;
        long? last = null;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            payload, useRtp: false, ref first, ref last, targetTicks: 0,
            out var dataOffset, out var dataLength, out var shouldStop);

        Assert.True(result);
        Assert.Equal(0, dataOffset);
        Assert.Equal(200, dataLength);
        Assert.False(shouldStop);
    }

    [Fact]
    public void TryResolvePayloadSegment_ReturnsWholePayload_WhenPayloadStartsWithSyncByte()
    {
        var payload = new byte[200];
        payload[0] = 0x47;
        long? first = null;
        long? last = null;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            payload, useRtp: true, ref first, ref last, targetTicks: 0,
            out var dataOffset, out var dataLength, out _);

        Assert.True(result);
        Assert.Equal(0, dataOffset);
        Assert.Equal(200, dataLength);
    }

    [Fact]
    public void TryResolvePayloadSegment_SkipsRtpHeader()
    {
        var payload = BuildRtpPacket(0x80, 0, 0, TsPacketBuilder.WithoutPcr());
        long? first = null;
        long? last = null;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            payload, useRtp: true, ref first, ref last, targetTicks: 0,
            out var dataOffset, out var dataLength, out _);

        Assert.True(result);
        Assert.Equal(12, dataOffset);
        Assert.Equal(TsPacketBuilder.PacketSize, dataLength);
    }

    [Fact]
    public void TryResolvePayloadSegment_ReturnsFalse_WhenRtpHeaderConsumesPayload()
    {
        var payload = new byte[12];
        payload[0] = 0x80;
        long? first = null;
        long? last = null;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            payload, useRtp: true, ref first, ref last, targetTicks: 0,
            out _, out _, out _);

        Assert.False(result);
    }

    [Fact]
    public void TryResolvePayloadSegment_StopsWhenTargetPcrIsReached()
    {
        var firstPayload = BuildRtpPacket(0x80, 0, 0, TsPacketBuilder.WithPcr(0));
        var secondPayload = BuildRtpPacket(0x80, 0, 0, TsPacketBuilder.WithPcr(27_000_000));
        long? first = null;
        long? last = null;

        var firstResult = RtpPayloadParser.TryResolvePayloadSegment(
            firstPayload, useRtp: true, ref first, ref last, targetTicks: 27_000_000,
            out var firstOffset, out var firstLength, out var firstStop);

        var secondResult = RtpPayloadParser.TryResolvePayloadSegment(
            secondPayload, useRtp: true, ref first, ref last, targetTicks: 27_000_000,
            out var secondOffset, out var secondLength, out var secondStop);

        Assert.True(firstResult);
        Assert.Equal(12, firstOffset);
        Assert.Equal(TsPacketBuilder.PacketSize, firstLength);
        Assert.False(firstStop);
        Assert.True(secondResult);
        Assert.Equal(12, secondOffset);
        Assert.Equal(TsPacketBuilder.PacketSize, secondLength);
        Assert.True(secondStop);
        Assert.Equal(0, first);
        Assert.Equal(27_000_000, last);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryResolvePayloadSegment_BackwardPcrDoesNotTriggerTarget(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        var reset = TsPacketBuilder.WithPcr(99 * ticksPerSecond);
        var packets = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            reset,
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(104 * ticksPerSecond)
        };
        var expectedSeconds = new[] { 0, 5, 5, 6, 10 };
        long? first = null;
        long? last = null;

        for (var i = 0; i < packets.Length; i++)
        {
            var payload = useRtp ? BuildRtpPacket(0x80, 0, 0, packets[i]) : packets[i];
            Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
                payload, useRtp, ref first, ref last, targetTicks: 10 * ticksPerSecond,
                out _, out _, out var shouldStop));
            Assert.Equal(i == packets.Length - 1, shouldStop);
            Assert.NotNull(first);
            Assert.NotNull(last);
            Assert.Equal(expectedSeconds[i] * ticksPerSecond, PcrParser.CalculateElapsedTicks(first.Value, last.Value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryResolvePayloadSegment_TracksDiscontinuityAcrossDynamicTargets(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        var marker = TsPacketBuilder.WithoutPcr();
        marker[5] = 0x80;
        var packets = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            marker,
            TsPacketBuilder.WithPcr(1000 * ticksPerSecond),
            TsPacketBuilder.WithPcr(1001 * ticksPerSecond),
            TsPacketBuilder.WithPcr(1002 * ticksPerSecond)
        };
        var targetSeconds = new[] { 6, 20, 0, 20, 20, 5 };
        var expectedSeconds = new[] { 0, 5, 5, 5, 6, 7 };
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;

        for (var i = 0; i < packets.Length; i++)
        {
            var payload = useRtp ? BuildRtpPacket(0x80, 0, 0, packets[i]) : packets[i];
            Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
                payload, useRtp, ref first, ref last, targetSeconds[i] * ticksPerSecond,
                out var dataOffset, out var dataLength, out var shouldStop, clockState));
            Assert.Equal(useRtp ? 12 : 0, dataOffset);
            Assert.Equal(TsPacketBuilder.PacketSize, dataLength);
            Assert.Equal(i == packets.Length - 1, shouldStop);
            Assert.NotNull(first);
            Assert.NotNull(last);
            Assert.Equal(expectedSeconds[i] * ticksPerSecond, PcrParser.CalculateElapsedTicks(first.Value, last.Value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryResolvePayloadSegment_IgnoresOtherPidAndTransportError(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        var otherPcr = TsPacketBuilder.WithPcr(1000 * ticksPerSecond);
        otherPcr[2] = 1;
        otherPcr[5] |= 0x80;
        var corruptPcr = TsPacketBuilder.WithPcr(1000 * ticksPerSecond);
        corruptPcr[1] |= 0x80;
        corruptPcr[5] |= 0x80;
        var otherMarker = TsPacketBuilder.WithoutPcr();
        otherMarker[2] = 1;
        otherMarker[5] = 0x80;
        var packets = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            otherPcr,
            corruptPcr,
            otherMarker,
            TsPacketBuilder.WithPcr(106 * ticksPerSecond),
            TsPacketBuilder.WithPcr(110 * ticksPerSecond)
        };
        var expectedSeconds = new[] { 0, 5, 5, 5, 5, 6, 10 };
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;

        for (var i = 0; i < packets.Length; i++)
        {
            var payload = useRtp ? BuildRtpPacket(0x80, 0, 0, packets[i]) : packets[i];
            Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
                payload, useRtp, ref first, ref last, 10 * ticksPerSecond,
                out _, out _, out var shouldStop, clockState));
            Assert.Equal(i == packets.Length - 1, shouldStop);
            Assert.NotNull(first);
            Assert.NotNull(last);
            Assert.Equal(expectedSeconds[i] * ticksPerSecond, PcrParser.CalculateElapsedTicks(first.Value, last.Value));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryResolvePayloadSegment_StopsAfterTargetBeyondPcrWrap(bool useRtp)
    {
        var wrap = (1L << 33) * 300L;
        var packets = new[] { 0L, wrap / 3, 2 * wrap / 3, wrap - 300, 300, 600 };
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;

        for (var i = 0; i < packets.Length; i++)
        {
            var packet = TsPacketBuilder.WithPcr(packets[i]);
            var payload = useRtp ? BuildRtpPacket(0x80, 0, 0, packet) : packet;
            Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
                payload, useRtp, ref first, ref last, wrap + 600,
                out _, out _, out var shouldStop, clockState));
            Assert.Equal(i == packets.Length - 1, shouldStop);
        }
        Assert.Equal(wrap + 600, clockState.ElapsedTicks);
        Assert.Equal(600, PcrParser.CalculateElapsedTicks(first!.Value, last!.Value));
    }

    [Fact]
    public void TryResolvePayloadSegment_StopsBeforeTenthPacketWhenTargetIsReached()
    {
        var tsPayload = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(0),
            TsPacketBuilder.WithPcr(27_000_000));
        var payload = BuildRtpPacket(0x80, 0, 0, tsPayload);
        long? first = null;
        long? last = null;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            payload, useRtp: true, ref first, ref last, targetTicks: 27_000_000,
            out _, out _, out var shouldStop);

        Assert.True(result);
        Assert.True(shouldStop);
        Assert.Equal(0, first);
        Assert.Equal(27_000_000, last);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryResolvePayloadSegment_TracksEveryPayloadWithoutTarget(bool useRtp)
    {
        var firstPayload = TsPacketBuilder.WithPcr(0);
        var secondPayload = TsPacketBuilder.WithPcr(27_000_000);
        if (useRtp)
        {
            firstPayload = BuildRtpPacket(0x80, 0, 0, firstPayload);
            secondPayload = BuildRtpPacket(0x80, 0, 0, secondPayload);
        }

        long? first = null;
        long? last = null;
        Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
            firstPayload, useRtp, ref first, ref last, targetTicks: 0,
            out _, out _, out var firstStop));
        Assert.True(RtpPayloadParser.TryResolvePayloadSegment(
            secondPayload, useRtp, ref first, ref last, targetTicks: 0,
            out _, out _, out var secondStop));

        Assert.False(firstStop);
        Assert.False(secondStop);
        Assert.Equal(0, first);
        Assert.Equal(27_000_000, last);
    }

    [Fact]
    public void TryResolvePayloadSegment_DoesNotStopWhenTargetIsNotReached()
    {
        long? first = 0;
        long? last = 0;

        var result = RtpPayloadParser.TryResolvePayloadSegment(
            TsPacketBuilder.WithPcr(27_000_000), useRtp: false, ref first, ref last, targetTicks: 54_000_000,
            out _, out _, out var shouldStop);

        Assert.True(result);
        Assert.False(shouldStop);
        Assert.Equal(27_000_000, last);
    }

    [Fact]
    public void TryResolvePayloadSegment_StopsForMp2tTransport()
    {
        long? first = null;
        long? last = null;

        var firstResult = RtpPayloadParser.TryResolvePayloadSegment(
            TsPacketBuilder.WithPcr(0), useRtp: false, ref first, ref last, targetTicks: 27_000_000,
            out var firstOffset, out var firstLength, out var firstStop);

        var secondResult = RtpPayloadParser.TryResolvePayloadSegment(
            TsPacketBuilder.WithPcr(27_000_000), useRtp: false, ref first, ref last, targetTicks: 27_000_000,
            out var secondOffset, out var secondLength, out var secondStop);

        Assert.True(firstResult);
        Assert.Equal(0, firstOffset);
        Assert.Equal(TsPacketBuilder.PacketSize, firstLength);
        Assert.False(firstStop);
        Assert.True(secondResult);
        Assert.Equal(0, secondOffset);
        Assert.Equal(TsPacketBuilder.PacketSize, secondLength);
        Assert.True(secondStop);
    }

    private static byte[] BuildRtpPacket(byte firstByte, int csrcCount, int extensionWords, byte[] payload)
    {
        var extensionBytes = (firstByte & 0x10) != 0 ? 4 + extensionWords * 4 : 0;
        var headerLength = 12 + csrcCount * 4 + extensionBytes;
        var result = new byte[headerLength + payload.Length];
        result[0] = firstByte;

        if (extensionBytes > 0)
        {
            var extensionOffset = 12 + csrcCount * 4;
            result[extensionOffset + 2] = (byte)(extensionWords >> 8);
            result[extensionOffset + 3] = (byte)extensionWords;
        }

        payload.CopyTo(result, headerLength);
        return result;
    }
}
