using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Epg
{
    /// <summary>
    /// EPG服务代理，用于缓存和性能优化
    /// </summary>
    public class CachedEpgService : IEpgService
    {
        private readonly IEpgService _innerService;
        private readonly IMemoryCache _cache;
        private readonly ILogger<CachedEpgService> _logger;
        private readonly ConfigurationService _configurationService;
        private readonly object _cacheLock = new();
        private CancellationTokenSource _cacheGeneration = new();

        public CachedEpgService(
            IEpgService innerService,
            IMemoryCache cache,
            ILogger<CachedEpgService> logger,
            ConfigurationService configurationService)
        {
            _innerService = innerService;
            _cache = cache;
            _logger = logger;
            _configurationService = configurationService;
        }

        private TimeSpan GetChannelCacheDuration()
        {
            // 缓存时长按当前配置读取，修改后对新写入的缓存生效
            var hours = Math.Clamp(_configurationService.GetAppConfig().Epg.CacheDurationHours, 1, 24 * 30);
            return TimeSpan.FromHours(hours);
        }

        private async Task<List<T>> GetCachedListAsync<T>(
            string cacheKey, Func<Task<List<T>>> loadAsync, Func<TimeSpan> getCacheDuration)
        {
            CancellationTokenSource generation;
            lock (_cacheLock)
            {
                if (_cache.TryGetValue(cacheKey, out List<T>? cached) && cached != null)
                {
                    _logger.LogDebug("从缓存获取 EPG 数据: {CacheKey}", cacheKey);
                    return cached;
                }

                generation = _cacheGeneration;
            }

            var items = await loadAsync();
            // 空结果可能是数据尚未就绪，不缓存。
            if (items.Count > 0)
            {
                var duration = getCacheDuration();
                lock (_cacheLock)
                {
                    // 刷新前开始的查询可以完成，但不能把旧结果写入新一轮缓存。
                    if (generation == _cacheGeneration)
                    {
                        var options = new MemoryCacheEntryOptions { SlidingExpiration = duration };
                        options.AddExpirationToken(new CancellationChangeToken(generation.Token));
                        _cache.Set(cacheKey, items, options);
                        _logger.LogDebug("缓存 EPG 数据: {CacheKey}，共{Count}项", cacheKey, items.Count);
                    }
                }
            }

            return items;
        }

        public Task<List<EpgChannel>> GetChannelsAsync() =>
            GetCachedListAsync("epg_all_channels", _innerService.GetChannelsAsync, GetChannelCacheDuration);

        public Task<List<EpgProgram>> GetChannelProgramsAsync(string channelId) =>
            GetCachedListAsync($"epg_channel_programs_{channelId}",
                () => _innerService.GetChannelProgramsAsync(channelId), () => TimeSpan.FromMinutes(5));

        public async Task<List<EpgChannelWithPrograms>> GetAllChannelProgramsAsync()
        {
            // 批量节目表只是对内存字典的转发，不缓存
            return await _innerService.GetAllChannelProgramsAsync();
        }

        public async Task<List<CurrentProgramInfo>> GetCurrentProgramsAsync()
        {
            // 当前播放的节目列表不使用缓存，因为它依赖于实时时间计算
            // 且内部服务的实现只是对内存中的列表进行过滤，性能开销极小
            return await _innerService.GetCurrentProgramsAsync();
        }

        public async Task RefreshEpgDataAsync(CancellationToken cancellationToken = default)
        {
            _logger.LogInformation("开始刷新EPG数据");

            await _innerService.RefreshEpgDataAsync(cancellationToken);
            ClearAllCache();

            _logger.LogInformation("EPG数据刷新完成");
        }

        public async Task SaveEpgDataAsync(EpgDataCache epgData)
        {
            await _innerService.SaveEpgDataAsync(epgData);
            ClearAllCache();
        }

        public Task<List<string>> GetCategoriesAsync() =>
            GetCachedListAsync("epg_categories", _innerService.GetCategoriesAsync, GetChannelCacheDuration);

        public Task<List<EpgChannel>> GetChannelsByCategoryAsync(string category) =>
            GetCachedListAsync($"epg_channels_by_category_{category}",
                () => _innerService.GetChannelsByCategoryAsync(category), GetChannelCacheDuration);

        public async Task<DateTime?> GetLastUpdateTimeAsync()
        {
            // 最后更新时间不需要缓存，直接调用内部服务
            return await _innerService.GetLastUpdateTimeAsync();
        }

        private void ClearAllCache()
        {
            lock (_cacheLock)
            {
                var previousGeneration = _cacheGeneration;
                _cacheGeneration = new CancellationTokenSource();
                previousGeneration.Cancel();
                previousGeneration.Dispose();
            }

            _logger.LogInformation("已清除所有EPG缓存");
        }
    }
}