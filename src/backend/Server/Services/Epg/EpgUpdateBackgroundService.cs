using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Epg
{
    /// <summary>
    /// EPG更新后台服务
    /// </summary>
    public class EpgUpdateBackgroundService : BackgroundService
    {
        private readonly ILogger<EpgUpdateBackgroundService> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly ConfigurationService _configurationService;
        private readonly HttpClient _httpClient;

        public EpgUpdateBackgroundService(
            ILogger<EpgUpdateBackgroundService> logger,
            IServiceProvider serviceProvider,
            ConfigurationService configurationService,
            HttpClient httpClient)
        {
            _logger = logger;
            _serviceProvider = serviceProvider;
            _configurationService = configurationService;
            _httpClient = httpClient;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _logger.LogInformation("EPG更新后台服务启动");

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // 分段等待到下次更新时间：期间修改更新时间可在约 1 分钟内生效，无需重启
                    var nextUpdate = GetNextUpdateTime(DateTimeOffset.UtcNow);
                    _logger.LogInformation("下次EPG数据自动更新时间: {NextUpdate:yyyy-MM-dd HH:mm:ss}", nextUpdate);

                    while (!stoppingToken.IsCancellationRequested)
                    {
                        var remaining = nextUpdate - DateTimeOffset.UtcNow;
                        if (remaining <= TimeSpan.Zero)
                        {
                            break;
                        }

                        var chunk = remaining > TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : remaining;
                        await Task.Delay(chunk, stoppingToken);

                        if (DateTimeOffset.UtcNow >= nextUpdate)
                        {
                            break;
                        }

                        var refreshed = GetNextUpdateTime(DateTimeOffset.UtcNow);
                        if (refreshed != nextUpdate)
                        {
                            nextUpdate = refreshed;
                            _logger.LogInformation("EPG更新时间已调整为: {NextUpdate:yyyy-MM-dd HH:mm:ss}", nextUpdate);
                        }
                    }

                    // 执行更新
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        using var scope = _serviceProvider.CreateScope();
                        var epgService = scope.ServiceProvider.GetRequiredService<IEpgService>();
                        await epgService.RefreshEpgDataAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogInformation("EPG更新后台服务被取消");
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "EPG数据更新失败");
                    
                    // 失败后等待1小时再重试
                    try
                    {
                        await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                    }
                    catch (TaskCanceledException)
                    {
                        break;
                    }
                }
            }

            _logger.LogInformation("EPG更新后台服务停止");
        }

        private DateTimeOffset GetNextUpdateTime(DateTimeOffset now)
        {
            var config = _configurationService.GetAppConfig();
            return CalculateNextUpdateTime(now, config.Epg, ConfigurationService.ResolveTimeZone(config.TimeZone));
        }

        internal static DateTimeOffset CalculateNextUpdateTime(DateTimeOffset now, EpgConfig? config, TimeZoneInfo timeZone)
        {
            config ??= new EpgConfig();
            var updateTimeStr = config.UpdateTime;
            if (!TimeSpan.TryParse(updateTimeStr, out var updateTime))
            {
                updateTime = TimeSpan.FromHours(8); // 默认8点
            }

            var intervalHours = config.RefreshIntervalHours is < 1 or > 24
                ? 24
                : config.RefreshIntervalHours;
            // 以应用业务时区的本地日历计算，用固定基准日维持周期相位，跨过每日基准时刻时不重新排程。
            var localNow = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(now, timeZone).DateTime, DateTimeKind.Unspecified);
            var anchorTicks = DateTime.UnixEpoch.Ticks + updateTime.Ticks;
            var intervalTicks = intervalHours * TimeSpan.TicksPerHour;
            var remainder = (localNow.Ticks - anchorTicks) % intervalTicks;
            if (remainder < 0)
            {
                remainder += intervalTicks;
            }

            var nextLocal = DateTime.SpecifyKind(localNow.AddTicks(intervalTicks - remainder), DateTimeKind.Unspecified);
            while (timeZone.IsInvalidTime(nextLocal))
            {
                nextLocal = nextLocal.AddMinutes(1);
            }

            var offset = timeZone.IsAmbiguousTime(nextLocal)
                ? timeZone.GetAmbiguousTimeOffsets(nextLocal).Max()
                : timeZone.GetUtcOffset(nextLocal);
            return new DateTimeOffset(nextLocal, offset);
        }

        private async Task UpdateEpgDataAsync(CancellationToken cancellationToken)
        {
            // 此方法已被 RefreshEpgDataAsync 取代，但保留空实现以防编译错误（如果其他地方调用）
            await Task.CompletedTask;
        }
    }

    /// <summary>
    /// EPG服务扩展接口（用于保存数据）
    /// </summary>
    public interface IEpgDataStorage
    {
        Task SaveEpgDataAsync(EpgDataCache epgData);
    }
}