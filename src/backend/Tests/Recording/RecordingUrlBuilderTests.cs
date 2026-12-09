using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Recording;

public class RecordingUrlBuilderTests
{
    private static readonly TimeZoneInfo Tz = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");

    [Fact]
    public void Build_PreservesExistingPlayseek()
    {
        var task = CreateTask("rtsp://host/live?playseek=20260102120000-20260102130000");

        Assert.Equal(task.Url, RecordingUrlBuilder.Build(task, Tz));
    }

    [Fact]
    public void Build_PreservesExistingPlayseek_CaseInsensitive()
    {
        var task = CreateTask("rtsp://host/live?PLAYSEEK=abc");

        Assert.Equal(task.Url, RecordingUrlBuilder.Build(task, Tz));
    }

    [Fact]
    public void Build_PreservesExistingStartTime()
    {
        var task = CreateTask("rtsp://host/live?starttime=20260102T120000Z");

        Assert.Equal(task.Url, RecordingUrlBuilder.Build(task, Tz));
    }

    [Fact]
    public void Build_Pltv_AppendsOpenEndedLocalPlayseek()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var end = start.AddMinutes(30);
        var task = CreateTask("rtsp://host/PLTV/88888888/1.smil", start, end);
        var expectedStart = "20260102030405";

        Assert.Equal($"rtsp://host/PLTV/88888888/1.smil?playseek={expectedStart}-20991231235959", RecordingUrlBuilder.Build(task, Tz));
    }

    [Fact]
    public void Build_HuaweiFixedEnd_UsesPlatformTimeAndPreservesFragment()
    {
        var start = new DateTimeOffset(2026, 1, 1, 19, 4, 5, TimeSpan.Zero);
        var task = CreateTask("rtsp://host/PLTV/1.smil?token=abc#fragment", start, start.AddMinutes(30));

        Assert.Equal("rtsp://host/PLTV/1.smil?token=abc&playseek=20260102030405-20260102033405#fragment",
            RecordingUrlBuilder.Build(task, Tz, allowExtension: false));
        Assert.Equal("rtsp://host/PLTV/1.smil?endtime=custom",
            RecordingUrlBuilder.Build(CreateTask("rtsp://host/PLTV/1.smil?endtime=custom"), Tz, false));
    }

    [Fact]
    public void Build_Tvod_AppendsOpenEndedLocalPlayseek()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/TVOD/1.smil", start);

        Assert.Equal(
            "rtsp://host/TVOD/1.smil?playseek=20260102030405-20991231235959",
            RecordingUrlBuilder.Build(task, Tz));
    }

    [Fact]
    public void Build_Pltv_UsesAmpersandWhenQueryExists()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var end = start.AddMinutes(30);
        var task = CreateTask("rtsp://host/PLTV/1.smil?token=abc", start, end);

        var url = RecordingUrlBuilder.Build(task, Tz);

        Assert.Contains("?token=abc&playseek=", url);
        Assert.EndsWith("-20991231235959", url);
    }

    [Fact]
    public void Build_Pltv_IsCaseInsensitive()
    {
        var task = CreateTask("rtsp://host/pltv/1.smil");

        var url = RecordingUrlBuilder.Build(task, Tz);

        Assert.Contains("playseek=", url);
        Assert.EndsWith("-20991231235959", url);
    }

    [Fact]
    public void Build_Generic_UsesUtcStartOnly()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var end = start.AddMinutes(30);
        var task = CreateTask("rtsp://host/live", start, end);

        Assert.Equal(
            "rtsp://host/live?starttime=20260101T190405Z",
            RecordingUrlBuilder.Build(task, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Build_Generic_UsesConfiguredPlatformOffset()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/live", start);
        var timeZone = PlaybackPlatformResolver.ResolveTimeZone(
            task.Url,
            new AppConfig { ZteTimeOffsetHours = 8 });

        Assert.Equal(
            "rtsp://host/live?starttime=20260102T030405+08:00",
            RecordingUrlBuilder.Build(task, timeZone));
    }

    [Fact]
    public void Build_Generic_UsesAmpersandWhenQueryExists()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var end = start.AddMinutes(30);
        var task = CreateTask("rtsp://host/live?token=abc", start, end);

        Assert.Equal(
            "rtsp://host/live?token=abc&starttime=20260101T190405Z",
            RecordingUrlBuilder.Build(task, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Rebuild_ReplacesExistingPlayseekWithOpenEndedRange()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/live?token=abc&playseek=20260102120000-20260102130000", start);

        Assert.Equal(
            "rtsp://host/live?token=abc&playseek=20260102030405-20991231235959",
            RecordingUrlBuilder.Rebuild(task, Tz));
    }

    [Fact]
    public void Rebuild_ReplacesStartTimeAndRemovesEndTime()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/live?starttime=old&endtime=old&token=abc", start);

        Assert.Equal(
            "rtsp://host/live?starttime=20260101T190405Z&token=abc",
            RecordingUrlBuilder.Rebuild(task, TimeZoneInfo.Utc));
    }

    [Fact]
    public void Rebuild_AppendsOpenEndedStartForPlainUrl()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/PLTV/1.smil", start);

        Assert.Equal(
            "rtsp://host/PLTV/1.smil?playseek=20260102030405-20991231235959",
            RecordingUrlBuilder.Rebuild(task, Tz));
    }

    [Fact]
    public void Rebuild_Tvod_AppendsOpenEndedLocalPlayseek()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/TVOD/1.smil", start);

        Assert.Equal(
            "rtsp://host/TVOD/1.smil?playseek=20260102030405-20991231235959",
            RecordingUrlBuilder.Rebuild(task, Tz));
    }

    [Fact]
    public void Rebuild_Generic_UsesConfiguredPlatformOffset()
    {
        var start = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        var task = CreateTask("rtsp://host/live?starttime=old&endtime=old", start);
        var timeZone = PlaybackPlatformResolver.ResolveTimeZone(
            task.Url,
            new AppConfig { ZteTimeOffsetHours = 8 });

        Assert.Equal(
            "rtsp://host/live?starttime=20260102T030405+08:00",
            RecordingUrlBuilder.Rebuild(task, timeZone));
    }

    [Fact]
    public void IsOpenEnded_DetectsPlayseekAndStartTimeForms()
    {
        Assert.True(RecordingUrlBuilder.IsOpenEnded("rtsp://host/PLTV/1.smil?playseek=20260102030405-20991231235959"));
        Assert.True(RecordingUrlBuilder.IsOpenEnded("rtsp://host/PLTV/1.smil?playseek=20260102030405-"));
        Assert.True(RecordingUrlBuilder.IsOpenEnded("rtsp://host/live?starttime=20260101T190405Z"));
        Assert.False(RecordingUrlBuilder.IsOpenEnded("rtsp://host/PLTV/1.smil?playseek=20260102030405-20260102033505"));
        Assert.False(RecordingUrlBuilder.IsOpenEnded("rtsp://host/live?starttime=20260101T190405Z&endtime=20260101T193505Z"));
    }

    private static RecordingTask CreateTask(
        string url,
        DateTimeOffset? start = null,
        DateTimeOffset? end = null)
    {
        var startTime = start ?? new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));
        return new RecordingTask
        {
            Url = url,
            StartTime = startTime,
            EndTime = end ?? startTime.AddMinutes(30)
        };
    }
}
