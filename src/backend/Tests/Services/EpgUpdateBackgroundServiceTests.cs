using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class EpgUpdateBackgroundServiceTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private static DateTimeOffset UtcTime(int year, int month, int day, int hour, int minute = 0) =>
        new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void CalculateNextUpdateTime_UsesConfiguredBaseTimeAndInterval()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 6 };

        Assert.Equal(
            new DateTime(2026, 12, 11, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(UtcTime(2026, 12, 11, 7), config, Utc).DateTime);
        Assert.Equal(
            new DateTime(2026, 12, 11, 14, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(UtcTime(2026, 12, 11, 12), config, Utc).DateTime);
    }

    [Fact]
    public void CalculateNextUpdateTime_KeepsIntervalCadenceAcrossMidnight()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 5 };

        var next = EpgUpdateBackgroundService.CalculateNextUpdateTime(UtcTime(2026, 12, 12, 0), config, Utc);

        Assert.Equal(new DateTime(2026, 12, 12, 2, 0, 0), next.DateTime);
        Assert.Equal(next.AddHours(5), EpgUpdateBackgroundService.CalculateNextUpdateTime(next, config, Utc));
    }

    [Theory]
    [InlineData(5, 12)]
    [InlineData(13, 19)]
    public void CalculateNextUpdateTime_KeepsScheduledRefreshWhenCrossingTheBaseTime(int intervalHours, int nextHour)
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = intervalHours };
        var baseTime = UtcTime(2026, 12, 12, 8);
        var next = UtcTime(2026, 12, 12, nextHour);

        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(baseTime.AddMinutes(-1), config, Utc));
        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(baseTime, config, Utc));
        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(next.AddTicks(-1), config, Utc));
        Assert.Equal(next.AddHours(intervalHours), EpgUpdateBackgroundService.CalculateNextUpdateTime(next, config, Utc));
    }

    [Fact]
    public void CalculateNextUpdateTime_PreservesDailyScheduleAtTwentyFourHours()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 24 };

        Assert.Equal(
            new DateTime(2026, 12, 11, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(UtcTime(2026, 12, 11, 7), config, Utc).DateTime);
        Assert.Equal(
            new DateTime(2026, 12, 12, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(UtcTime(2026, 12, 11, 8, 1), config, Utc).DateTime);
    }

    [Fact]
    public void CalculateNextUpdateTime_UsesConfiguredApplicationTimeZone()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 24 };
        var timeZone = ConfigurationService.ResolveTimeZone("Asia/Shanghai");
        var now = new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero); // 业务时区 09:00

        var next = EpgUpdateBackgroundService.CalculateNextUpdateTime(now, config, timeZone);

        Assert.Equal(new DateTimeOffset(2026, 12, 20, 8, 0, 0, TimeSpan.FromHours(8)), next);
        Assert.Equal(TimeSpan.FromHours(8), next.Offset);
    }
}
