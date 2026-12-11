using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class EpgUpdateBackgroundServiceTests
{
    [Fact]
    public void CalculateNextUpdateTime_UsesConfiguredBaseTimeAndInterval()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 6 };

        Assert.Equal(
            new DateTime(2026, 12, 11, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(new DateTime(2026, 12, 11, 7, 0, 0), config));
        Assert.Equal(
            new DateTime(2026, 12, 11, 14, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(new DateTime(2026, 12, 11, 12, 0, 0), config));
    }

    [Fact]
    public void CalculateNextUpdateTime_KeepsIntervalCadenceAcrossMidnight()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 5 };

        var next = EpgUpdateBackgroundService.CalculateNextUpdateTime(
            new DateTime(2026, 12, 12, 0, 0, 0),
            config);

        Assert.Equal(new DateTime(2026, 12, 12, 2, 0, 0), next);
        Assert.Equal(next.AddHours(5), EpgUpdateBackgroundService.CalculateNextUpdateTime(next, config));
    }

    [Theory]
    [InlineData(5, 12)]
    [InlineData(13, 19)]
    public void CalculateNextUpdateTime_KeepsScheduledRefreshWhenCrossingTheBaseTime(int intervalHours, int nextHour)
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = intervalHours };
        var baseTime = new DateTime(2026, 12, 12, 8, 0, 0);
        var next = new DateTime(2026, 12, 12, nextHour, 0, 0);

        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(baseTime.AddMinutes(-1), config));
        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(baseTime, config));
        Assert.Equal(next, EpgUpdateBackgroundService.CalculateNextUpdateTime(next.AddTicks(-1), config));
        Assert.Equal(next.AddHours(intervalHours), EpgUpdateBackgroundService.CalculateNextUpdateTime(next, config));
    }

    [Fact]
    public void CalculateNextUpdateTime_PreservesDailyScheduleAtTwentyFourHours()
    {
        var config = new EpgConfig { UpdateTime = "08:00", RefreshIntervalHours = 24 };

        Assert.Equal(
            new DateTime(2026, 12, 11, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(new DateTime(2026, 12, 11, 7, 0, 0), config));
        Assert.Equal(
            new DateTime(2026, 12, 12, 8, 0, 0),
            EpgUpdateBackgroundService.CalculateNextUpdateTime(new DateTime(2026, 12, 11, 8, 1, 0), config));
    }
}
