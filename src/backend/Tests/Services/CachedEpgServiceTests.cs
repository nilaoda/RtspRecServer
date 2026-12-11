using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class CachedEpgServiceTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("rtsp-epg-cache-").FullName;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly FakeEpgService _source = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_InvalidatesCachedProgramsAndCategoryWithoutCachedChannelIndex(bool useRefresh)
    {
        var service = CreateService();
        _cache.Set("unrelated", "keep");
        Assert.Equal("旧节目", Assert.Single(await service.GetChannelProgramsAsync("ch")).Title);
        Assert.Equal("旧节目", Assert.Single(await service.GetChannelsByCategoryAsync("新闻")).Name);

        if (useRefresh)
            await service.RefreshEpgDataAsync();
        else
            await service.SaveEpgDataAsync(CreateData("新节目"));

        Assert.Equal("新节目", Assert.Single(await service.GetChannelProgramsAsync("ch")).Title);
        Assert.Equal("新节目", Assert.Single(await service.GetChannelsByCategoryAsync("新闻")).Name);
        Assert.Equal("keep", _cache.Get<string>("unrelated"));
    }

    [Fact]
    public async Task Refresh_DoesNotCacheOldProgramsFromAnInFlightRead()
    {
        var service = CreateService();
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.ProgramReadGate = releaseRead.Task;
        var pendingRead = service.GetChannelProgramsAsync("ch");

        await service.RefreshEpgDataAsync();
        _source.ProgramReadGate = null;
        releaseRead.SetResult();

        Assert.Equal("旧节目", Assert.Single(await pendingRead).Title);
        Assert.Equal("新节目", Assert.Single(await service.GetChannelProgramsAsync("ch")).Title);
    }

    private CachedEpgService CreateService() => new(
        _source, _cache, NullLogger<CachedEpgService>.Instance, new ConfigurationService(_directory));

    private static EpgDataCache CreateData(string title) => new()
    {
        Channels = [new EpgChannel { Id = "ch", Name = title, Categories = ["新闻"] }],
        ChannelPrograms = new() { ["ch"] = [new EpgProgram { ChannelId = "ch", Title = title }] }
    };

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(_directory, recursive: true);
    }

    private sealed class FakeEpgService : IEpgService
    {
        private EpgDataCache _data = CreateData("旧节目");

        public Task? ProgramReadGate { get; set; }

        public Task<List<EpgChannel>> GetChannelsAsync() => Task.FromResult(_data.Channels);

        public async Task<List<EpgProgram>> GetChannelProgramsAsync(string channelId)
        {
            var programs = _data.ChannelPrograms[channelId];
            if (ProgramReadGate is { } gate)
                await gate;
            return programs;
        }

        public Task<List<EpgChannelWithPrograms>> GetAllChannelProgramsAsync() => Task.FromResult(new List<EpgChannelWithPrograms>());
        public Task<List<CurrentProgramInfo>> GetCurrentProgramsAsync() => Task.FromResult(new List<CurrentProgramInfo>());
        public Task RefreshEpgDataAsync(CancellationToken cancellationToken = default) => SaveEpgDataAsync(CreateData("新节目"));
        public Task<List<string>> GetCategoriesAsync() => Task.FromResult(new List<string> { "新闻" });
        public Task<List<EpgChannel>> GetChannelsByCategoryAsync(string category) =>
            Task.FromResult(_data.Channels.Where(channel => channel.Categories.Contains(category)).ToList());
        public Task<DateTime?> GetLastUpdateTimeAsync() => Task.FromResult<DateTime?>(_data.LastUpdateTime);

        public Task SaveEpgDataAsync(EpgDataCache epgData)
        {
            _data = epgData;
            return Task.CompletedTask;
        }
    }
}
