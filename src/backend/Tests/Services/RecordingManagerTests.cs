using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Services;

public class RecordingManagerTests : IDisposable
{
    private static readonly TimeZoneInfo BusinessTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
    private readonly string _tasksPath;
    private readonly RecordingTaskStore _store;
    private readonly RecordingManager _manager;
    private readonly RecordingNotifierFake _notifier = new();

    public RecordingManagerTests()
    {
        _tasksPath = Path.Combine(Path.GetTempPath(), $"rtsp-tasks-{Guid.NewGuid():N}.json");
        _store = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, _tasksPath);
        _manager = new RecordingManager(
            _store,
            new ConfigurationService(),
            new NoopRecordingService(),
            _notifier,
            new TaskErrorLogService(_notifier),
            NullLogger<RecordingManager>.Instance);
    }

    [Fact]
    public async Task CreateTaskAsync_ValidatesAndStoresTheSelectedChannelIdentity()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-source-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "rtsp://host/PLTV/1" });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var request = new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                ExpectedChannelSourceKey = channel.SourceKey,
                StartTime = start,
                EndTime = start.AddHours(1),
                PreferRtspLiveRecording = false
            };

            var created = await manager.CreateTaskAsync(request, CancellationToken.None);
            Assert.NotEqual(channel.Url, created.Url);
            Assert.Equal(channel.SourceKey, _store.GetById(created.Id)!.ChannelSourceKey);
            Assert.Equal(channel.SourceKey, Assert.Single(_notifier.Tasks).ChannelSourceKey);

            Assert.True(configuration.DeleteChannel(channel.Id));
            var replacement = configuration.AddChannel(channel with { Url = "rtsp://host/PLTV/2" });
            Assert.Equal(channel.Id, replacement.Id);
            var otherChannel = configuration.AddChannel(channel);
            Assert.Equal(channel.SourceKey, otherChannel.SourceKey);
            var exception = await Assert.ThrowsAsync<RecordingTaskStateConflictException>(() => manager.CreateTaskAsync(request with
            {
                StartTime = start.AddHours(2),
                EndTime = start.AddHours(3)
            }, CancellationToken.None));

            Assert.Contains("重新选择", exception.Message);
            Assert.Single(_store.GetAll());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TaskDto_OnlyDerivesLegacyIdentityFromSavedOriginalRtspSource()
    {
        var channel = new ChannelConfig { Name = "旧频道", Url = "rtsp://host/PLTV/1?token=secret" };
        var task = new RecordingTask
        {
            ChannelName = channel.Name,
            Url = channel.Url + "&playseek=20260102030405-20260102033505",
            RtspSourceUrl = channel.Url
        };

        Assert.Equal(channel.SourceKey, RecordingManager.ToDto(task).ChannelSourceKey);
        Assert.Null(RecordingManager.ToDto(task with { RtspSourceUrl = null }).ChannelSourceKey);
        Assert.Null(RecordingManager.ToDto(task with { RtspSourceUrl = null, Url = channel.Url }).ChannelSourceKey);
        Assert.Null(RecordingManager.ToDto(task with { ChannelName = string.Empty }).ChannelSourceKey);
    }

    [Fact]
    public void SourceBitrates_WeightByMediaTimeAndIgnorePlaybackDownloadSpeed()
    {
        var start = DateTimeOffset.UtcNow;
        var task = new RecordingTask
        {
            ChannelId = 1, ChannelSourceKey = "source", Status = RecordingStatus.Completed,
            StartTime = start, EndTime = start.AddSeconds(30), StartedAt = start, FinishedAt = start.AddSeconds(1),
            BytesWritten = 125_000, PcrElapsedSeconds = 10, TsCheck = new TsCheckSummary { BitrateKbps = 5000 }
        };
        _store.Add(task);
        _store.Add(task with { IsHls = true, PcrElapsedSeconds = null, BytesWritten = 750_000 });
        _store.Add(task with { IsLive = true, PcrElapsedSeconds = null, ChannelSourceKey = "replacement" });
        _store.Add(task with { Status = RecordingStatus.Failed });
        _store.Add(task with { IsSkipped = true });
        _store.Add(task with { BytesWritten = 0 });
        _store.Add(task with { ChannelSourceKey = null });

        var probes = new ChannelProbeService(new NoopRecordingService(), new ConfigurationService(), NullLogger<ChannelProbeService>.Instance);
        var rates = _manager.GetSourceBitrates(probes);
        Assert.Equal(175, Assert.Single(rates, rate => rate.ChannelSourceKey == "source").BitrateKbps);
        Assert.Equal(5000, Assert.Single(rates, rate => rate.ChannelSourceKey == "replacement").BitrateKbps);
        Assert.DoesNotContain(rates, rate => string.IsNullOrWhiteSpace(rate.ChannelSourceKey));
    }

    [Fact]
    public async Task CreateTaskAsync_UsesConfiguredBusinessTimeZoneInTaskName()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-timezone-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "广东卫视",
                Url = "rtsp://example.test/PLTV/1.smil"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);

            // 请求是 UTC，业务时区默认 Asia/Shanghai，文件名应按 UTC+8 生成。
            var start = new DateTimeOffset(2026, 12, 3, 11, 12, 19, TimeSpan.Zero);
            var end = new DateTimeOffset(2026, 12, 3, 11, 13, 35, TimeSpan.Zero);

            var task = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                TaskName = "Playback"
            }, CancellationToken.None);

            Assert.Contains("广东卫视_20261203191219_20261203191335", task.TaskName);
            Assert.Contains("playseek=20261203191219-20261203191335", task.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTaskAsync_ZteRtspUsesConfiguredPlatformOffset()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-zte-timezone-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { ZteTimeOffsetHours = 2 });
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "ZTE",
                Url = "rtsp://host/live"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var end = start.AddMinutes(30);
            var expectedStart = start.ToOffset(TimeSpan.FromHours(2)).ToString("yyyyMMdd'T'HHmmsszzz");

            var task = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                TaskName = "Playback",
                PreferRtspLiveRecording = false
            }, CancellationToken.None);

            Assert.False(task.IsLive);
            Assert.Equal($"rtsp://host/live?starttime={expectedStart}", task.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTaskAsync_RtspLiveAndPlaybackRespectTaskOptions()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-options-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest
            {
                PreferRtspLiveRecording = true, AllowRtspPlaybackExtension = true
            });
            var channel = configuration.AddChannel(new ChannelConfig { Name = "Huawei", Url = "rtsp://host/PLTV/1" });
            var manager = new RecordingManager(_store, configuration, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
            var now = DateTimeOffset.UtcNow;
            var live = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id, StartTime = now.AddMinutes(5), EndTime = now.AddMinutes(30)
            }, CancellationToken.None);
            var playback = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id, StartTime = now.AddSeconds(-2), EndTime = now.AddMinutes(30),
                AllowRtspPlaybackExtension = false
            }, CancellationToken.None);

            Assert.True(live.IsLive);
            Assert.Equal(channel.Url, live.Url);
            var delayed = await manager.PreparePendingRtspTaskAsync(live.Id, live.StartTime.AddSeconds(2), CancellationToken.None);
            Assert.NotNull(delayed);
            Assert.False(delayed.IsLive);
            Assert.Contains("playseek=", delayed.Url);
            Assert.False(playback.IsLive);
            Assert.Contains("playseek=", playback.Url);
            Assert.DoesNotContain("20991231235959", playback.Url);
            Assert.False(RecordingManager.CanExtendRtspPlayback(playback));
            Assert.True(configuration.GetAppConfig().AllowRtspPlaybackExtension);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RetryTask_PreservesRtspOptionsAfterConfigChangesAndReload()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-options-retry-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig { Name = "Huawei", Url = "rtsp://host/PLTV/1" });
            var start = DateTimeOffset.UtcNow.AddHours(-2);
            var tasksPath = Path.Combine(directory.FullName, "tasks.json");
            RecordingTask original;
            using (var store = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, tasksPath))
            {
                original = store.Add(new RecordingTask
                {
                    ChannelId = channel.Id, ChannelName = channel.Name, Url = channel.Url,
                    StartTime = start, EndTime = start.AddHours(1), Status = RecordingStatus.Failed,
                    PreferRtspLiveRecording = false, AllowRtspPlaybackExtension = false
                });
            }
            configuration.UpdateAppConfig(new AppConfigUpdateRequest
            {
                PreferRtspLiveRecording = true, AllowRtspPlaybackExtension = true
            });
            using var reloadedStore = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, tasksPath);
            var manager = new RecordingManager(reloadedStore, configuration, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);

            var retry = await manager.RetryTaskAsync(original.Id, CancellationToken.None);

            Assert.NotNull(retry);
            Assert.False(retry.PreferRtspLiveRecording);
            Assert.False(retry.AllowRtspPlaybackExtension);
            Assert.DoesNotContain("20991231235959", retry.Url);
            Assert.True(configuration.GetAppConfig().AllowRtspPlaybackExtension);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("rtp://239.1.1.1:8000")]
    [InlineData("http://udpxy.example.com:5140/rtp/239.1.1.1:8000")]
    public async Task StartLiveTask_UsesActualStartTimeInTaskName(string sourceUrl)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-live-start-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest
            {
                RecordPath = directory.FullName,
                WriteRecordingLog = false,
                HuaweiTimeOffsetHours = -7,
                ZteTimeOffsetHours = 12
            });
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "测试直播",
                Url = sourceUrl
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);

            var scheduledStart = DateTimeOffset.UtcNow.AddMinutes(-5);
            var created = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = scheduledStart,
                EndTime = DateTimeOffset.UtcNow.AddHours(1),
                TaskName = "Live"
            }, CancellationToken.None);

            var scheduledStartLocal = TimeZoneInfo.ConvertTime(scheduledStart, BusinessTimeZone);
            Assert.True(created.IsLive);
            Assert.False(created.IsLookback);
            Assert.Equal(RecordingStatus.Pending, created.Status);
            Assert.Equal(sourceUrl, created.Url);
            Assert.Equal(scheduledStart, created.StartTime);
            Assert.Equal($"Live_测试直播_{scheduledStartLocal:yyyyMMddHHmmss}", created.TaskName);
            Assert.Contains(_notifier.Tasks, update => update.Id == created.Id && !update.IsLookback &&
                update.Status == RecordingStatus.Pending);
            Assert.True(await manager.TryStartTaskAsync(created, CancellationToken.None));

            var started = _store.GetById(created.Id);
            Assert.NotNull(started);
            Assert.NotNull(started.StartedAt);
            var actualStartLocal = TimeZoneInfo.ConvertTime(started.StartedAt!.Value, BusinessTimeZone);
            Assert.Equal($"Live_测试直播_{actualStartLocal:yyyyMMddHHmmss}", started.TaskName);
            Assert.NotEqual(created.TaskName, started.TaskName);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("udp://239.1.1.1:8000", true)]
    [InlineData("rtp://239.1.1.1:8000", false)]
    [InlineData("http://udpxy.example.com:5140/udp/239.1.1.1:8000", true)]
    [InlineData("http://udpxy.example.com:5140/rtp/239.1.1.1:8000", true)]
    public async Task CreateTaskAsync_LookbackOnLiveSourceFailsImmediately(string sourceUrl, bool paddedEndInFuture)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-lookback-live-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var channel = configuration.AddChannel(new ChannelConfig { Name = "直播", Url = sourceUrl });
        var recordingService = new BlockingRecordingService();
        var manager = CreateManager(configuration, recordingService);
        RecordingTask? created = null;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var programEnd = now.AddSeconds(-10);
            var end = paddedEndInFuture ? programEnd.AddMinutes(5) : programEnd;
            Assert.True(programEnd < now);
            Assert.Equal(paddedEndInFuture, end > now);

            created = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = now.AddMinutes(-30),
                EndTime = end,
                IsLookback = true
            }, CancellationToken.None);

            AssertFailedLookback(created);
            Assert.False(await manager.TryStartTaskAsync(created, CancellationToken.None));
            Assert.False(manager.IsActive(created.Id));
            Assert.False(recordingService.Started.Task.IsCompleted);
            Assert.DoesNotContain(_notifier.Tasks, update => update.Id == created.Id && update.Status == RecordingStatus.Recording);
        }
        finally
        {
            if (created is not null && manager.IsActive(created.Id))
                await manager.StopTaskAsync(created.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("udp://239.1.1.1:8000", true)]
    [InlineData("http://udpxy.example.com:5140/rtp/239.1.1.1:8000", false)]
    public async Task TryStartTaskAsync_PendingLookbackOnLiveSourceFailsSafely(string sourceUrl, bool markedLive)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-lookback-guard-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new BlockingRecordingService();
        var manager = CreateManager(configuration, recordingService);
        var now = DateTimeOffset.UtcNow;
        var task = _store.Add(new RecordingTask
        {
            Url = sourceUrl,
            TaskName = "lookback-guard",
            IsLive = markedLive,
            IsLookback = true,
            StartTime = now.AddMinutes(-30),
            EndTime = now.AddMinutes(5),
            Status = RecordingStatus.Pending
        });
        try
        {
            Assert.False(await manager.TryStartTaskAsync(task, CancellationToken.None));

            var failed = _store.GetById(task.Id);
            Assert.NotNull(failed);
            AssertFailedLookback(failed);
            Assert.False(manager.IsActive(task.Id));
            Assert.False(recordingService.Started.Task.IsCompleted);
            Assert.DoesNotContain(_notifier.Tasks, update => update.Id == task.Id && update.Status == RecordingStatus.Recording);
        }
        finally
        {
            if (manager.IsActive(task.Id))
                await manager.StopTaskAsync(task.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateTaskAsync_NearRealTimeHlsHonorsLookbackIntent(bool isLookback)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-lookback-hls-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { ZteTimeOffsetHours = 0 });
            const string sourceUrl = "http://host/live.m3u8?token=abc";
            var channel = configuration.AddChannel(new ChannelConfig { Name = "HLS", Url = sourceUrl });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var now = DateTimeOffset.UtcNow;
            var start = now.AddSeconds(-10);
            var end = now.AddMinutes(5);

            var task = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                IsLookback = isLookback
            }, CancellationToken.None);

            Assert.Equal(RecordingStatus.Pending, task.Status);
            Assert.Equal(isLookback, task.IsLookback);
            Assert.True(task.IsHls);
            Assert.Equal(!isLookback, task.IsLive);
            Assert.Equal(start, task.StartTime);
            Assert.Equal(end, task.EndTime);
            var expectedUrl = isLookback
                ? $"{sourceUrl}&starttime={start:yyyyMMddHHmmss}&endtime={end:yyyyMMddHHmmss}"
                : sourceUrl;
            Assert.Equal(expectedUrl, task.Url);
            Assert.Contains(_notifier.Tasks, update => update.Id == task.Id && update.IsLookback == isLookback &&
                update.IsLive == !isLookback && update.Status == RecordingStatus.Pending);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTaskAsync_HlsCatchupBuildsTimeShiftUrl()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-hls-catchup-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "HLS",
                Url = "http://host/live.m3u8?token=abc"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(-2);
            var end = start.AddMinutes(5);
            var startLocal = TimeZoneInfo.ConvertTime(start, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");
            var endLocal = TimeZoneInfo.ConvertTime(end, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");

            var task = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                TaskName = "Playback"
            }, CancellationToken.None);

            Assert.True(task.IsHls);
            Assert.False(task.IsLive);
            Assert.Equal(
                $"http://host/live.m3u8?token=abc&starttime={startLocal}&endtime={endLocal}",
                task.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTaskAsync_HuaweiHlsUsesHuaweiOffset()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-huawei-hls-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "Huawei HLS",
                Url = "http://host/TVOD/live.m3u8?token=abc"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(-2);
            var end = start.AddMinutes(5);
            var startHuawei = start.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss");
            var endHuawei = end.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMddHHmmss");

            var task = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                TaskName = "Playback"
            }, CancellationToken.None);

            Assert.True(task.IsHls);
            Assert.False(task.IsLive);
            Assert.Equal(
                $"http://host/TVOD/live.m3u8?token=abc&starttime={startHuawei}&endtime={endHuawei}",
                task.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_UpdatesPendingHlsCatchupUrl()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "HLS",
            Url = "http://host/live.m3u8?starttime=old&endtime=old",
            TaskName = "task",
            DisplayName = "task",
            IsLive = false,
            IsHls = true,
            StartTime = start,
            EndTime = start.AddHours(1),
            Status = RecordingStatus.Pending
        });
        var newEnd = start.AddHours(2);
        var startUtc = TimeZoneInfo.ConvertTime(start, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");
        var endUtc = TimeZoneInfo.ConvertTime(newEnd, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(newEnd, updated!.EndTime);
        Assert.Equal(
            $"http://host/live.m3u8?starttime={startUtc}&endtime={endUtc}",
            updated.Url);
    }

    [Fact]
    public async Task UpdateTaskEndTime_AllowsPastHlsCatchupWindow()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "HLS",
            Url = "http://host/live.m3u8?starttime=old&endtime=old",
            TaskName = "task",
            DisplayName = "task",
            IsLive = false,
            IsHls = true,
            StartTime = start,
            EndTime = start.AddMinutes(5),
            Status = RecordingStatus.Pending
        });
        var newEnd = start.AddMinutes(10);
        var startUtc = TimeZoneInfo.ConvertTime(start, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");
        var endUtc = TimeZoneInfo.ConvertTime(newEnd, TimeZoneInfo.Utc).ToString("yyyyMMddHHmmss");

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(newEnd, updated!.EndTime);
        Assert.Equal(
            $"http://host/live.m3u8?starttime={startUtc}&endtime={endUtc}",
            updated.Url);
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsRecordingHlsCatchup()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "HLS",
            Url = "http://host/live.m3u8?starttime=old&endtime=old",
            TaskName = "task",
            DisplayName = "task",
            IsLive = false,
            IsHls = true,
            StartTime = start,
            EndTime = start.AddHours(1),
            Status = RecordingStatus.Recording
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None));

        Assert.Contains("HLS 回放任务开始后无法修改结束时间", exception.Message);
    }

    [Fact]
    public async Task UpdateTaskEndTime_UpdatesPendingLiveTask()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));
        var newEnd = start.AddHours(2);

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(newEnd, updated!.EndTime);
        Assert.Equal(newEnd, _store.GetById(task.Id)!.EndTime);
        Assert.Single(_notifier.Tasks);
    }

    [Fact]
    public async Task UpdateTaskEndTime_UpdatesPendingPlaybackTask()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: false, start, start.AddHours(1));
        var newEnd = start.AddHours(2);

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(newEnd, updated!.EndTime);
        Assert.Equal(newEnd, _store.GetById(task.Id)!.EndTime);
        var startLocal = TimeZoneInfo.ConvertTime(start, BusinessTimeZone).ToString("yyyyMMddHHmmss");
        Assert.Equal($"rtsp://host/PLTV/1.smil?playseek={startLocal}-20991231235959", updated.Url);
        Assert.Single(_notifier.Tasks);
    }

    [Fact]
    public async Task UpdateTaskEndTime_UpdatesRecordingPlaybackTask()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var task = AddTask(isLive: false, start, start.AddHours(1), RecordingStatus.Recording);
        var newEnd = DateTimeOffset.UtcNow.AddHours(1);

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal(newEnd, updated!.EndTime);
        Assert.Equal(task.Url, updated.Url);
        Assert.Single(_notifier.Tasks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UpdateTaskEndTime_ActivePlaybackUsesUpdatedWallClockEnd(bool extend)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-playback-wall-end-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ProgressBlockingRecordingService();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var now = DateTimeOffset.UtcNow;
        var start = now.AddSeconds(-10);
        var oldEnd = now.AddSeconds(30);
        var newEnd = oldEnd.AddSeconds(extend ? 10 : -10);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "CCTV-1",
            Url = $"rtsp://host/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-20991231235959",
            TaskName = "active-wall-playback", DisplayName = "active-wall-playback",
            IsLive = false, StartTime = start, EndTime = oldEnd
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(recordingService.TargetDuration);
            // A large PCR must not override the wall-clock policy for this session.
            recordingService.ReportProgress(120, 1_000);
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);
            Assert.Equal(newEnd, updated!.EndTime);

            manager.StopSessionsDue(extend ? oldEnd.AddSeconds(1) : newEnd.AddMilliseconds(-1));
            Assert.False(recordingService.RecordingCancellation.IsCancellationRequested);
            Assert.True(manager.IsActive(task.Id));
            manager.StopSessionsDue(newEnd);

            await recordingService.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(SpinWait.SpinUntil(() => !manager.IsActive(task.Id), TimeSpan.FromSeconds(2)));
            Assert.Equal(RecordingStatus.Completed, manager.GetTask(task.Id)!.Status);
            Assert.Equal(120d, manager.GetTask(task.Id)!.PcrElapsedSeconds);
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task UpdateTaskEndTime_LatePlaybackUsesUpdatedPcrOrWallClockDuration(bool extend, bool usePcr)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-late-dynamic-end-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ProgressBlockingRecordingService();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var oldDuration = TimeSpan.FromSeconds(20);
        var newDuration = TimeSpan.FromSeconds(extend ? 30 : 10);
        var newEnd = start + newDuration;
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "CCTV-1",
            Url = $"rtsp://host/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-20991231235959",
            TaskName = "late-dynamic-playback", DisplayName = "late-dynamic-playback",
            IsLive = false, StartTime = start, EndTime = start + oldDuration
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(recordingService.TargetDuration);
            var startedAt = manager.GetTask(task.Id)!.StartedAt!.Value;
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);
            Assert.Equal(newEnd, updated!.EndTime);

            var beforeStop = extend ? oldDuration.TotalSeconds + 1 : newDuration.TotalSeconds - 1;
            recordingService.ReportProgress(usePcr ? beforeStop : 1, 1_000);
            if (!usePcr) recordingService.ReportProgress(null, 1_000);
            manager.StopSessionsDue(usePcr ? startedAt : startedAt.AddSeconds(beforeStop));
            Assert.False(recordingService.RecordingCancellation.IsCancellationRequested);
            Assert.True(manager.IsActive(task.Id));

            if (usePcr) recordingService.ReportProgress(newDuration.TotalSeconds, 2_000);
            manager.StopSessionsDue(usePcr ? startedAt : startedAt + newDuration);
            await recordingService.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(SpinWait.SpinUntil(() => !manager.IsActive(task.Id), TimeSpan.FromSeconds(2)));
            Assert.Equal(RecordingStatus.Completed, manager.GetTask(task.Id)!.Status);
            Assert.Equal(usePcr ? newDuration.TotalSeconds : 1d, manager.GetTask(task.Id)!.PcrElapsedSeconds);
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task UpdateTaskEndTime_RealRtspPlaybackStopsAtUpdatedPcrDuration(bool extend, bool useRtp, bool fixedEnd)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var directory = Directory.CreateTempSubdirectory("rtsp-manager-loopback-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest
        {
            RecordPath = directory.FullName,
            WriteRecordingLog = false,
            RecordingTransport = useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP"
        });
        var manager = new RecordingManager(_store, configuration, new RtspRecordingService(), _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        const int oldDuration = 300;
        var newDuration = extend ? 450 : 150;
        var newEnd = start.AddSeconds(newDuration);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "Loopback",
            Url = $"rtsp://127.0.0.1:{port}/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-{(fixedEnd ? start.AddSeconds(oldDuration).ToString("yyyyMMddHHmmss") : "20991231235959")}",
            TaskName = "loopback-playback", DisplayName = "loopback-playback",
            IsLive = false, StartTime = start, EndTime = start.AddSeconds(oldDuration),
            AllowRtspPlaybackExtension = !fixedEnd
        });
        var sentPayloads = new List<byte[]>();

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, deadline.Token));
            var started = manager.GetTask(task.Id)!;
            Assert.Equal(RecordingStatus.Recording, started.Status);
            Assert.NotNull(started.StartedAt);
            Assert.NotNull(started.FilePath);
            var outputPath = started.FilePath!;

            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = client.GetStream();
            using var requests = new StreamReader(stream, leaveOpen: true);
            foreach (var method in new[] { "DESCRIBE", "SETUP", "PLAY" })
            {
                var line = await requests.ReadLineAsync(deadline.Token);
                Assert.StartsWith(method + " ", line);
                do
                {
                    line = await requests.ReadLineAsync(deadline.Token);
                    Assert.NotNull(line);
                } while (line.Length > 0);
                await stream.WriteAsync("RTSP/1.0 200 OK\r\n\r\n"u8.ToArray(), deadline.Token);
            }

            await SendLoopbackPcrAndWaitAsync(stream, manager, task.Id, sentPayloads, 0, useRtp, deadline.Token);
            await SendLoopbackPcrAndWaitAsync(stream, manager, task.Id, sentPayloads, 90, useRtp, deadline.Token);
            if (fixedEnd)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    manager.UpdateTaskEndTimeAsync(task.Id, start.AddSeconds(oldDuration + 1), deadline.Token));
            }
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, newEnd, deadline.Token);
            Assert.NotNull(updated);
            Assert.Equal(newEnd, updated.EndTime);
            Assert.Equal(task.Url, updated.Url);

            manager.StopSessionsDue(DateTimeOffset.UtcNow);
            Assert.True(manager.IsActive(task.Id));
            if (extend)
            {
                // PCR passes the old 300-second endpoint while the real connection remains open.
                await SendLoopbackPcrAndWaitAsync(stream, manager, task.Id, sentPayloads, 310, useRtp, deadline.Token);
                manager.StopSessionsDue(DateTimeOffset.UtcNow);
                Assert.True(manager.IsActive(task.Id));
                var crossed = manager.GetTask(task.Id)!;
                Assert.Equal(RecordingStatus.Recording, crossed.Status);
                Assert.Equal(310d, crossed.PcrElapsedSeconds);
                var bytesAtOldEnd = crossed.BytesWritten;
                var fileSizeAtOldEnd = new FileInfo(outputPath).Length;

                // Further PCR and bytes must be processed after crossing the old endpoint.
                await SendLoopbackPcrAndWaitAsync(stream, manager, task.Id, sentPayloads, 320, useRtp, deadline.Token, payloadCount: 2);
                var growing = manager.GetTask(task.Id)!;
                Assert.Equal(RecordingStatus.Recording, growing.Status);
                Assert.True(growing.BytesWritten > bytesAtOldEnd);
                Assert.True(new FileInfo(outputPath).Length > fileSizeAtOldEnd);
                manager.StopSessionsDue(DateTimeOffset.UtcNow);
                Assert.True(manager.IsActive(task.Id));
            }

            Assert.True(manager.IsActive(task.Id));
            Assert.True((DateTimeOffset.UtcNow - started.StartedAt!.Value).TotalSeconds < newDuration);
            var finalPayload = BuildLoopbackPcrPayload(newDuration);
            await SendLoopbackMediaAsync(stream, finalPayload, useRtp, deadline.Token);
            sentPayloads.Add(finalPayload);
            // The server keeps the connection open; reaching the new PCR must stop it without a manual tick.
            var teardown = await requests.ReadLineAsync(deadline.Token);
            Assert.StartsWith("TEARDOWN ", teardown);
            await WaitForConditionAsync(() => !manager.IsActive(task.Id), deadline.Token);

            var finished = manager.GetTask(task.Id)!;
            var expected = TsPacketBuilder.Concatenate(sentPayloads.ToArray());
            Assert.Equal(RecordingStatus.Completed, finished.Status);
            Assert.Null(finished.ErrorMessage);
            Assert.Equal((double)newDuration, finished.PcrElapsedSeconds);
            Assert.Equal(expected.Length, finished.BytesWritten);
            Assert.Equal(expected.Length, new FileInfo(outputPath).Length);
            Assert.Equal(expected, await File.ReadAllBytesAsync(outputPath, deadline.Token));
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_RealRtspBurstReportsPcrBeforeSourceStalls()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var directory = Directory.CreateTempSubdirectory("rtsp-manager-burst-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest
        {
            RecordPath = directory.FullName,
            WriteRecordingLog = false,
            RecordingTransport = "MP2T/TCP"
        });
        var manager = new RecordingManager(_store, configuration, new RtspRecordingService(), _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "Loopback",
            Url = $"rtsp://127.0.0.1:{port}/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-20991231235959",
            TaskName = "burst-playback", DisplayName = "burst-playback",
            IsLive = false, StartTime = start, EndTime = start.AddSeconds(600)
        });
        var warmup = TsPacketBuilder.WithoutPcr();
        var first = TsPacketBuilder.WithPcr(0);
        var second = TsPacketBuilder.Concatenate(Enumerable.Range(0, 348)
            .Select(index => index == 0 ? TsPacketBuilder.WithPcr(300 * 27_000_000L) : TsPacketBuilder.WithoutPcr())
            .ToArray());
        var expected = TsPacketBuilder.Concatenate(warmup, first, second);

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, deadline.Token));
            var started = manager.GetTask(task.Id)!;
            Assert.NotNull(started.FilePath);
            var outputPath = started.FilePath!;
            using var client = await listener.AcceptTcpClientAsync(deadline.Token);
            await using var stream = client.GetStream();
            using var requests = new StreamReader(stream, leaveOpen: true);
            foreach (var method in new[] { "DESCRIBE", "SETUP", "PLAY" })
            {
                var line = await requests.ReadLineAsync(deadline.Token);
                Assert.StartsWith(method + " ", line);
                do
                {
                    line = await requests.ReadLineAsync(deadline.Token);
                    Assert.NotNull(line);
                } while (line.Length > 0);
                await stream.WriteAsync("RTSP/1.0 200 OK\r\n\r\n"u8.ToArray(), deadline.Token);
            }

            // Establish a known progress-report boundary without publishing any PCR.
            // This avoids making the timing assertion depend on RTSP handshake/JIT speed.
            await Task.Delay(TimeSpan.FromMilliseconds(1100), deadline.Token);
            await SendLoopbackMediaAsync(stream, warmup, false, deadline.Token);
            await WaitForConditionAsync(() => (manager.GetTask(task.Id)?.BytesWritten ?? 0) >= warmup.Length, deadline.Token);
            Assert.Null(manager.GetTask(task.Id)!.PcrElapsedSeconds);
            var elapsed = Stopwatch.StartNew();
            await SendLoopbackMediaAsync(stream, first, false, deadline.Token);
            await SendLoopbackMediaAsync(stream, second, false, deadline.Token);
            // The second PCR frame overflows the batch; the previous frames reach disk only
            // after the recorder has received and parsed the second one. No more media is sent.
            await WaitForConditionAsync(() => File.Exists(outputPath) && new FileInfo(outputPath).Length >= warmup.Length + first.Length, deadline.Token);
            Assert.True(elapsed.Elapsed < TimeSpan.FromMilliseconds(950), "The PCR burst must be processed within one second.");
            Assert.True(manager.IsActive(task.Id));
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, start.AddSeconds(200), deadline.Token);
            Assert.NotNull(updated);

            // A stalled source must not need another media frame or a one-second throttle
            // before the manager can observe the already received 300-second PCR.
            while (manager.GetTask(task.Id)?.PcrElapsedSeconds != 300d && elapsed.Elapsed < TimeSpan.FromMilliseconds(950))
            {
                await Task.Delay(5, deadline.Token);
            }
            Assert.Equal(300d, manager.GetTask(task.Id)!.PcrElapsedSeconds);
            Assert.True(elapsed.Elapsed < TimeSpan.FromMilliseconds(1000), "PCR progress must be reported within the first second.");
            Assert.True((DateTimeOffset.UtcNow - started.StartedAt!.Value).TotalSeconds < 200);
            manager.StopSessionsDue(DateTimeOffset.UtcNow);
            var teardown = await requests.ReadLineAsync(deadline.Token);
            Assert.StartsWith("TEARDOWN ", teardown);
            await WaitForConditionAsync(() => !manager.IsActive(task.Id), deadline.Token);

            var finished = manager.GetTask(task.Id)!;
            Assert.Equal(RecordingStatus.Completed, finished.Status);
            Assert.Null(finished.ErrorMessage);
            Assert.Equal(300d, finished.PcrElapsedSeconds);
            Assert.Equal(expected.Length, finished.BytesWritten);
            Assert.Equal(expected, await File.ReadAllBytesAsync(outputPath, deadline.Token));
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(188L)]
    public async Task LiveRtsp_EarlyEndOfStreamFailsAndPreservesBytes(long bytesWritten)
    {
        var service = new ControlledCompletionRecordingService();
        var manager = CreateManager(new ConfigurationService(), service);
        var start = DateTimeOffset.UtcNow;
        var task = _store.Add(new RecordingTask
        {
            Url = "rtsp://host/live",
            TaskName = "early-eof",
            IsLive = true,
            StartTime = start,
            EndTime = start.AddMinutes(30)
        });

        // RTSP 收流层遇到正常 EOF 时返回成功，是否提前结束由任务管理器判断。
        service.Result.SetResult(new RecordingResult { Success = true, BytesWritten = bytesWritten });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await manager.TryStartTaskAsync(task, deadline.Token, new AppConfig { WriteRecordingLog = false }));
        await WaitForConditionAsync(() => !manager.IsActive(task.Id), deadline.Token);

        var finished = _store.GetById(task.Id)!;
        Assert.Equal(RecordingStatus.Failed, finished.Status);
        Assert.Contains("提前断流", finished.ErrorMessage);
        Assert.Equal(bytesWritten, finished.BytesWritten);
    }

    [Fact]
    public async Task AutoRetry_RtspLiveKeepsModeAndWritesNewFilesUntilLimit()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-auto-retry-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            config.UpdateAppConfig(new AppConfigUpdateRequest
            {
                RecordPath = directory.FullName, MaxAutoRetries = 1, WriteRecordingLog = true
            });
            var channel = config.AddChannel(new ChannelConfig { Name = "直播", Url = "rtsp://host/live" });
            var manager = CreateManager(config, new FileWritingRecordingService());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var now = DateTimeOffset.UtcNow;
            var original = _store.Add(new RecordingTask
            {
                TaskName = "断流", ChannelId = channel.Id, ChannelSourceKey = channel.SourceKey,
                Url = channel.Url, RtspSourceUrl = channel.Url, IsLive = true, PreferRtspLiveRecording = true,
                StartTime = now, EndTime = now.AddMinutes(5), TimerId = 7, TimerWindowStart = now
            });
            Assert.True(await manager.TryStartTaskAsync(original, deadline.Token));
            await WaitForConditionAsync(() => !manager.IsActive(original.Id), deadline.Token);
            var failed = _store.GetById(original.Id)!;
            var originalLog = Path.ChangeExtension(failed.FilePath!, ".log");
            var logBytes = await File.ReadAllBytesAsync(originalLog, deadline.Token);
            Assert.Equal(RecordingStatus.Failed, failed.Status);
            Assert.Equal(1, failed.BytesWritten);
            var retry = Assert.Single(manager.GetPendingTasks());
            Assert.Equal(original.Id, retry.RetryOfTaskId);
            Assert.Equal(original.Id, retry.RetryRootTaskId);
            Assert.Equal(original.TimerWindowStart, retry.TimerWindowStart);
            Assert.Equal(failed.FinishedAt!.Value.AddSeconds(10), retry.RetryNotBefore);
            Assert.Equal(1, retry.AutoRetryAttempt);
            Assert.Null(retry.FilePath);
            Assert.Equal(0, retry.BytesWritten);
            Assert.False(await manager.TryStartTaskAsync(retry, deadline.Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RetryTaskAsync(original.Id, deadline.Token));
            var until = retry.RetryNotBefore!.Value;
            var preview = manager.PreviewConflicts(new() { From = now, Until = until }, now);
            Assert.Equal(0, preview.PeakWriters);
            Assert.True((await manager.PreparePendingRtspTaskAsync(retry.Id, until, deadline.Token))!.IsLive);

            // 跳过真实退避，不改变原节目时段。
            var ready = _store.TryUpdate(retry.Id, task => task with { RetryNotBefore = now })!;
            Assert.True(await manager.TryStartTaskAsync(ready, deadline.Token));
            await WaitForConditionAsync(() => !manager.IsActive(ready.Id), deadline.Token);
            var second = _store.GetById(ready.Id)!;
            Assert.Equal(RecordingStatus.Failed, second.Status);
            Assert.Equal(Path.Combine(directory.FullName, "断流_2.ts"), second.FilePath);
            Assert.True(File.Exists(Path.ChangeExtension(second.FilePath, ".log")));
            Assert.Equal(new byte[] { 0x47 }, await File.ReadAllBytesAsync(failed.FilePath!, deadline.Token));
            Assert.Equal(logBytes, await File.ReadAllBytesAsync(originalLog, deadline.Token));
            Assert.Equal(failed, _store.GetById(original.Id));
            Assert.Empty(manager.GetPendingTasks());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task AutoRetry_PlaybackRequiresTransientFailureAndNoStopRequest(bool transient, bool stop)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-retry-playback-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            config.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, MaxAutoRetries = 2 });
            var channel = config.AddChannel(new ChannelConfig { Name = "回看", Url = "http://host/live.m3u8" });
            var service = new ControlledCompletionRecordingService();
            var manager = CreateManager(config, service);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var original = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id, IsLookback = true,
                StartTime = DateTimeOffset.UtcNow.AddHours(-2), EndTime = DateTimeOffset.UtcNow.AddHours(-1)
            }, deadline.Token);
            Assert.True(await manager.TryStartTaskAsync(original, deadline.Token));
            await service.Started.Task.WaitAsync(deadline.Token);
            var stopping = stop ? manager.StopTaskAsync(original.Id, deadline.Token) : Task.CompletedTask;
            service.Result.SetResult(new RecordingResult { ErrorMessage = "失败", RetryableSourceFailure = transient });
            await stopping;
            await WaitForConditionAsync(() => !manager.IsActive(original.Id), deadline.Token);
            if (stop || !transient)
            {
                Assert.Empty(manager.GetPendingTasks());
                return;
            }

            var retry = Assert.Single(manager.GetPendingTasks());
            Assert.Equal(original.Url, retry.Url);
            Assert.Equal(original.StartTime, retry.StartTime);
            Assert.Equal(original.EndTime, retry.EndTime);
            Assert.Equal(RecordingStatus.Stopped, (await manager.CancelAutoRetryAsync(retry.Id))!.Status);
            await Assert.ThrowsAsync<RecordingTaskStateConflictException>(() => manager.CancelAutoRetryAsync(retry.Id));
            Assert.False(await manager.TryStartTaskAsync(retry, deadline.Token));
            Assert.Empty(manager.GetPendingTasks());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsExtensionAfterCompletionDecision()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-finalize-race-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ControlledCompletionRecordingService();
        using var logger = new BlockingCompletionLogger();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), logger);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "Loopback", Url = "rtsp://host/play?starttime=old",
            TaskName = "finalize-race", DisplayName = "finalize-race", IsLive = false,
            StartTime = start, EndTime = start.AddSeconds(60)
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recordingService.Result.TrySetResult(new RecordingResult { Success = true, BytesWritten = 188, PcrElapsedSeconds = 30 });
            // The old implementation logs after deciding against the old end time but before committing status.
            await logger.CompletionLogged.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var extension = Task.Run(() => manager.UpdateTaskEndTimeAsync(task.Id, start.AddSeconds(180), CancellationToken.None));
            var error = await Record.ExceptionAsync(async () => { await extension.WaitAsync(TimeSpan.FromSeconds(2)); });

            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal(task.EndTime, manager.GetTask(task.Id)!.EndTime);
            Assert.Equal(RecordingStatus.Completed, manager.GetTask(task.Id)!.Status);
        }
        finally
        {
            logger.AllowCompletion.Set();
            recordingService.Result.TrySetResult(new RecordingResult { Success = false, ErrorMessage = "cleanup" });
            await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(60, 180, 30, RecordingStatus.Failed)]
    [InlineData(43200, 150, 148.9, RecordingStatus.Completed)]
    public async Task UpdateTaskEndTime_LatestEndIsUsedForFinalValidation(
        int originalSeconds, int updatedSeconds, double pcrSeconds, RecordingStatus expectedStatus)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-finalize-updated-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ControlledCompletionRecordingService();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "Loopback", Url = "rtsp://host/play?starttime=old",
            TaskName = "finalize-updated", DisplayName = "finalize-updated", IsLive = false,
            StartTime = start, EndTime = start.AddSeconds(originalSeconds)
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, start.AddSeconds(updatedSeconds), CancellationToken.None);
            Assert.NotNull(updated);
            recordingService.Result.TrySetResult(new RecordingResult { Success = true, BytesWritten = 188, PcrElapsedSeconds = pcrSeconds });
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await WaitForConditionAsync(() => !manager.IsActive(task.Id), deadline.Token);

            var finished = manager.GetTask(task.Id)!;
            Assert.Equal(start.AddSeconds(updatedSeconds), finished.EndTime);
            Assert.Equal(expectedStatus, finished.Status);
            if (expectedStatus == RecordingStatus.Failed)
                Assert.Contains("录制时长不足", finished.ErrorMessage);
            else
                Assert.Null(finished.ErrorMessage);
        }
        finally
        {
            recordingService.Result.TrySetResult(new RecordingResult { Success = false, ErrorMessage = "cleanup" });
            await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(null, RecordingStatus.Stopped)]
    [InlineData("disk flush failed", RecordingStatus.Failed)]
    public async Task StopTask_ReportsWriteFailureInsteadOfStopped(string? errorMessage, RecordingStatus expectedStatus)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-manual-flush-error-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ProgressBlockingRecordingService(errorMessage);
        var errorLog = new TaskErrorLogService(_notifier);
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            errorLog, NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1, ChannelName = "Loopback", Url = "rtsp://host/play?starttime=old",
            TaskName = "manual-flush-error", DisplayName = "manual-flush-error", IsLive = false,
            StartTime = start, EndTime = start.AddMinutes(10)
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            recordingService.ReportProgress(0, 188);
            Assert.True(await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)));

            var finished = manager.GetTask(task.Id)!;
            Assert.Equal(expectedStatus, finished.Status);
            Assert.Equal(errorMessage, finished.ErrorMessage);
            Assert.Contains(_notifier.Tasks, item => item.Id == task.Id && item.Status == expectedStatus && item.ErrorMessage == errorMessage);
            if (errorMessage is null)
            {
                Assert.Empty(errorLog.GetSnapshot().Entries);
            }
            else
            {
                Assert.Contains(errorLog.GetSnapshot().Entries, item => item.TaskId == task.Id && item.Message.Contains(errorMessage));
            }
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_StopsLateStartedPlaybackAtUpdatedPcrDuration()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-playback-endtime-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ProgressBlockingRecordingService();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "CCTV-1",
            Url = $"rtsp://host/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-20991231235959",
            TaskName = "late-playback",
            DisplayName = "late-playback",
            IsLive = false,
            StartTime = start,
            EndTime = start.AddHours(2)
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Null(recordingService.TargetDuration);

            recordingService.ReportProgress(30, 1_000);
            var newEnd = start.AddMinutes(3);
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);

            Assert.NotNull(updated);
            Assert.Equal(newEnd, updated!.EndTime);
            manager.StopSessionsDue(DateTimeOffset.UtcNow);
            Assert.False(recordingService.Stopping.Task.IsCompleted);

            recordingService.ReportProgress(180, 6_000);
            manager.StopSessionsDue(DateTimeOffset.UtcNow);

            await recordingService.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(SpinWait.SpinUntil(
                () => manager.GetTask(task.Id)?.Status == RecordingStatus.Completed,
                TimeSpan.FromSeconds(2)));
            Assert.True(SpinWait.SpinUntil(() => !manager.IsActive(task.Id), TimeSpan.FromSeconds(2)));
            Assert.Equal(180d, manager.GetTask(task.Id)!.PcrElapsedSeconds);
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_StopsLateStartedPlaybackWhenPcrStopsAdvancing()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-playback-no-pcr-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var recordingService = new ProgressBlockingRecordingService();
        var manager = new RecordingManager(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-4);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "CCTV-1",
            Url = $"rtsp://host/PLTV/1.smil?playseek={start.UtcDateTime:yyyyMMddHHmmss}-20991231235959",
            TaskName = "late-playback-no-pcr",
            DisplayName = "late-playback-no-pcr",
            IsLive = false,
            StartTime = start,
            EndTime = start.AddHours(2)
        });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await recordingService.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var startedAt = manager.GetTask(task.Id)!.StartedAt!.Value;
            recordingService.ReportProgress(30, 1_000);
            recordingService.ReportProgress(null, 1_000);

            var newEnd = start.AddMinutes(3);
            var updated = await manager.UpdateTaskEndTimeAsync(task.Id, newEnd, CancellationToken.None);
            Assert.NotNull(updated);

            manager.StopSessionsDue(startedAt.AddSeconds(30));
            Assert.False(recordingService.Stopping.Task.IsCompleted);
            manager.StopSessionsDue(startedAt.AddMinutes(3));

            await recordingService.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(SpinWait.SpinUntil(
                () => manager.GetTask(task.Id)?.Status == RecordingStatus.Failed,
                TimeSpan.FromSeconds(2)));
            Assert.True(SpinWait.SpinUntil(() => !manager.IsActive(task.Id), TimeSpan.FromSeconds(2)));
        }
        finally
        {
            await manager.StopTaskAsync(task.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsExtendingRecordingPlaybackWithFixedEnd()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "CCTV-1",
            Url = "rtsp://host/PLTV/1.smil?playseek=20260102030405-20260102033505",
            TaskName = "task",
            DisplayName = "task",
            IsLive = false,
            StartTime = start,
            EndTime = start.AddHours(1),
            Status = RecordingStatus.Recording
        });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, start.AddHours(2), CancellationToken.None));

        Assert.Contains("固定结束时间", exception.Message);
    }

    [Fact]
    public async Task UpdateTaskTime_UpdatesPendingTaskNameAndTimesTogether()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-edit-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "Test Channel",
                Url = "rtsp://host/PLTV/1.smil"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var task = _store.Add(new RecordingTask
            {
                ChannelId = channel.Id,
                ChannelName = channel.Name,
                Url = channel.Url,
                TaskName = "Old_Test",
                DisplayName = "Old",
                StartTime = start,
                EndTime = start.AddMinutes(30),
                Status = RecordingStatus.Pending
            });
            var newStart = start.AddMinutes(20);
            var newEnd = start.AddHours(2);
            const string displayName = "New program";

            var updated = await manager.UpdateTaskTimeAsync(
                task.Id, newStart, newEnd, CancellationToken.None, displayName);

            Assert.NotNull(updated);
            Assert.Equal(newStart, updated!.StartTime);
            Assert.Equal(newEnd, updated.EndTime);
            Assert.Equal(displayName, updated.DisplayName);
            var startLocal = TimeZoneInfo.ConvertTime(newStart, BusinessTimeZone).ToString("yyyyMMddHHmmss");
            var endLocal = TimeZoneInfo.ConvertTime(newEnd, BusinessTimeZone).ToString("yyyyMMddHHmmss");
            Assert.Equal($"{displayName}_{channel.Name}_{startLocal}_{endLocal}", updated.TaskName);
            Assert.Equal(updated, _store.GetById(task.Id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateTaskTime_RenamePreservesFixedPlaybackUrlAndOverride(bool wasOverridden)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-3);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "频道",
            Url = "rtsp://host/PLTV/1.smil?playseek=20260102030405-20260102033505&token=keep",
            TaskName = "原名称",
            DisplayName = "原名称",
            AutoRecRuleId = 7,
            AutoRecOverride = wasOverridden,
            StartTime = start,
            EndTime = start.AddHours(1)
        });

        var renamed = await _manager.UpdateTaskTimeAsync(task.Id, new RecordingTaskTimeUpdateRequest
        {
            DisplayName = " 新名称 "
        }, CancellationToken.None);

        Assert.NotNull(renamed);
        Assert.Equal(task with { DisplayName = "新名称", TaskName = renamed.TaskName }, renamed);
        Assert.StartsWith("新名称_频道_", renamed.TaskName);
        Assert.Equal(renamed, _store.GetById(task.Id));
        Assert.Equal("新名称", Assert.Single(_notifier.Tasks).DisplayName);
    }

    [Fact]
    public async Task UpdateTaskTime_NameOnlyKeepsLatestAutoRecSchedule()
    {
        var now = DateTimeOffset.UtcNow;
        var original = AddTask(isLive: true, now.AddMinutes(-1), now.AddHours(1));
        _store.TryUpdate(original.Id, current => current with { AutoRecRuleId = 7 });
        var synced = await _manager.UpdateAutoRecTaskTimeAsync(original.Id, now.AddHours(2), now.AddHours(3), CancellationToken.None);
        Assert.NotNull(synced);

        var renamed = await _manager.UpdateTaskTimeAsync(original.Id, new RecordingTaskTimeUpdateRequest
        {
            DisplayName = "只改名"
        }, CancellationToken.None);

        Assert.NotNull(renamed);
        Assert.Equal(synced with { DisplayName = "只改名", TaskName = renamed.TaskName }, renamed);
        Assert.False(renamed.AutoRecOverride);
        Assert.False(await _manager.TryStartTaskAsync(original, CancellationToken.None));
    }

    [Fact]
    public async Task UpdateTaskTime_LegacyRenameAcceptsAValidRetryWithTheOriginalWindow()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-rename-retry-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "rtp://239.1.1.1:8000" });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var failed = _store.Add(new RecordingTask
            {
                ChannelId = channel.Id,
                ChannelName = channel.Name,
                Url = channel.Url,
                DisplayName = "原名称",
                StartTime = start,
                EndTime = start.AddHours(1),
                IsLive = true,
                Status = RecordingStatus.Failed
            });
            var retry = await manager.RetryTaskAsync(failed.Id, CancellationToken.None);
            Assert.NotNull(retry);

            var renamed = await manager.UpdateTaskTimeAsync(retry.Id, retry.StartTime, retry.EndTime, CancellationToken.None, "重试任务");

            Assert.NotNull(renamed);
            Assert.Equal(retry with { DisplayName = "重试任务", TaskName = renamed.TaskName }, renamed);
            Assert.Equal(failed, _store.GetById(failed.Id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskTime_RejectsStaleExpectedWindowWithoutApplyingAnyFields()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));
        var latest = _store.TryUpdate(task.Id, current => current with { EndTime = start.AddHours(2) });

        var exception = await Assert.ThrowsAsync<RecordingTaskStateConflictException>(() => _manager.UpdateTaskTimeAsync(task.Id,
            new RecordingTaskTimeUpdateRequest
            {
                StartTime = start.AddMinutes(15),
                DisplayName = "不应应用",
                ExpectedStartTime = task.StartTime,
                ExpectedEndTime = task.EndTime
            }, CancellationToken.None));

        Assert.Contains("任务时间已变化", exception.Message);
        Assert.Equal(latest, _store.GetById(task.Id));
        Assert.Empty(_notifier.Tasks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateTaskTime_RejectsExpiredPendingLiveWindow(bool extend)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var task = AddTask(isLive: true, start, start.AddHours(1));

        var exception = await Assert.ThrowsAsync<RecordingTaskStateConflictException>(() => _manager.UpdateTaskTimeAsync(task.Id,
            new RecordingTaskTimeUpdateRequest
            {
                EndTime = extend ? start.AddHours(3) : null,
                DisplayName = "不应应用"
            }, CancellationToken.None));

        Assert.Contains("晚于当前时间", exception.Message);
        Assert.Equal(task, _store.GetById(task.Id));
        Assert.Empty(_notifier.Tasks);
    }

    [Fact]
    public async Task UpdateAutoRecTaskTime_DoesNotOverwriteAnAlreadyManuallyEditedTask()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));
        _store.TryUpdate(task.Id, current => current with { AutoRecRuleId = 7 });
        var manual = await _manager.UpdateTaskTimeAsync(task.Id, new RecordingTaskTimeUpdateRequest
        {
            EndTime = start.AddHours(2),
            ExpectedStartTime = task.StartTime,
            ExpectedEndTime = task.EndTime
        }, CancellationToken.None);
        Assert.NotNull(manual);
        Assert.Equal(task.StartTime, manual.StartTime);
        Assert.Equal(start.AddHours(2), manual.EndTime);
        Assert.True(manual.AutoRecOverride);

        Assert.Null(await _manager.UpdateAutoRecTaskTimeAsync(task.Id, start.AddHours(3), start.AddHours(4), CancellationToken.None));
        Assert.Equal(manual, _store.GetById(task.Id));
        Assert.Single(_notifier.Tasks);
    }

    [Fact]
    public async Task UpdateTaskTime_RejectsDuplicateChannelAndTimeRange()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: false, start, start.AddHours(1));
        var duplicate = AddTask(isLive: false, start.AddHours(2), start.AddHours(3));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskTimeAsync(task.Id, duplicate.StartTime, duplicate.EndTime, CancellationToken.None, "Different name"));

        Assert.Contains("已存在相同参数", exception.Message);
        var stored = _store.GetById(task.Id)!;
        Assert.Equal(start, stored.StartTime);
        Assert.Equal("task", stored.DisplayName);
    }

    [Fact]
    public async Task UpdateTaskTime_RejectsWhenTaskStartsWhileEditorIsOpen()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: false, start, start.AddHours(1));
        _store.TryUpdate(task.Id, current => current with { Status = RecordingStatus.Recording });

        var exception = await Assert.ThrowsAsync<RecordingTaskStateConflictException>(
            () => _manager.UpdateTaskTimeAsync(task.Id, start.AddMinutes(10), start.AddHours(2), CancellationToken.None, "New name"));

        Assert.Contains("状态已变化", exception.Message);
        var stored = _store.GetById(task.Id)!;
        Assert.Equal(start, stored.StartTime);
        Assert.Equal("task", stored.DisplayName);
    }

    [Theory]
    [InlineData(RecordingStatus.Pending)]
    [InlineData(RecordingStatus.Recording)]
    public async Task UpdateTaskEndTime_ValidatesExpectedWindowAndPreservesStart(RecordingStatus status)
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1), status);
        var latestEnd = start.AddHours(2);
        _store.TryUpdate(task.Id, current => current with { EndTime = latestEnd });
        var pendingOnly = status == RecordingStatus.Pending;
        var newEnd = start.AddHours(3);

        await Assert.ThrowsAsync<RecordingTaskStateConflictException>(() => _manager.UpdateTaskEndTimeAsync(task.Id, newEnd,
            CancellationToken.None, pendingOnly, expectedStartTime: start, expectedEndTime: task.EndTime));
        Assert.Equal(latestEnd, _store.GetById(task.Id)!.EndTime);
        Assert.Empty(_notifier.Tasks);

        var updated = await _manager.UpdateTaskEndTimeAsync(task.Id, newEnd,
            CancellationToken.None, pendingOnly, expectedStartTime: start, expectedEndTime: latestEnd);
        Assert.NotNull(updated);
        Assert.Equal(start, updated.StartTime);
        Assert.Equal(newEnd, updated.EndTime);
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsWhenPendingTaskStartsWhileEditorIsOpen()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: false, start, start.AddHours(1));
        _store.TryUpdate(task.Id, current => current with { Status = RecordingStatus.Recording });

        var exception = await Assert.ThrowsAsync<RecordingTaskStateConflictException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, start.AddHours(2), CancellationToken.None, pendingOnly: true));

        Assert.Contains("状态已变化", exception.Message);
        Assert.Equal(start.AddHours(1), _store.GetById(task.Id)!.EndTime);
    }

    [Fact]
    public async Task UpdateTaskTime_UsesTaskPlatformWhenChannelUrlChanges()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-task-time-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var channel = configuration.AddChannel(new ChannelConfig
            {
                Name = "Test",
                Url = "rtsp://host/PLTV/1.smil"
            });
            var manager = new RecordingManager(
                _store,
                configuration,
                new NoopRecordingService(),
                _notifier,
                new TaskErrorLogService(_notifier),
                NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(1);
            var task = _store.Add(new RecordingTask
            {
                ChannelId = channel.Id,
                ChannelName = channel.Name,
                Url = channel.Url,
                TaskName = "task",
                DisplayName = "task",
                IsLive = false,
                StartTime = start,
                EndTime = start.AddHours(1),
                Status = RecordingStatus.Pending
            });
            configuration.UpdateChannel(channel.Id, channel with { Url = "rtsp://host/live" });
            var newStart = start.AddMinutes(15);
            var newEnd = start.AddHours(2);

            var updated = await manager.UpdateTaskTimeAsync(task.Id, newStart, newEnd, CancellationToken.None);

            Assert.NotNull(updated);
            Assert.Equal(newStart, updated!.StartTime);
            Assert.Equal(newEnd, updated.EndTime);
            var startLocal = TimeZoneInfo.ConvertTime(newStart, BusinessTimeZone).ToString("yyyyMMddHHmmss");
            Assert.Equal($"rtsp://host/PLTV/1.smil?playseek={startLocal}-20991231235959", updated.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsPastEndTime()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var task = AddTask(isLive: true, start, start.AddHours(1));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None));

        Assert.Contains("晚于当前时间", exception.Message);
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsEndTimeBeforeStart()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, start.AddMinutes(-1), CancellationToken.None));

        Assert.Contains("大于开始时间", exception.Message);
    }

    [Fact]
    public async Task ShutdownAsync_WaitsForRecordingFinalizationAndRejectsNewStarts()
    {
        var service = new BlockingRecordingService(pauseOnStop: true);
        var manager = CreateManager(new ConfigurationService(), service);
        var config = new AppConfig { WriteRecordingLog = false };
        var start = DateTimeOffset.UtcNow;
        var active = AddTask(isLive: true, start, start.AddMinutes(30));
        var pending = AddTask(isLive: true, start, start.AddHours(1));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        Assert.True(await manager.TryStartTaskAsync(active, deadline.Token, config));
        await service.Started.Task.WaitAsync(deadline.Token);
        var shutdown = manager.ShutdownAsync();
        try
        {
            await service.Stopping.Task.WaitAsync(deadline.Token);
            Assert.False(shutdown.IsCompleted);
            Assert.Same(shutdown, manager.ShutdownAsync());
            Assert.False(await manager.TryStartTaskAsync(pending, deadline.Token, config));
        }
        finally
        {
            service.FinishStopping.TrySetResult();
            await shutdown.WaitAsync(deadline.Token);
        }

        Assert.Equal(0, manager.ActiveCount);
        Assert.Equal(RecordingStatus.Stopped, _store.GetById(active.Id)!.Status);
        Assert.Equal(RecordingStatus.Pending, _store.GetById(pending.Id)!.Status);
    }

    [Fact]
    public async Task ReconcileInterruptedTasks_MarksRecordingTasksFailed()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var task = AddTask(isLive: true, start, start.AddHours(1), RecordingStatus.Recording);

        await _manager.ReconcileInterruptedTasksAsync(CancellationToken.None);

        var stored = _store.GetById(task.Id);
        Assert.NotNull(stored);
        Assert.Equal(RecordingStatus.Failed, stored!.Status);
        Assert.Equal("服务重启中断", stored.ErrorMessage);
        Assert.Single(_notifier.Tasks);
    }

    [Fact]
    public async Task UpdateTaskEndTime_RejectsCompletedLiveTask()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));
        _store.TryUpdate(task.Id, current => current with { Status = RecordingStatus.Completed });

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _manager.UpdateTaskEndTimeAsync(task.Id, start.AddHours(2), CancellationToken.None));

        Assert.Contains("仅等待中或录制中", exception.Message);
        Assert.Equal(RecordingStatus.Completed, _store.GetById(task.Id)!.Status);
    }

    [Fact]
    public async Task FailMissedTask_DoesNotFailTaskThatWasExtended()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-2);
        var task = AddTask(isLive: true, start, start.AddHours(1));
        var staleTask = _store.GetById(task.Id)!;
        var extendedEnd = DateTimeOffset.UtcNow.AddHours(1);
        _store.TryUpdate(task.Id, current => current with { EndTime = extendedEnd });

        await _manager.FailMissedTaskAsync(staleTask, CancellationToken.None);

        var stored = _store.GetById(task.Id)!;
        Assert.Equal(RecordingStatus.Pending, stored.Status);
        Assert.Equal(extendedEnd, stored.EndTime);
        Assert.Empty(_notifier.Tasks);
    }

    [Fact]
    public void DeleteTasks_DeletesExistingTasksAndReportsMissingIds()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var first = AddTask(isLive: true, start, start.AddHours(1));
        var second = AddTask(isLive: true, start.AddHours(2), start.AddHours(3));

        var result = _manager.DeleteTasks([first.Id, second.Id, 9999]);

        Assert.Equal(2, result.Succeeded);
        Assert.Equal(1, result.Failed);
        Assert.Equal([first.Id, second.Id], result.SucceededIds);
        Assert.Equal([9999], result.FailedIds);
        Assert.Empty(_store.GetAll());
    }

    [Fact]
    public async Task StopTasks_ReportsNonRecordingTasksAsFailed()
    {
        var start = DateTimeOffset.UtcNow.AddHours(1);
        var task = AddTask(isLive: true, start, start.AddHours(1));

        var result = await _manager.StopTasksAsync([task.Id, 9999], CancellationToken.None);

        Assert.Equal(0, result.Succeeded);
        Assert.Equal(2, result.Failed);
        Assert.Equal([task.Id, 9999], result.FailedIds);
    }

    [Fact]
    public async Task StopTasks_StopsActiveRecordingTasks()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-bulk-stop-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName });
        var service = new BlockingRecordingService(pauseOnStop: true);
        var manager = new RecordingManager(
            _store,
            configuration,
            service,
            _notifier,
            new TaskErrorLogService(_notifier),
            NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var task = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "CCTV-1",
            Url = "rtp://239.1.1.1:8000",
            TaskName = "bulk-stop",
            DisplayName = "bulk-stop",
            IsLive = true,
            StartTime = start,
            EndTime = start.AddHours(1)
        });

        Task<RecordingTaskBulkResult>? stopping = null;
        try
        {
            Assert.True(await manager.TryStartTaskAsync(task, CancellationToken.None));
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

            stopping = manager.StopTasksAsync([task.Id], CancellationToken.None);
            await service.Stopping.Task.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(manager.IsActive(task.Id));
            Assert.Contains(Path.Combine(directory.FullName, "bulk-stop.ts"), manager.GetActiveOutputPaths());
            Assert.False(manager.DeleteTask(task.Id));

            service.FinishStopping.TrySetResult();
            var result = await stopping.WaitAsync(TimeSpan.FromSeconds(2));

            Assert.Equal(1, result.Succeeded);
            Assert.Equal(0, result.Failed);
            Assert.Equal([task.Id], result.SucceededIds);
            Assert.Equal(RecordingStatus.Stopped, _store.GetById(task.Id)!.Status);
            Assert.False(manager.IsActive(task.Id));
        }
        finally
        {
            service.FinishStopping.TrySetResult();
            if (stopping is not null)
            {
                await stopping.WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await manager.StopTaskAsync(task.Id, CancellationToken.None);
            }
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartTask_UsesDifferentFilesForExistingAndActiveRecordings()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-recording-name-");
        var config = new ConfigurationService(directory.FullName);
        config.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var manager = new RecordingManager(_store, config, new BlockingRecordingService(), _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var start = DateTimeOffset.UtcNow;
        var task = new RecordingTask { TaskName = "CON.同名/节目:4K", Url = "rtp://239.1.1.1:8000", IsLive = true, StartTime = start, EndTime = start.AddHours(1) };
        var first = _store.Add(task);
        var second = _store.Add(task with { EndTime = start.AddHours(2) });
        var originalPath = Path.Combine(directory.FullName, "_CON.同名_节目_4K.ts");

        try
        {
            await File.WriteAllTextAsync(originalPath, "已有录像");
            var deletedPath = Path.Combine(directory.FullName, "_CON.同名_节目_4K_2.ts");
            _store.Add(task with { Status = RecordingStatus.Stopped, FilePath = deletedPath });
            Assert.True(await manager.TryStartTaskAsync(first, CancellationToken.None));
            Assert.True(await manager.TryStartTaskAsync(second, CancellationToken.None));

            var activePath = Path.Combine(directory.FullName, "_CON.同名_节目_4K_3.ts");
            Assert.Equal(activePath, _store.GetById(first.Id)!.FilePath);
            Assert.Equal(Path.Combine(directory.FullName, "_CON.同名_节目_4K_4.ts"), _store.GetById(second.Id)!.FilePath);
            await File.WriteAllTextAsync(activePath, "正在录制");
            var result = manager.DeleteRecordingFiles(directory.FullName, [Path.GetFileName(activePath)], null);
            Assert.Equal("文件正在录制中", Assert.Single(result.FailedItems).Reason);
            Assert.Equal("正在录制", await File.ReadAllTextAsync(activePath));
            Assert.Equal("已有录像", await File.ReadAllTextAsync(originalPath));
        }
        finally
        {
            await manager.StopTasksAsync([first.Id, second.Id], CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartTask_LongUnicodeNameFitsRecordingAndLogWithCollisionSuffix()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-long-recording-name-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = true });
        var manager = CreateManager(configuration, new FileWritingRecordingService());
        var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "rtp://239.1.1.1:8000" });
        var prefix = string.Concat(Enumerable.Repeat("节目📺", 24)) + "e\u0301🧪";
        var title = prefix + "🎬" + new string('长', 200);
        var now = DateTimeOffset.UtcNow;
        var request = new RecordingTaskCreateRequest
        {
            ChannelId = channel.Id,
            TaskName = title,
            StartTime = now.AddMinutes(-1),
            EndTime = now.AddHours(1)
        };
        var first = await manager.CreateTaskAsync(request, CancellationToken.None);
        var next = await manager.CreateTaskAsync(request with { EndTime = now.AddHours(2) }, CancellationToken.None);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        try
        {
            Assert.True(await manager.TryStartTaskAsync(first, deadline.Token));
            await WaitForConditionAsync(() => !manager.IsActive(first.Id), deadline.Token);
            var firstResult = manager.GetTask(first.Id)!;
            var firstLog = Path.ChangeExtension(firstResult.FilePath!, ".log");
            Assert.Equal(RecordingStatus.Completed, firstResult.Status);
            Assert.Equal(title, firstResult.DisplayName);
            Assert.Equal(prefix + "🎬.ts", Path.GetFileName(firstResult.FilePath));
            Assert.Equal(255, Encoding.UTF8.GetByteCount(Path.GetFileName(firstLog)));
            Assert.True(File.Exists(firstResult.FilePath));
            Assert.True(File.Exists(firstLog));

            for (var suffix = 2; suffix < 10; suffix++)
            {
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, $"{prefix}_{suffix}.log"), "已有日志", deadline.Token);
            }

            Assert.True(await manager.TryStartTaskAsync(next, deadline.Token));
            await WaitForConditionAsync(() => !manager.IsActive(next.Id), deadline.Token);
            var nextResult = manager.GetTask(next.Id)!;
            var nextLog = Path.ChangeExtension(nextResult.FilePath!, ".log");
            Assert.Equal(RecordingStatus.Completed, nextResult.Status);
            Assert.Equal(title, nextResult.DisplayName);
            Assert.Equal(prefix + "_10.ts", Path.GetFileName(nextResult.FilePath));
            Assert.InRange(Encoding.UTF8.GetByteCount(Path.GetFileName(nextLog)), 1, 255);
            Assert.True(File.Exists(nextResult.FilePath));
            Assert.True(File.Exists(nextLog));
        }
        finally
        {
            await manager.StopTasksAsync([first.Id, next.Id], CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PreviewConflicts_ClipsHalfOpenWindowsAndCountsSharedWritersIndependently()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-preview-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { MaxRecordingTasks = 1 });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var now = DateTimeOffset.UtcNow;
            var task = new RecordingTask
            {
                IsLive = true, Url = "rtp://239.1.1.1:8000?localaddr=192.0.2.1",
                StartTime = now, EndTime = now.AddHours(4)
            };
            var first = _store.Add(task);
            var second = _store.Add(task with
            {
                Url = "rtp://@239.1.1.1:8000/?localAddress=192.0.2.1", EndTime = now.AddHours(2)
            });
            var third = _store.Add(task with { StartTime = now.AddHours(1), EndTime = now.AddHours(2) });
            var other = _store.Add(task with { StartTime = now.AddHours(2), Url = "rtp://239.1.1.1:8000?localaddr=192.0.2.2" });
            _store.Add(task with { Status = RecordingStatus.Completed });
            _store.Add(task with { IsSkipped = true });

            var preview = manager.PreviewConflicts(new() { From = now, Until = now.AddHours(3) }, now);

            Assert.Equal((1, 2, 2, 3), (preview.SourceLimit, preview.WriterLimit, preview.PeakSources, preview.PeakWriters));
            Assert.False(preview.Estimated);
            Assert.Collection(preview.Conflicts, writers =>
            {
                Assert.Equal((now.AddHours(1), now.AddHours(2), 1, 3), (writers.StartTime, writers.EndTime, writers.Sources, writers.Writers));
                Assert.Equal([first.Id, second.Id, third.Id], writers.TaskIds);
            }, sources =>
            {
                Assert.Equal((now.AddHours(2), now.AddHours(3), 2, 2), (sources.StartTime, sources.EndTime, sources.Sources, sources.Writers));
                Assert.Equal([first.Id, other.Id], sources.TaskIds);
            });
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task BatchRecording_PreviewsAllChannelsAndCreatesOnlyValidTasksForOneWindow()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-batch-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { MaxRecordingTasks = 1 });
            var first = configuration.AddChannel(new ChannelConfig { Name = "一", Url = "rtp://239.1.1.1:8000" });
            var second = configuration.AddChannel(new ChannelConfig { Name = "二", Url = "rtsp://host/PLTV/2" });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var now = DateTimeOffset.UtcNow;
            var live = new RecordingTaskCreateRequest
            {
                ChannelId = first.Id, ExpectedChannelSourceKey = first.SourceKey,
                StartTime = now, EndTime = now.AddHours(1), StartImmediately = true
            };
            var rtsp = live with { ChannelId = second.Id, ExpectedChannelSourceKey = second.SourceKey, PreferRtspLiveRecording = true };
            var preview = manager.PreviewConflicts(new() { Drafts = [live, rtsp] }, now);
            Assert.Equal(2, Assert.Single(preview.Conflicts).Writers);
            Assert.Empty(manager.GetAllTasks());

            var result = await manager.CreateTasksAsync([live, rtsp], CancellationToken.None);
            Assert.Equal(2, result.Succeeded);
            var tasks = manager.GetAllTasks();
            var window = Assert.Single(tasks.Select(t => (t.StartTime, t.EndTime)).Distinct());
            Assert.Equal(TimeSpan.FromHours(1), window.EndTime - window.StartTime);
            Assert.All(tasks, task => Assert.True(task.IsLive));

            var later = live with { StartImmediately = false, StartTime = now.AddHours(2), EndTime = now.AddHours(3) };
            var stale = later with { ChannelId = second.Id };
            var partial = await manager.CreateTasksAsync([stale, later], CancellationToken.None);
            Assert.Equal(first.Id, Assert.Single(partial.SucceededIds));
            Assert.Equal(second.Id, Assert.Single(partial.FailedItems).Id);
            var duplicate = await manager.CreateTasksAsync([later], CancellationToken.None);
            Assert.Equal(1, duplicate.Failed);
            Assert.Equal(3, manager.GetAllTasks().Count);

            var fixedEnd = rtsp with { StartTime = now.AddMinutes(-5), EndTime = now.AddMinutes(45), KeepEndTime = true };
            await manager.CreateTasksAsync([fixedEnd], CancellationToken.None);
            Assert.Contains(manager.GetAllTasks(), task => task.ChannelId == second.Id && task.EndTime == fixedEnd.EndTime);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PreviewConflicts_DraftUsesPlaybackReadinessOrHistoricalDownloadWithoutCreatingTask()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-preview-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { MaxRecordingTasks = 1 });
            var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "rtsp://host/PLTV/1?token=secret" });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var now = DateTimeOffset.UtcNow;
            var existing = AddTask(true, now, now.AddHours(3));
            var draft = new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id, StartTime = now.AddHours(1), EndTime = now.AddHours(2),
                PreferRtspLiveRecording = false, AllowRtspPlaybackExtension = true
            };
            var playback = manager.PreviewConflicts(new() { Draft = draft }, now);
            var conflict = Assert.Single(playback.Conflicts);
            Assert.True(playback.Estimated);
            Assert.Equal(draft.StartTime.AddMinutes(1), conflict.StartTime);
            Assert.Equal(draft.EndTime, conflict.EndTime);
            Assert.Equal([existing.Id], conflict.TaskIds);
            var json = JsonSerializer.Serialize(playback, RtspJsonContext.Default.RecordingConflictPreview);
            Assert.Contains("\"peakSources\"", json);
            Assert.DoesNotContain("secret", json);
            Assert.DoesNotContain("truncated", json);

            var history = draft with { IsLookback = true, StartTime = now.AddHours(-3), EndTime = now.AddHours(-2) };
            var download = Assert.Single(manager.PreviewConflicts(new() { Draft = history }, now).Conflicts);
            Assert.Equal((now, now.AddHours(1)), (download.StartTime, download.EndTime));
            var live = manager.PreviewConflicts(new() { Draft = draft with { PreferRtspLiveRecording = true } }, now);
            Assert.Equal(draft.StartTime, Assert.Single(live.Conflicts).StartTime);
            Assert.False(live.Estimated);
            Assert.Empty(_notifier.Tasks);
            Assert.Equal(0, manager.ActiveCount);
            Assert.Equal(existing, Assert.Single(_store.GetAll()));
            Assert.Equal(existing.Id + 1, AddTask(true, now, now.AddMinutes(1)).Id);

            File.Delete(Path.Combine(directory.FullName, "recsettings.json"));
            File.Delete(Path.Combine(directory.FullName, "channels.json"));
            Assert.Throws<InvalidOperationException>(() => manager.PreviewConflicts(new() { Draft = draft }, now));
            Assert.Empty(directory.GetFiles());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PreviewConflicts_ReplacesPendingOrRecordingWindowWithoutMutatingIt()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-preview-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { MaxRecordingWriters = 1 });
            var manager = CreateManager(configuration, new NoopRecordingService());
            var now = DateTimeOffset.UtcNow;
            var running = AddTask(true, now, now.AddHours(1), RecordingStatus.Recording);
            var pending = AddTask(true, now.AddHours(1), now.AddHours(2));
            var edit = new RecordingConflictPreviewRequest { TaskId = running.Id, EndTime = now.AddMinutes(90) };
            var conflict = Assert.Single(manager.PreviewConflicts(edit, now).Conflicts);
            Assert.Equal((pending.StartTime, edit.EndTime, 1, 2), (conflict.StartTime, conflict.EndTime, conflict.Sources, conflict.Writers));
            Assert.Equal([running.Id, pending.Id], conflict.TaskIds);
            var moved = manager.PreviewConflicts(edit with { TaskId = pending.Id, StartTime = now.AddMinutes(30) }, now);
            Assert.Equal(running.EndTime, Assert.Single(moved.Conflicts).EndTime);
            Assert.Throws<RecordingTaskStateConflictException>(() => manager.PreviewConflicts(edit with { StartTime = now.AddMinutes(5) }, now));
            Assert.Equal(running, _store.GetById(running.Id));
            Assert.Equal(pending, _store.GetById(pending.Id));
            Assert.Empty(_notifier.Tasks);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task StartTask_CountsSharedLiveSourcesAndWritersSeparately()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-source-capacity-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest
        {
            RecordPath = directory.FullName,
            WriteRecordingLog = false,
            MaxRecordingTasks = 1
        });
        var manager = new RecordingManager(_store, configuration, new BlockingRecordingService(), _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var now = DateTimeOffset.UtcNow;
        var task = new RecordingTask
        {
            TaskName = "A", Url = "rtp://239.1.1.1:8000?localaddr=192.0.2.1",
            IsLive = true, StartTime = now, EndTime = now.AddHours(1)
        };
        var first = _store.Add(task);
        var equivalent = _store.Add(task with { TaskName = "B", Url = "rtp://@239.1.1.1:8000/?localAddress=192.0.2.1" });
        var third = _store.Add(task with { TaskName = "C" });
        var otherInterface = _store.Add(task with { TaskName = "D", Url = "rtp://239.1.1.1:8000?localaddr=192.0.2.2" });

        try
        {
            Assert.True(await manager.TryStartTaskAsync(first, CancellationToken.None));
            Assert.False(await manager.TryStartTaskAsync(otherInterface, CancellationToken.None));
            var reasons = manager.GetTaskRuntime(now).PendingReasons;
            Assert.Equal("sourceLimit", reasons[otherInterface.Id]);
            Assert.Equal("dispatch", reasons[equivalent.Id]);
            Assert.True(await manager.TryStartTaskAsync(equivalent, CancellationToken.None));
            Assert.False(await manager.TryStartTaskAsync(third, CancellationToken.None));
            var runtime = manager.GetTaskRuntime(now);
            Assert.Equal("writerLimit", runtime.PendingReasons[third.Id]);
            Assert.Equal(1, runtime.ActiveSourceCount);
            Assert.Equal(1, runtime.SourceLimit);
            Assert.Equal(2, runtime.ActiveWriterCount);
            Assert.Equal(2, runtime.WriterLimit);
            Assert.Equal(2, manager.ActiveCount);

            Assert.True(await manager.StopTaskAsync(first.Id, CancellationToken.None));
            Assert.False(await manager.TryStartTaskAsync(otherInterface, CancellationToken.None));
            Assert.True(await manager.TryStartTaskAsync(third, CancellationToken.None));
        }
        finally
        {
            await manager.StopTasksAsync([first.Id, equivalent.Id, third.Id, otherInterface.Id], CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("http://host/live.m3u8?token=abc", "hls")]
    [InlineData("rtsp://host/PLTV/1.smil", "huawei")]
    public async Task RetryTask_LookbackUsesOriginalWindowAfterChannelChanges(string retrySource, string platform)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-lookback-retry-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest
        {
            RecordPath = directory.FullName,
            WriteRecordingLog = false,
            HuaweiTimeOffsetHours = 8,
            ZteTimeOffsetHours = 0
        });
        var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "udp://239.1.1.1:8000" });
        var manager = CreateManager(configuration, new NoopRecordingService());
        try
        {
            var now = DateTimeOffset.UtcNow;
            var start = now.AddSeconds(-15);
            var end = now.AddSeconds(-5);
            var original = await manager.CreateTaskAsync(new RecordingTaskCreateRequest
            {
                ChannelId = channel.Id,
                StartTime = start,
                EndTime = end,
                IsLookback = true
            }, CancellationToken.None);
            AssertFailedLookback(original);
            Assert.NotNull(configuration.UpdateChannel(channel.Id, channel with { Url = retrySource }));

            var retry = await manager.RetryTaskAsync(original.Id, CancellationToken.None);

            Assert.NotNull(retry);
            Assert.NotEqual(original.Id, retry.Id);
            Assert.True(retry.IsLookback);
            Assert.False(retry.IsLive);
            Assert.Equal(platform == "hls", retry.IsHls);
            Assert.Equal(RecordingStatus.Pending, retry.Status);
            Assert.Equal(start, retry.StartTime);
            Assert.Equal(end, retry.EndTime);
            var expectedUrl = platform == "hls"
                ? $"{retrySource}&starttime={start:yyyyMMddHHmmss}&endtime={end:yyyyMMddHHmmss}"
                : $"{retrySource}?playseek={start.ToOffset(TimeSpan.FromHours(8)):yyyyMMddHHmmss}-{end.ToOffset(TimeSpan.FromHours(8)):yyyyMMddHHmmss}";
            Assert.Equal(expectedUrl, retry.Url);
            Assert.Equal(original, _store.GetById(original.Id));
            Assert.Equal(2, _store.GetAll().Count);
            Assert.Contains(_notifier.Tasks, update => update.Id == retry.Id && update.IsLookback &&
                update.Status == RecordingStatus.Pending);

        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("rtsp://example.test/source", false)]
    [InlineData("rtp://239.1.1.1:8000", true)]
    [InlineData("rtsp://example.test/source", true)]
    public async Task RetryTask_PreservesOriginalRecording(string url, bool expiredLive)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-retry-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            var channel = config.AddChannel(new ChannelConfig { Name = "频道", Url = url });
            var manager = new RecordingManager(_store, config, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
            var start = DateTimeOffset.UtcNow.AddHours(-2);
            var original = _store.Add(new RecordingTask
            {
                ChannelId = channel.Id, DisplayName = "测试录像", StartTime = start, EndTime = start.AddHours(1),
                IsLive = expiredLive, Status = RecordingStatus.Failed, ErrorMessage = "网络中断", FilePath = "old.ts"
            });

            if (expiredLive)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RetryTaskAsync(original.Id, CancellationToken.None));
                Assert.Contains("请选择新的录制时间", error.Message);
                Assert.Single(_store.GetAll());
            }
            else
            {
                var retry = await manager.RetryTaskAsync(original.Id, CancellationToken.None);
                Assert.NotNull(retry);
                Assert.NotEqual(original.Id, retry.Id);
                Assert.Equal(original.StartTime, retry.StartTime);
                Assert.Equal(original.EndTime, retry.EndTime);
                Assert.Equal(RecordingStatus.Pending, retry.Status);
                await Assert.ThrowsAsync<InvalidOperationException>(() => manager.RetryTaskAsync(original.Id, CancellationToken.None));
                Assert.Equal(2, _store.GetAll().Count);
            }

            Assert.Equal(original, _store.GetById(original.Id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CreateTask_RejectsEndTimeAtStartTime()
    {
        var start = DateTimeOffset.UtcNow;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.CreateTaskAsync(
            new RecordingTaskCreateRequest { StartTime = start, EndTime = start }, CancellationToken.None));

        Assert.Contains("结束时间必须大于开始时间", error.Message);
        Assert.Empty(_store.GetAll());
    }

    [Fact]
    public async Task TimerScan_SkipsOnlyWindowsFullyCoveredByAnotherTask()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-timer-overlap-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            var channel = config.AddChannel(new ChannelConfig { Name = "Test", Url = "udp://239.1.1.1:8000" });
            var manager = new RecordingManager(_store, config, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
            using var timers = new RecordingTimerStore(NullLogger<RecordingTimerStore>.Instance, Path.Combine(directory.FullName, "timers.json"));
            var service = new RecordingTimerService(timers, config, manager, NullLogger<RecordingTimerService>.Instance);
            var first = timers.Add(new RecordingTimer
            {
                ChannelId = channel.Id,
                Name = "First",
                StartTime = "10:00",
                EndTime = "11:00",
                StartDate = "2026-11-19",
                EndDate = "2026-11-19",
                Weekdays = [true, true, true, true, true, true, true]
            });
            timers.Add(first with { Name = "Covered", StartTime = "10:10", EndTime = "10:40" });
            timers.Add(first with { Name = "Overlap", StartTime = "10:30", EndTime = "12:00" });
            var localNow = new DateTime(2026, 11, 19, 9, 0, 0);
            var now = new DateTimeOffset(localNow, BusinessTimeZone.GetUtcOffset(localNow));

            await service.ScanAndGenerateAsync(now, CancellationToken.None);

            Assert.Equal(["First", "Overlap"], manager.GetAllTasks().Select(task => task.DisplayName));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Timer_LiveWindowAlreadyStarted_CreatesTaskFromNow()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-timer-live-now-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            var channel = config.AddChannel(new ChannelConfig { Name = "Test", Url = "udp://239.1.1.1:8000" });
            var manager = new RecordingManager(_store, config, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
            using var timers = new RecordingTimerStore(NullLogger<RecordingTimerStore>.Instance, Path.Combine(directory.FullName, "timers.json"));
            var service = new RecordingTimerService(timers, config, manager, NullLogger<RecordingTimerService>.Instance);
            timers.Add(new RecordingTimer
            {
                ChannelId = channel.Id,
                Name = "直播规则",
                StartTime = "10:00",
                EndTime = "11:00",
                StartDate = "2026-11-19",
                EndDate = "2026-11-19",
                Weekdays = [true, true, true, true, true, true, true]
            });

            var localNow = new DateTime(2026, 11, 19, 10, 30, 0);
            var now = new DateTimeOffset(localNow, BusinessTimeZone.GetUtcOffset(localNow));
            await service.ScanAndGenerateAsync(now, CancellationToken.None);

            var task = Assert.Single(manager.GetAllTasks());
            Assert.True(task.IsLive);
            Assert.Equal(now, task.StartTime);
            var expectedEnd = new DateTimeOffset(2026, 11, 19, 11, 0, 0, BusinessTimeZone.GetUtcOffset(new DateTime(2026, 11, 19, 11, 0, 0)));
            Assert.Equal(expectedEnd, task.EndTime);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SkipTimerTask_KeepsFutureOccurrence(bool legacyTask)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-timer-skip-");
        try
        {
            var config = new ConfigurationService(directory.FullName);
            var channel = config.AddChannel(new ChannelConfig { Name = "Test", Url = "udp://239.1.1.1:8000" });
            var manager = new RecordingManager(_store, config, new NoopRecordingService(), _notifier,
                new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
            using var timers = new RecordingTimerStore(NullLogger<RecordingTimerStore>.Instance, Path.Combine(directory.FullName, "timers.json"));
            var service = new RecordingTimerService(timers, config, manager, NullLogger<RecordingTimerService>.Instance);
            var timer = timers.Add(new RecordingTimer
            {
                ChannelId = channel.Id, Name = "每日录制", StartTime = "10:00", EndTime = "11:00",
                StartDate = "2026-11-19", EndDate = "2026-11-20", Weekdays = [true, true, true, true, true, true, true]
            });
            var localNow = new DateTime(2026, 11, 19, 9, 0, 0);
            var now = new DateTimeOffset(localNow, BusinessTimeZone.GetUtcOffset(localNow));
            await service.ScanAndGenerateAsync(now, CancellationToken.None);
            var created = manager.GetAllTasks().OrderBy(task => task.StartTime).ToArray();
            Assert.Equal(2, created.Length);
            var expectedStart = new DateTimeOffset(2026, 11, 19, 10, 0, 0, BusinessTimeZone.GetUtcOffset(new DateTime(2026, 11, 19, 10, 0, 0)));
            var expectedNextStart = new DateTimeOffset(2026, 11, 20, 10, 0, 0, BusinessTimeZone.GetUtcOffset(new DateTime(2026, 11, 20, 10, 0, 0)));
            var expectedEnd = new DateTimeOffset(2026, 11, 19, 11, 0, 0, BusinessTimeZone.GetUtcOffset(new DateTime(2026, 11, 19, 11, 0, 0)));
            var expectedNextEnd = new DateTimeOffset(2026, 11, 20, 11, 0, 0, BusinessTimeZone.GetUtcOffset(new DateTime(2026, 11, 20, 11, 0, 0)));
            Assert.Equal(expectedStart, created[0].StartTime);
            Assert.Equal(expectedEnd, created[0].EndTime);
            Assert.Equal(expectedNextStart, created[1].StartTime);
            Assert.Equal(expectedNextEnd, created[1].EndTime);
            if (legacyTask)
            {
                _store.TryUpdate(created[0].Id, task => task with { TimerWindowStart = null });
            }

            var skipped = await manager.SkipTimerTaskAsync(created[0].Id, CancellationToken.None);
            Assert.NotNull(skipped);
            Assert.True(skipped.IsSkipped);
            Assert.Contains(_notifier.Tasks, task => task.Id == skipped.Id && task.IsSkipped && task.Status == RecordingStatus.Stopped);

            timers.TryUpdate(timer.Id, current => current with { LastTriggeredAt = null });
            await service.ScanAndGenerateAsync(now, CancellationToken.None);
            Assert.Equal(2, manager.GetAllTasks().Count);
            Assert.Equal(RecordingStatus.Pending, manager.GetTask(created[1].Id)!.Status);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UpdateTasksEndTime_UpdatesEligibleTasksAndSkipsOthers()
    {
        var now = DateTimeOffset.UtcNow;
        var pendingLive = AddTask(true, now.AddHours(1), now.AddHours(2));
        var pendingPlayback = AddTask(false, now.AddHours(1), now.AddHours(2));
        var recordingLive = AddTask(true, now.AddMinutes(-10), now.AddMinutes(20), RecordingStatus.Recording);
        var completed = AddTask(true, now.AddHours(-2), now.AddHours(-1), RecordingStatus.Completed);
        var newEnd = now.AddHours(3);

        var result = await _manager.UpdateTasksEndTimeAsync(
            [pendingLive.Id, pendingPlayback.Id, recordingLive.Id, pendingLive.Id, completed.Id, 9999],
            newEnd,
            CancellationToken.None);

        Assert.Equal([pendingLive.Id, pendingPlayback.Id, recordingLive.Id], result.SucceededIds);
        Assert.Equal([completed.Id, 9999], result.FailedIds);
        Assert.Equal(3, result.Succeeded);
        Assert.Equal(2, result.Failed);
        Assert.Equal(newEnd, _store.GetById(pendingLive.Id)!.EndTime);
        Assert.Equal(newEnd, _store.GetById(pendingPlayback.Id)!.EndTime);
        Assert.Equal(newEnd, _store.GetById(recordingLive.Id)!.EndTime);
        Assert.Equal(completed.EndTime, _store.GetById(completed.Id)!.EndTime);
        Assert.Equal(3, _notifier.Tasks.Count);
    }

    [Fact]
    public async Task UpdateTasksEndTime_KeepsExistingRestrictionsPerTask()
    {
        var now = DateTimeOffset.UtcNow;
        var pending = AddTask(true, now.AddHours(1), now.AddHours(2));
        var recordingHls = _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "HLS",
            Url = "http://host/live.m3u8?starttime=old&endtime=old",
            TaskName = "hls-playback",
            DisplayName = "hls-playback",
            IsLive = false,
            IsHls = true,
            StartTime = now.AddMinutes(-10),
            EndTime = now.AddMinutes(20),
            Status = RecordingStatus.Recording
        });
        var newEnd = now.AddHours(3);

        var result = await _manager.UpdateTasksEndTimeAsync(
            [pending.Id, recordingHls.Id],
            newEnd,
            CancellationToken.None);

        Assert.Equal([pending.Id], result.SucceededIds);
        Assert.Equal([recordingHls.Id], result.FailedIds);
        Assert.Equal(newEnd, _store.GetById(pending.Id)!.EndTime);
        Assert.Equal(recordingHls.EndTime, _store.GetById(recordingHls.Id)!.EndTime);
    }

    [Fact]
    public async Task ExtendLiveTasks_UsesEachCurrentEndTimeAndSkipsPendingTasks()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-bulk-extend-");
        var config = new ConfigurationService(directory.FullName);
        config.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var manager = new RecordingManager(_store, config, new BlockingRecordingService(), _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);
        var now = DateTimeOffset.UtcNow;
        var first = AddTask(true, now, now.AddMinutes(30));
        var second = AddTask(true, now, now.AddMinutes(45));
        var pending = AddTask(true, now.AddMinutes(10), now.AddHours(1));
        try
        {
            Assert.True(await manager.TryStartTaskAsync(first, CancellationToken.None));
            Assert.True(await manager.TryStartTaskAsync(second, CancellationToken.None));
            await manager.UpdateTaskEndTimeAsync(first.Id, now.AddMinutes(35), CancellationToken.None);

            var result = await manager.ExtendLiveTasksAsync([first.Id, second.Id, first.Id, pending.Id], 15, CancellationToken.None);

            Assert.Equal([first.Id, second.Id], result.SucceededIds);
            Assert.Equal([pending.Id], result.FailedIds);
            Assert.Equal(now.AddMinutes(50), manager.GetTask(first.Id)!.EndTime);
            Assert.Equal(now.AddMinutes(60), manager.GetTask(second.Id)!.EndTime);
            Assert.Equal(pending.EndTime, manager.GetTask(pending.Id)!.EndTime);
        }
        finally
        {
            await manager.StopTasksAsync([first.Id, second.Id], CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PendingTasks_TrackChangesAndBreakStartTimeTiesById()
    {
        var start = DateTimeOffset.UtcNow;
        var end = start.AddHours(1);
        var first = AddTask(true, start, end);
        var second = AddTask(true, start, end);
        var third = AddTask(true, start.AddMinutes(10), end);
        AddTask(true, start, end, RecordingStatus.Completed);

        _store.TryUpdate(third.Id, task => task with { StartTime = start.AddMinutes(-1) });
        Assert.Equal([third.Id, first.Id, second.Id], _manager.GetPendingTasks().Select(task => task.Id));

        _store.TryUpdate(third.Id, task => task with { Status = RecordingStatus.Recording });
        _store.Remove(first.Id);
        Assert.Equal(second, Assert.Single(_manager.GetPendingTasks()));
    }

    [Fact]
    public async Task ActiveTasks_IncludeSessionProgressAndCountHistoryAcrossTransitions()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-active-");
        var configuration = new ConfigurationService(directory.FullName);
        configuration.UpdateAppConfig(new AppConfigUpdateRequest { RecordPath = directory.FullName, WriteRecordingLog = false });
        var service = new ProgressBlockingRecordingService();
        var manager = CreateManager(configuration, service);
        var now = DateTimeOffset.UtcNow;
        var live = AddTask(true, now, now.AddHours(1));
        var pending = AddTask(true, now.AddHours(2), now.AddHours(3));
        AddTask(true, now.AddHours(-1), now, RecordingStatus.Completed);
        try
        {
            Assert.True(await manager.TryStartTaskAsync(live, CancellationToken.None));
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            service.ReportProgress(15, 1_000);
            var active = manager.GetActiveTasks();
            Assert.Equal(1, active.HistoryTotal);
            Assert.Equal([live.Id, pending.Id], active.Items.Select(task => task.Id));
            Assert.Equal(1_000, active.Items[0].BytesWritten);
            Assert.Equal(15d, active.Items[0].PcrElapsedSeconds);
            Assert.NotNull(active.Items[0].CurrentBitrateKbps);

            await manager.StopTaskAsync(live.Id, CancellationToken.None);
            _store.Remove(pending.Id);
            active = manager.GetActiveTasks();
            Assert.Empty(active.Items);
            Assert.Equal(2, active.HistoryTotal);
        }
        finally
        {
            await manager.StopTaskAsync(live.Id, CancellationToken.None);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(RecordingStatus.Pending)]
    [InlineData(RecordingStatus.Recording)]
    public void FailureSummary_MergesParentLinksAndKeepsActiveRetryAcrossBranches(RecordingStatus status)
    {
        var now = DateTimeOffset.UtcNow;
        var root = _store.Add(new RecordingTask { Status = RecordingStatus.Failed, FinishedAt = now.AddDays(-2) });
        var first = _store.Add(root with { RetryOfTaskId = root.Id, FinishedAt = now.AddHours(-24) });
        var latest = _store.Add(first with { RetryOfTaskId = first.Id, FinishedAt = now.AddMinutes(-5) });
        var active = _store.Add(new RecordingTask { RetryRootTaskId = root.Id, RetryOfTaskId = root.Id, Status = status });
        _store.Add(new RecordingTask { RetryOfTaskId = root.Id, Status = RecordingStatus.Stopped, FinishedAt = now });

        var summary = _manager.GetFailureSummary(now);
        Assert.Equal(1, summary.Total);
        var group = Assert.Single(summary.Items);
        Assert.Equal(latest.Id, group.Task.Id);
        Assert.Equal(2, group.FailureCount);
        Assert.Equal(active.Id, group.ActiveRetry?.Id);
        Assert.Equal(status, group.ActiveRetry?.Status);
    }

    [Fact]
    public void FailureSummary_ExcludesRecoveredChainUntilAnotherFailure()
    {
        var now = DateTimeOffset.UtcNow;
        var root = _store.Add(new RecordingTask { Status = RecordingStatus.Failed, FinishedAt = now.AddHours(-2) });
        var retry = new RecordingTask { RetryRootTaskId = root.Id, RetryOfTaskId = root.Id };
        _store.Add(retry with { Status = RecordingStatus.Completed, FinishedAt = now.AddHours(-1) });
        _store.Add(retry with { Status = RecordingStatus.Stopped, FinishedAt = now.AddMinutes(-5) });

        var recovered = _manager.GetFailureSummary(now);
        Assert.Equal(0, recovered.Total);
        Assert.Empty(recovered.Items);

        var failed = _store.Add(retry with { Status = RecordingStatus.Failed, FinishedAt = now });
        var group = Assert.Single(_manager.GetFailureSummary(now).Items);
        Assert.Equal(failed.Id, group.Task.Id);
        Assert.Null(group.ActiveRetry);
    }

    [Fact]
    public void FailureSummary_OrdersRecentFailuresByTimeThenIdAndCountsBeforeLimiting()
    {
        var now = DateTimeOffset.UtcNow;
        var failed = new RecordingTask { Status = RecordingStatus.Failed };
        _store.Add(failed);
        _store.Add(failed with { FinishedAt = now.AddHours(-24).AddTicks(-1) });
        _store.Add(failed with { FinishedAt = now.AddTicks(1) });
        var newest = _store.Add(failed with { FinishedAt = now });
        var tied = Enumerable.Range(0, 5).Select(_ => _store.Add(failed with { FinishedAt = now.AddMinutes(-1) })).ToArray();

        var summary = _manager.GetFailureSummary(now);
        Assert.Equal(6, summary.Total);
        Assert.Equal([newest.Id, tied[4].Id, tied[3].Id, tied[2].Id, tied[1].Id], summary.Items.Select(item => item.Task.Id));
    }

    [Fact]
    public void TaskHistory_UsesFinishedTimeThenIdAndClampsAfterFiltering()
    {
        var start = DateTimeOffset.UtcNow;
        var end = start.AddHours(1);
        var legacy = _store.Add(new RecordingTask { Status = RecordingStatus.Completed, EndTime = start });
        var tied = _store.Add(new RecordingTask { Status = RecordingStatus.Failed, FinishedAt = start, EndTime = end });
        var latest = _store.Add(new RecordingTask { Status = RecordingStatus.Stopped, FinishedAt = start.AddMinutes(1) });
        AddTask(true, start, end, RecordingStatus.Completed);
        AddTask(true, start, start);
        AddTask(true, start, start, RecordingStatus.Recording);

        var first = _manager.GetTaskHistory(pageSize: 2, from: start, until: end);
        Assert.Equal(3, first.Total);
        Assert.Equal([latest.Id, tied.Id], first.Items.Select(task => task.Id));
        var last = _manager.GetTaskHistory(page: int.MaxValue, pageSize: 2, from: start, until: end);
        Assert.Equal(2, last.Page);
        Assert.Equal(legacy.Id, Assert.Single(last.Items).Id);
        Assert.Equal(2, _manager.GetTaskHistory(finishedOnly: true).Total);
        var empty = _manager.GetTaskHistory(page: 99, from: end.AddMinutes(1));
        Assert.Empty(empty.Items);
        Assert.Equal(1, empty.Page);
    }

    [Fact]
    public void TaskHistory_MatchesNamesExactIdsAndSourcePrecedence()
    {
        var manual = _store.Add(new RecordingTask { Status = RecordingStatus.Failed, ChannelName = "CCTV", DisplayName = "News" });
        var timer = _store.Add(new RecordingTask { Status = RecordingStatus.Completed, TimerId = 2, TaskName = $"News #{manual.Id}" });
        var auto = _store.Add(timer with { AutoRecRuleId = 3, TaskName = "SPORT" });

        Assert.Equal(manual.Id, Assert.Single(_manager.GetTaskHistory(q: " cctv ", source: "manual").Items).Id);
        Assert.Equal(manual.Id, Assert.Single(_manager.GetTaskHistory(q: "NEWS", status: RecordingStatus.Failed).Items).Id);
        Assert.Equal(timer.Id, Assert.Single(_manager.GetTaskHistory(source: "timer").Items).Id);
        Assert.Equal(auto.Id, Assert.Single(_manager.GetTaskHistory(source: "auto", q: "port").Items).Id);
        Assert.Equal(2, _manager.GetTaskHistory(q: $"{manual.Id}").Total);
        Assert.Equal(manual.Id, Assert.Single(_manager.GetTaskHistory(q: $" #{manual.Id} ").Items).Id);
        Assert.Empty(_manager.GetTaskHistory(q: $"#0{manual.Id}").Items);
    }

    [Fact]
    public void RecordingTasksByPath_UseNewestNonRecordingTaskAndKeepUnixCase()
    {
        var older = _store.Add(new RecordingTask { Status = RecordingStatus.Completed, FilePath = @"C:\TV\News.ts" });
        var latest = _store.Add(older with { Status = RecordingStatus.Stopped, FilePath = "c:/tv/news.ts" });
        _store.Add(older with { Status = RecordingStatus.Recording });
        var unix = _store.Add(older with { FilePath = "/tv/News.ts" });
        var network = _store.Add(older with { FilePath = @"\\NAS\TV\News.ts" });

        var retry = _store.Add(older with { RetryOfTaskId = unix.Id, FilePath = null });
        _store.Add(older with { RetryOfTaskId = retry.Id, FilePath = "/tv/retry.ts" });

        var tasks = _manager.GetRecordingTasksByPath();
        Assert.Equal(unix.Id, tasks["/tv/retry.ts"].RetryRootTaskId);
        Assert.Equal(latest, tasks[RecordingManager.RecordingPathKey(older.FilePath!)]);
        Assert.Equal(network, tasks["//nas/tv/news.ts"]);
        Assert.Equal(unix, tasks["/tv/News.ts"]);
        Assert.False(tasks.ContainsKey("/tv/news.ts"));
        Assert.False(tasks.ContainsKey("/other/News.ts"));
    }

    [Fact]
    public void RecordingFileInfo_UsesRetryMetadataAndOnlyEstimatesLiveDuration()
    {
        var file = new FileInfo(Path.GetTempFileName());
        try
        {
            var start = DateTimeOffset.UtcNow;
            var task = new RecordingTask
            {
                Id = 7, RetryRootTaskId = 2, RetryOfTaskId = 5, AutoRetryAttempt = 2,
                Status = RecordingStatus.Failed, FilePath = file.FullName, IsLive = true,
                StartTime = start, EndTime = start.AddHours(1), StartedAt = start, FinishedAt = start.AddSeconds(12)
            };
            Assert.Equal(0, RecordingManager.GetRecordingFileInfo(file, task).RecordedDurationSeconds);
            File.WriteAllBytes(file.FullName, new byte[188]);
            file.Refresh();
            var measured = RecordingManager.GetRecordingFileInfo(file, task with { PcrElapsedSeconds = 10.5 });
            Assert.Equal(task.Id, measured.TaskId);
            Assert.Equal(task.RetryRootTaskId, measured.RetryRootTaskId);
            Assert.Equal(2, measured.AutoRetryAttempt);
            Assert.Equal(10.5, measured.RecordedDurationSeconds);
            Assert.False(measured.RecordedDurationEstimated);

            var live = RecordingManager.GetRecordingFileInfo(file, task with { RetryRootTaskId = null });
            Assert.Equal(task.RetryOfTaskId, live.RetryRootTaskId);
            Assert.Equal(12, live.RecordedDurationSeconds);
            Assert.True(live.RecordedDurationEstimated);

            var playback = RecordingManager.GetRecordingFileInfo(file, task with { IsLive = false });
            Assert.Null(playback.RecordedDurationSeconds);
            Assert.False(playback.RecordedDurationEstimated);
            Assert.Null(RecordingManager.GetRecordingFileInfo(file, task with { IsLookback = true }).RecordedDurationSeconds);
            Assert.Null(RecordingManager.GetRecordingFileInfo(file, task with { FinishedAt = null }).RecordedDurationSeconds);

            var unlinked = RecordingManager.GetRecordingFileInfo(file, null);
            Assert.Null(unlinked.TaskId);
            Assert.Null(unlinked.RetryRootTaskId);
            Assert.Null(unlinked.RecordedDurationSeconds);
        }
        finally
        {
            file.Delete();
        }
    }

    [Fact]
    public void TaskStore_ThrottlesOnlyProgressAndFlushesOnShutdown()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-snapshot-");
        var path = Path.Combine(directory.FullName, "tasks.json");
        long SavedBytes() => System.Text.Json.JsonSerializer.Deserialize(
            File.ReadAllBytes(path), RtspJsonContext.Default.ListRecordingTask)!.Single().BytesWritten;
        try
        {
            using (var store = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, path))
            {
                var task = store.Add(new RecordingTask { Status = RecordingStatus.Recording });
                store.UpdateProgress(task.Id, 188, null, out _);
                store.SaveIfNeeded(TimeSpan.FromSeconds(1));
                Assert.Equal(188, SavedBytes());

                store.UpdateProgress(task.Id, 376, null, out _);
                store.SaveIfNeeded(TimeSpan.FromMinutes(5));
                Assert.Equal(188, SavedBytes());
                Assert.Equal(376, store.GetById(task.Id)!.BytesWritten);
                store.SaveIfNeeded(TimeSpan.FromSeconds(301));
                Assert.Equal(376, SavedBytes());

                store.UpdateProgress(task.Id, 564, null, out _);
                store.TryUpdate(task.Id, current => current with { EndTime = DateTimeOffset.UtcNow });
                store.SaveIfNeeded(TimeSpan.FromSeconds(302));
                Assert.Equal(564, SavedBytes());
                store.UpdateProgress(task.Id, 752, null, out _);
            }
            Assert.Equal(752, SavedBytes());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void TaskStore_RetriesFailedSnapshotWithoutLosingPreviousFile()
    {
        var task = _store.Add(new RecordingTask());
        _store.SaveIfNeeded(TimeSpan.Zero);
        var original = File.ReadAllBytes(_tasksPath);
        var blocker = Directory.CreateDirectory(_tasksPath + ".tmp");
        try
        {
            _store.Remove(task.Id);
            _store.SaveIfNeeded(TimeSpan.FromSeconds(1));
            Assert.Equal(original, File.ReadAllBytes(_tasksPath));
        }
        finally
        {
            blocker.Delete();
        }

        _store.SaveIfNeeded(TimeSpan.FromMinutes(1));
        Assert.Equal("[]", File.ReadAllText(_tasksPath).Trim());
    }

    [Fact]
    public void TaskStore_LegacyJsonDefaultsFalseAndPersistsLookback()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-lookback-store-");
        var path = Path.Combine(directory.FullName, "tasks.json");
        try
        {
            File.WriteAllText(path, """[{"id":41,"channelId":7,"taskName":"legacy","isLive":false,"isHls":true}]""");
            using (var store = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, path))
            {
                var legacy = store.GetById(41);
                Assert.NotNull(legacy);
                Assert.False(legacy.IsLive);
                Assert.True(legacy.IsHls);
                Assert.False(legacy.IsLookback);
                var added = store.Add(new RecordingTask { TaskName = "lookback", IsLookback = true });
                Assert.Equal(42, added.Id);
            }

            using (var reloaded = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance, path))
            {
                var legacy = reloaded.GetById(41);
                var lookback = reloaded.GetById(42);
                Assert.NotNull(legacy);
                Assert.NotNull(lookback);
                Assert.False(legacy.IsLookback);
                Assert.True(lookback.IsLookback);
                Assert.Equal("legacy", legacy.TaskName);
                Assert.Equal("lookback", lookback.TaskName);
                Assert.Equal([41L, 42L], reloaded.GetPending().Select(task => task.Id).Order());
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public void Dispose()
    {
        _store.Dispose();
        if (File.Exists(_tasksPath))
        {
            File.Delete(_tasksPath);
        }
    }

    private static async Task SendLoopbackPcrAndWaitAsync(
        Stream stream, RecordingManager manager, long taskId, List<byte[]> sentPayloads,
        int pcrSeconds, bool useRtp, CancellationToken cancellationToken, int payloadCount = 1)
    {
        // Each frame is just under 64 KB, forcing earlier frames to disk as the next arrives.
        var payload = BuildLoopbackPcrPayload(pcrSeconds);
        for (var i = 0; i < payloadCount; i++)
        {
            await SendLoopbackMediaAsync(stream, payload, useRtp, cancellationToken);
            sentPayloads.Add(payload);
        }

        bool HasExpectedProgress()
        {
            Assert.True(manager.IsActive(taskId), "Recording stopped before the manager was asked to stop it.");
            var current = manager.GetTask(taskId);
            Assert.NotNull(current);
            Assert.Equal(RecordingStatus.Recording, current.Status);
            return current.PcrElapsedSeconds == pcrSeconds &&
                   current.BytesWritten >= sentPayloads.Sum(item => (long)item.Length);
        }

        while (!HasExpectedProgress())
        {
            // Progress is throttled to once per second; small non-PCR frames keep it flowing.
            await Task.Delay(200, cancellationToken);
            if (HasExpectedProgress()) return;
            var marker = TsPacketBuilder.WithoutPcr();
            await SendLoopbackMediaAsync(stream, marker, useRtp, cancellationToken);
            sentPayloads.Add(marker);
        }
    }

    private static byte[] BuildLoopbackPcrPayload(int pcrSeconds) =>
        TsPacketBuilder.Concatenate(Enumerable.Range(0, 340)
            .Select(index => index == 0
                ? TsPacketBuilder.WithPcr(pcrSeconds * 27_000_000L)
                : TsPacketBuilder.WithoutPcr())
            .ToArray());

    private static async Task SendLoopbackMediaAsync(Stream stream, byte[] payload, bool useRtp, CancellationToken cancellationToken)
    {
        byte[] media = useRtp ? [0x80, 33, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. payload] : payload;
        Assert.InRange(media.Length, 1, ushort.MaxValue);
        byte[] header = [0x24, 0, (byte)(media.Length >> 8), (byte)media.Length];
        await stream.WriteAsync((byte[])[.. header, .. media], cancellationToken);
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(20, cancellationToken);
        }
    }

    private RecordingManager CreateManager(ConfigurationService configuration, IRecordingService recordingService) =>
        new(_store, configuration, recordingService, _notifier,
            new TaskErrorLogService(_notifier), NullLogger<RecordingManager>.Instance);

    private void AssertFailedLookback(RecordingTask task)
    {
        Assert.True(task.IsLookback);
        Assert.Equal(RecordingStatus.Failed, task.Status);
        Assert.False(string.IsNullOrWhiteSpace(task.ErrorMessage));
        Assert.Matches(@"[\u4e00-\u9fff]", task.ErrorMessage!);
        Assert.NotNull(task.FinishedAt);
        Assert.Null(task.StartedAt);
        Assert.Equal(task, _store.GetById(task.Id));
        Assert.Contains(_notifier.Tasks, update => update.Id == task.Id && update.IsLookback &&
            update.Status == RecordingStatus.Failed && update.ErrorMessage == task.ErrorMessage &&
            update.FinishedAt == task.FinishedAt);
    }

    private RecordingTask AddTask(
        bool isLive,
        DateTimeOffset start,
        DateTimeOffset end,
        RecordingStatus status = RecordingStatus.Pending)
    {
        return _store.Add(new RecordingTask
        {
            ChannelId = 1,
            ChannelName = "CCTV-1",
            Url = isLive ? "http://udpxy/rtp/239.1.1.1:8000" : "rtsp://host/PLTV/1.smil",
            TaskName = "task",
            DisplayName = "task",
            IsLive = isLive,
            StartTime = start,
            EndTime = end,
            Status = status
        });
    }

    private sealed class RecordingNotifierFake : IRecordingNotifier
    {
        public ConcurrentQueue<RecordingTaskDto> Tasks { get; } = new();
        public ConcurrentQueue<TaskErrorLogMessage> ErrorLogMessages { get; } = new();

        public Task NotifyTaskUpdateAsync(RecordingTaskDto task, CancellationToken cancellationToken)
        {
            Tasks.Enqueue(task);
            return Task.CompletedTask;
        }

        public Task NotifyTaskErrorLogAsync(TaskErrorLogMessage message, CancellationToken cancellationToken)
        {
            ErrorLogMessages.Enqueue(message);
            return Task.CompletedTask;
        }
    }

    private sealed class BlockingCompletionLogger : ILogger<RecordingManager>, IDisposable
    {
        public TaskCompletionSource CompletionLogged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim AllowCompletion { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).Contains("录制任务完成，任务ID:", StringComparison.Ordinal))
            {
                CompletionLogged.TrySetResult();
                if (!AllowCompletion.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("completion logger was not released");
            }
        }

        public void Dispose() => AllowCompletion.Dispose();
    }

    private sealed class ControlledCompletionRecordingService : IRecordingService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<RecordingResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RecordingResult> RecordAsync(
            RecordingTask task, string outputPath, TimeSpan? targetDuration, string recordingTransport,
            Action<RecordingProgress> onProgress, CancellationToken cancellationToken, Stream? output = null, bool resolveVideoResolution = false)
        {
            Started.TrySetResult();
            return await Result.Task;
        }
    }

    private sealed class BlockingRecordingService(bool pauseOnStop = false) : IRecordingService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishStopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RecordingResult> RecordAsync(
            RecordingTask task,
            string outputPath,
            TimeSpan? targetDuration,
            string recordingTransport,
            Action<RecordingProgress> onProgress,
            CancellationToken cancellationToken,
            Stream? output = null, bool resolveVideoResolution = false)
        {
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Stopping.TrySetResult();
                if (pauseOnStop)
                {
                    await FinishStopping.Task;
                }
            }

            return new RecordingResult
            {
                Success = true,
                OutputPath = outputPath
            };
        }
    }

    private sealed class ProgressBlockingRecordingService(string? errorMessage = null) : IRecordingService
    {
        private Action<RecordingProgress>? _onProgress;
        private long _bytesWritten;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopping { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan? TargetDuration { get; private set; }
        public CancellationToken RecordingCancellation { get; private set; }

        public async Task<RecordingResult> RecordAsync(
            RecordingTask task,
            string outputPath,
            TimeSpan? targetDuration,
            string recordingTransport,
            Action<RecordingProgress> onProgress,
            CancellationToken cancellationToken,
            Stream? output = null, bool resolveVideoResolution = false)
        {
            TargetDuration = targetDuration;
            RecordingCancellation = cancellationToken;
            _onProgress = onProgress;
            Started.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Stopping.TrySetResult();
            }

            return new RecordingResult
            {
                Success = false,
                ErrorMessage = errorMessage,
                BytesWritten = Interlocked.Read(ref _bytesWritten),
                OutputPath = outputPath
            };
        }

        public void ReportProgress(double? pcrElapsedSeconds, long bytesWritten)
        {
            Interlocked.Exchange(ref _bytesWritten, bytesWritten);
            _onProgress?.Invoke(new RecordingProgress
            {
                BytesWritten = bytesWritten,
                PcrElapsedSeconds = pcrElapsedSeconds
            });
        }
    }

    private sealed class FileWritingRecordingService : IRecordingService
    {
        public async Task<RecordingResult> RecordAsync(
            RecordingTask task, string outputPath, TimeSpan? targetDuration, string recordingTransport,
            Action<RecordingProgress> onProgress, CancellationToken cancellationToken, Stream? output = null, bool resolveVideoResolution = false)
        {
            await using var file = new FileStream(outputPath, FileMode.CreateNew);
            await file.WriteAsync(new byte[] { 0x47 }, cancellationToken);
            return new RecordingResult { Success = true, BytesWritten = 1, OutputPath = outputPath };
        }
    }

    private sealed class NoopRecordingService : IRecordingService
    {
        public Task<RecordingResult> RecordAsync(
            RecordingTask task,
            string outputPath,
            TimeSpan? targetDuration,
            string recordingTransport,
            Action<RecordingProgress> onProgress,
            CancellationToken cancellationToken,
            Stream? output = null, bool resolveVideoResolution = false)
        {
            return Task.FromResult(new RecordingResult
            {
                Success = true,
                OutputPath = outputPath
            });
        }
    }
}
