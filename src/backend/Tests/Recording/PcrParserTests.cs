using RtspRecServer.Server.Recording;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Recording;

public class PcrParserTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(299L)]
    [InlineData(27_000_000L)]
    [InlineData(2_576_980_377_599L)]
    public void TryGetPcrTicks_ReadsEncodedPcr(long ticks)
    {
        var packet = TsPacketBuilder.WithPcr(ticks);

        Assert.True(PcrParser.TryGetPcrTicks(packet, out var actual));
        Assert.Equal(ticks, actual);
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenPacketIsShort()
    {
        var packet = new byte[TsPacketBuilder.PacketSize - 1];
        packet[0] = 0x47;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenSyncByteIsMissing()
    {
        var packet = TsPacketBuilder.WithPcr(27_000_000);
        packet[0] = 0x00;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenPacketHasNoAdaptationField()
    {
        var packet = TsPacketBuilder.WithPcr(27_000_000);
        packet[3] = 0x10;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenAdaptationFieldIsTooShort()
    {
        var packet = TsPacketBuilder.WithPcr(27_000_000);
        packet[4] = 6;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenAdaptationFieldExceedsPacket()
    {
        var packet = TsPacketBuilder.WithPcr(27_000_000);
        packet[4] = 200;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryGetPcrTicks_ReturnsFalse_WhenPcrFlagIsMissing()
    {
        var packet = TsPacketBuilder.WithPcr(27_000_000);
        packet[5] = 0x00;

        Assert.False(PcrParser.TryGetPcrTicks(packet, out _));
    }

    [Fact]
    public void TryUpdatePcrTicks_TracksElapsedAcrossPayloads()
    {
        long? first = null;
        long? last = null;

        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(0), ref first, ref last, out var firstElapsed));
        Assert.Equal(0, firstElapsed);
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(27_000_000), ref first, ref last, out var secondElapsed));

        Assert.Equal(0, first);
        Assert.Equal(27_000_000, last);
        Assert.Equal(27_000_000, secondElapsed);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public void TryUpdatePcrTicks_PreservesElapsedAcrossBackwardDiscontinuity(bool flagged, bool samePayload, bool useState)
    {
        const long ticksPerSecond = 27_000_000L;
        var reset = TsPacketBuilder.WithPcr(99 * ticksPerSecond);
        if (flagged) reset[5] |= 0x80;
        var packets = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            reset,
            TsPacketBuilder.WithPcr(100 * ticksPerSecond)
        };
        long? first = null;
        long? last = null;
        var clockState = useState ? new PcrClockState() : null;

        if (samePayload)
        {
            Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.Concatenate(packets), ref first, ref last, out var elapsed, clockState));
            Assert.Equal(6 * ticksPerSecond, elapsed);
        }
        else
        {
            var expectedSeconds = new[] { 0, 5, 5, 6 };
            for (var i = 0; i < packets.Length; i++)
            {
                Assert.True(PcrParser.TryUpdatePcrTicks(packets[i], ref first, ref last, out var elapsed, clockState));
                Assert.Equal(expectedSeconds[i] * ticksPerSecond, elapsed);
            }
        }
        Assert.Equal(100 * ticksPerSecond, last);
    }

    [Fact]
    public void TryUpdatePcrTicks_AccumulatesAcrossNaturalPcrWrap()
    {
        const long ticksPerSecond = 27_000_000L;
        var wrap = (1L << 33) * 300L;
        long? first = null;
        long? last = null;

        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(wrap - ticksPerSecond), ref first, ref last, out var initial));
        Assert.Equal(0, initial);
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(0), ref first, ref last, out var afterWrap));
        Assert.Equal(ticksPerSecond, afterWrap);
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(ticksPerSecond), ref first, ref last, out var next));
        Assert.Equal(2 * ticksPerSecond, next);
    }

    [Fact]
    public void TryUpdatePcrTicks_AccumulatesAcrossMultiplePcrWraps()
    {
        var wrap = (1L << 33) * 300L;
        var packets = new[] { 0L, wrap / 3, 2 * wrap / 3, wrap - 300, 300, wrap / 3 + 300, 2 * wrap / 3 + 300, wrap - 300, 600 };
        var expected = new[] { 0L, wrap / 3, 2 * wrap / 3, wrap - 300, wrap + 300, wrap + wrap / 3 + 300, wrap + 2 * wrap / 3 + 300, 2 * wrap - 300, 2 * wrap + 600 };
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        Assert.False(clockState.HasPcr);

        for (var i = 0; i < packets.Length; i++)
        {
            Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(packets[i]), ref first, ref last, out var elapsed, clockState));
            Assert.True(clockState.HasPcr);
            Assert.Equal(expected[i], elapsed);
            Assert.Equal(expected[i], clockState.ElapsedTicks);
        }
        Assert.Equal(600, PcrParser.CalculateElapsedTicks(first!.Value, last!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryUpdatePcrTicks_PreservesElapsedBeyondPcrWrapAcrossReset(bool flagged)
    {
        var wrap = (1L << 33) * 300L;
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        foreach (var ticks in new[] { 0L, wrap / 3, 2 * wrap / 3, wrap - 300, 600 })
        {
            Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(ticks), ref first, ref last, out _, clockState));
        }
        Assert.Equal(wrap + 600, clockState.ElapsedTicks);

        var resetTicks = flagged ? 27_000_000L : 300L;
        if (flagged)
        {
            var marker = TsPacketBuilder.WithoutPcr();
            marker[5] = 0x80;
            Assert.False(PcrParser.TryUpdatePcrTicks(marker, ref first, ref last, out _, clockState));
        }
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(resetTicks), ref first, ref last, out var afterReset, clockState));
        Assert.Equal(wrap + 600, afterReset);
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(resetTicks + 300), ref first, ref last, out var next, clockState));
        Assert.Equal(wrap + 900, next);
    }

    [Fact]
    public void TryUpdatePcrTicks_SeedsNewStateFromExistingFirstAndLast()
    {
        const long ticksPerSecond = 27_000_000L;
        long? first = 100 * ticksPerSecond;
        long? last = 105 * ticksPerSecond;
        var clockState = new PcrClockState();

        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(106 * ticksPerSecond), ref first, ref last, out var elapsed, clockState));
        Assert.True(clockState.HasPcr);
        Assert.Equal(6 * ticksPerSecond, elapsed);
        Assert.Equal(elapsed, clockState.ElapsedTicks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryUpdatePcrTicks_PreservesElapsedWhenDiscontinuityHasNoPcr(bool samePayload)
    {
        const long ticksPerSecond = 27_000_000L;
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        var marker = TsPacketBuilder.WithoutPcr();
        marker[5] = 0x80;
        var reset = TsPacketBuilder.WithPcr(1000 * ticksPerSecond);

        Assert.True(PcrParser.TryUpdatePcrTicks(
            TsPacketBuilder.Concatenate(TsPacketBuilder.WithPcr(100 * ticksPerSecond), TsPacketBuilder.WithPcr(105 * ticksPerSecond)),
            ref first, ref last, out var beforeReset, clockState));
        Assert.Equal(5 * ticksPerSecond, beforeReset);

        if (samePayload)
        {
            reset = TsPacketBuilder.Concatenate(marker, reset);
        }
        else
        {
            Assert.False(PcrParser.TryUpdatePcrTicks(marker, ref first, ref last, out var markerElapsed, clockState));
            Assert.Equal(0, markerElapsed);
            Assert.False(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithoutPcr(), ref first, ref last, out _, clockState));
            Assert.Equal(105 * ticksPerSecond, last);
        }

        Assert.True(PcrParser.TryUpdatePcrTicks(reset, ref first, ref last, out var afterReset, clockState));
        Assert.Equal(5 * ticksPerSecond, afterReset);
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(1001 * ticksPerSecond), ref first, ref last, out var next, clockState));
        Assert.Equal(6 * ticksPerSecond, next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryUpdatePcrTicks_PreservesElapsedAcrossFlaggedForwardJump(bool useState)
    {
        const long ticksPerSecond = 27_000_000L;
        var reset = TsPacketBuilder.WithPcr(1000 * ticksPerSecond);
        reset[5] |= 0x80;
        var packets = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            reset,
            TsPacketBuilder.WithPcr(1002 * ticksPerSecond)
        };
        var expectedSeconds = new[] { 0, 5, 5, 7 };
        var clockState = useState ? new PcrClockState() : null;
        long? first = null;
        long? last = null;

        for (var i = 0; i < packets.Length; i++)
        {
            Assert.True(PcrParser.TryUpdatePcrTicks(packets[i], ref first, ref last, out var elapsed, clockState));
            Assert.Equal(expectedSeconds[i] * ticksPerSecond, elapsed);
        }
    }

    [Fact]
    public void TryUpdatePcrTicks_IgnoresOtherPidPcrAndDiscontinuity()
    {
        const long ticksPerSecond = 27_000_000L;
        const int trackedPid = 0x101;
        const int otherPid = 0x201;
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        var otherMarker = WithPid(TsPacketBuilder.WithoutPcr(), otherPid);
        otherMarker[5] = 0x80;
        var otherPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), otherPid);
        otherPcr[5] |= 0x80;

        Assert.False(PcrParser.TryUpdatePcrTicks(otherMarker, ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(100 * ticksPerSecond), trackedPid), ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(105 * ticksPerSecond), trackedPid), ref first, ref last, out _, clockState));
        Assert.False(PcrParser.TryUpdatePcrTicks(otherMarker, ref first, ref last, out _, clockState));
        Assert.False(PcrParser.TryUpdatePcrTicks(otherPcr, ref first, ref last, out _, clockState));
        Assert.Equal(105 * ticksPerSecond, last);
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(106 * ticksPerSecond), trackedPid), ref first, ref last, out var elapsed, clockState));
        Assert.Equal(6 * ticksPerSecond, elapsed);

        var trackedMarker = WithPid(TsPacketBuilder.WithoutPcr(), trackedPid);
        trackedMarker[5] = 0x80;
        Assert.False(PcrParser.TryUpdatePcrTicks(trackedMarker, ref first, ref last, out _, clockState));
        Assert.False(PcrParser.TryUpdatePcrTicks(otherPcr, ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), trackedPid), ref first, ref last, out var afterReset, clockState));
        Assert.Equal(6 * ticksPerSecond, afterReset);
    }

    [Fact]
    public void TryUpdatePcrTicks_IgnoresTransportErrorPcrAndDiscontinuity()
    {
        const long ticksPerSecond = 27_000_000L;
        const int trackedPid = 0x101;
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        var corruptOtherPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), 0x201);
        corruptOtherPcr[1] |= 0x80;
        Assert.False(PcrParser.TryUpdatePcrTicks(corruptOtherPcr, ref first, ref last, out _, clockState));
        Assert.Null(first);
        Assert.Null(last);

        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(100 * ticksPerSecond), trackedPid), ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(105 * ticksPerSecond), trackedPid), ref first, ref last, out _, clockState));
        var corruptTrackedPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), trackedPid);
        corruptTrackedPcr[1] |= 0x80;
        corruptTrackedPcr[5] |= 0x80;
        Assert.False(PcrParser.TryUpdatePcrTicks(corruptTrackedPcr, ref first, ref last, out _, clockState));
        Assert.Equal(105 * ticksPerSecond, last);
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(106 * ticksPerSecond), trackedPid), ref first, ref last, out var elapsed, clockState));
        Assert.Equal(6 * ticksPerSecond, elapsed);

        var marker = WithPid(TsPacketBuilder.WithoutPcr(), trackedPid);
        marker[5] = 0x80;
        Assert.False(PcrParser.TryUpdatePcrTicks(marker, ref first, ref last, out _, clockState));
        Assert.False(PcrParser.TryUpdatePcrTicks(corruptTrackedPcr, ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), trackedPid), ref first, ref last, out var afterReset, clockState));
        Assert.Equal(6 * ticksPerSecond, afterReset);
    }

    [Theory]
    [InlineData(0x10, 1)]
    [InlineData(0x20, 0)]
    [InlineData(0x30, 184)]
    public void TryUpdatePcrTicks_IgnoresInvalidDiscontinuityField(int adaptationControl, int adaptationLength)
    {
        const long ticksPerSecond = 27_000_000L;
        var clockState = new PcrClockState();
        long? first = null;
        long? last = null;
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(100 * ticksPerSecond), ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(105 * ticksPerSecond), ref first, ref last, out _, clockState));
        var invalidMarker = TsPacketBuilder.WithoutPcr();
        invalidMarker[3] = (byte)adaptationControl;
        invalidMarker[4] = (byte)adaptationLength;
        invalidMarker[5] = 0x80;

        Assert.False(PcrParser.TryUpdatePcrTicks(invalidMarker, ref first, ref last, out _, clockState));
        Assert.True(PcrParser.TryUpdatePcrTicks(TsPacketBuilder.WithPcr(110 * ticksPerSecond), ref first, ref last, out var elapsed, clockState));
        Assert.Equal(10 * ticksPerSecond, elapsed);
    }

    [Fact]
    public void TryUpdatePcrTicks_WithoutStatePreservesLegacyPacketHandling()
    {
        const long ticksPerSecond = 27_000_000L;
        long? first = null;
        long? last = null;
        var marker = WithPid(TsPacketBuilder.WithoutPcr(), 0x101);
        marker[5] = 0x80;
        var otherCorruptPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), 0x201);
        otherCorruptPcr[1] |= 0x80;

        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(100 * ticksPerSecond), 0x101), ref first, ref last, out _));
        Assert.True(PcrParser.TryUpdatePcrTicks(WithPid(TsPacketBuilder.WithPcr(105 * ticksPerSecond), 0x101), ref first, ref last, out _));
        Assert.False(PcrParser.TryUpdatePcrTicks(marker, ref first, ref last, out _));
        Assert.True(PcrParser.TryUpdatePcrTicks(otherCorruptPcr, ref first, ref last, out var elapsed));
        Assert.Equal(900 * ticksPerSecond, elapsed);
    }

    [Fact]
    public void TryUpdatePcrTicks_TracksLastPcrInPayload()
    {
        var payload = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(0),
            TsPacketBuilder.WithoutPcr(),
            TsPacketBuilder.WithPcr(27_000_000));
        long? first = null;
        long? last = null;

        Assert.True(PcrParser.TryUpdatePcrTicks(payload, ref first, ref last, out var elapsedTicks));
        Assert.Equal(0, first);
        Assert.Equal(27_000_000, last);
        Assert.Equal(27_000_000, elapsedTicks);
    }

    [Fact]
    public void TryUpdatePcrTicks_ReturnsFalse_WhenPayloadHasNoPcr()
    {
        var payload = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithoutPcr(),
            TsPacketBuilder.WithoutPcr());
        long? first = null;
        long? last = null;

        var result = PcrParser.TryUpdatePcrTicks(payload, ref first, ref last, out var elapsedTicks);

        Assert.False(result);
        Assert.Null(first);
        Assert.Null(last);
        Assert.Equal(0, elapsedTicks);
    }

    [Fact]
    public void TryUpdatePcrTicks_ScansPastLeadingBytes()
    {
        var payload = new byte[] { 0x00, 0x01 }
            .Concat(TsPacketBuilder.WithPcr(300))
            .ToArray();
        long? first = null;
        long? last = null;

        var result = PcrParser.TryUpdatePcrTicks(payload, ref first, ref last, out _);

        Assert.True(result);
        Assert.Equal(300, first);
        Assert.Equal(300, last);
    }

    [Fact]
    public void TryUpdatePcrTicks_ReturnsFalse_WhenPayloadIsTooShort()
    {
        long? first = null;
        long? last = null;

        Assert.False(PcrParser.TryUpdatePcrTicks(new byte[100], ref first, ref last, out _));
    }

    [Fact]
    public void CalculateElapsedTicks_HandlesPcrWrap()
    {
        var wrap = (1L << 33) * 300L;

        Assert.Equal(1500, PcrParser.CalculateElapsedTicks(wrap - 1000, 500));
    }

    [Fact]
    public void CalculateElapsedTicks_ReturnsZeroForSameValue()
    {
        Assert.Equal(0, PcrParser.CalculateElapsedTicks(12345, 12345));
    }

    [Fact]
    public void CalculateElapsedSeconds_ConvertsTicksToSeconds()
    {
        Assert.Equal(1.0, PcrParser.CalculateElapsedSeconds(0, 27_000_000), 6);
    }

    private static byte[] WithPid(byte[] packet, int pid)
    {
        packet[1] = (byte)((packet[1] & 0xE0) | (pid >> 8));
        packet[2] = (byte)pid;
        return packet;
    }
}
