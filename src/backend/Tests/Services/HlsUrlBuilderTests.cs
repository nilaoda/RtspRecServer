using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class HlsUrlBuilderTests
{
    private static readonly TimeZoneInfo Tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    [Fact]
    public void Build_AppendsLocalStartAndEnd()
    {
        var start = new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.FromHours(8));
        var end = start.AddMinutes(5);

        Assert.Equal(
            "http://host/live.m3u8?starttime=20261207200000&endtime=20261207200500",
            HlsUrlBuilder.Build("http://host/live.m3u8", start, end, Tz));
    }

    [Fact]
    public void Build_ReplacesExistingStartAndEnd()
    {
        var start = new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.FromHours(8));
        var end = start.AddMinutes(5);

        Assert.Equal(
            "http://host/live.m3u8?token=abc&starttime=20261207200000&endtime=20261207200500",
            HlsUrlBuilder.Build(
                "http://host/live.m3u8?token=abc&starttime=old&endtime=old",
                start,
                end,
                Tz));
    }

    [Fact]
    public void Build_ReplacesExistingPlayseek()
    {
        var start = new DateTimeOffset(2026, 12, 7, 20, 0, 0, TimeSpan.FromHours(8));
        var end = start.AddMinutes(5);

        Assert.Equal(
            "http://host/live.m3u8?playseek=20261207200000-20261207200500",
            HlsUrlBuilder.Build("http://host/live.m3u8?playseek=old-old", start, end, Tz));
    }

    [Fact]
    public void Build_UsesTaskTimes()
    {
        var task = new RecordingTask
        {
            Url = "http://host/live.m3u8",
            StartTime = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero),
            EndTime = new DateTimeOffset(2026, 12, 7, 12, 5, 0, TimeSpan.Zero)
        };

        Assert.Equal(
            "http://host/live.m3u8?starttime=20261207200000&endtime=20261207200500",
            HlsUrlBuilder.Build(task, Tz));
    }
}
