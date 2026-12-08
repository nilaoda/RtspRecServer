using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class PlaybackPlatformResolverTests
{
    [Theory]
    [InlineData("rtsp://host/PLTV/1.smil", true, 8)]
    [InlineData("rtsp://host/pltv/1.smil", true, 8)]
    [InlineData("rtsp://host/TVOD/1.smil", true, 8)]
    [InlineData("http://host/TVOD/live.m3u8", true, 8)]
    [InlineData("rtsp://host/live", false, 0)]
    [InlineData("http://host/live.m3u8", false, 0)]
    public void ResolveTimeZone_UsesPlatformOffset(string url, bool isHuawei, int expectedOffsetHours)
    {
        var config = new AppConfig
        {
            HuaweiTimeOffsetHours = 8,
            ZteTimeOffsetHours = 0
        };

        Assert.Equal(isHuawei, PlaybackPlatformResolver.IsHuawei(url));
        var timeZone = PlaybackPlatformResolver.ResolveTimeZone(url, config);
        Assert.Equal(TimeSpan.FromHours(expectedOffsetHours), timeZone.GetUtcOffset(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void ResolveTimeZone_UsesConfiguredOffsets()
    {
        var config = new AppConfig
        {
            HuaweiTimeOffsetHours = -4,
            ZteTimeOffsetHours = 3
        };

        var huawei = PlaybackPlatformResolver.ResolveTimeZone("rtsp://host/PLTV/1.smil", config);
        var zte = PlaybackPlatformResolver.ResolveTimeZone("https://host/live.m3u8", config);
        var instant = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(TimeSpan.FromHours(-4), huawei.GetUtcOffset(instant));
        Assert.Equal(TimeSpan.FromHours(3), zte.GetUtcOffset(instant));
    }
}
