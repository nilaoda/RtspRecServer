using RtspRecServer.Server.Recording;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Recording;

public class TsPcrClockTests
{
    [Fact]
    public void Append_HandlesSplitPacketsAndDiscontinuity()
    {
        var clock = new TsPcrClock();
        Assert.Null(clock.ElapsedSeconds);
        var data = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(0),
            TsPacketBuilder.WithPcr(120L * 27_000_000));
        clock.Append(data.AsSpan(0, 200));
        clock.Append(data.AsSpan(200, 17));
        clock.Append(data.AsSpan(217));
        Assert.Equal(120d, clock.ElapsedSeconds);

        clock.Discontinuity();
        var first = TsPacketBuilder.WithPcr(10L * 27_000_000);
        var second = TsPacketBuilder.WithPcr(27L * 27_000_000);
        first[2] = second[2] = 1; // A new PCR PID after the HLS discontinuity.
        clock.Append(TsPacketBuilder.Concatenate(first, second));
        Assert.Equal(137d, clock.ElapsedSeconds);
    }

    [Fact]
    public void Append_HandlesPcrWrapAndIgnoresDamagedPackets()
    {
        const long wrap = (1L << 33) * 300;
        const long second = 27_000_000;
        var damaged = TsPacketBuilder.WithPcr(20 * second);
        damaged[1] = 0x80;
        var clock = new TsPcrClock();
        clock.Append(TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(wrap - second), damaged, TsPacketBuilder.WithPcr(second)));
        Assert.Equal(2d, clock.ElapsedSeconds);
    }
}
