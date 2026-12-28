using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class AutoRecServiceTests : IDisposable
{
    private readonly string _directory;
    private readonly ConfigurationService _configuration;
    private readonly RecordingTaskStore _taskStore;
    private readonly AutoRecRuleStore _ruleStore;
    private readonly RecordingManager _manager;
    private readonly FakeEpgService _epg;
    private readonly AutoRecService _service;
    private readonly int _channelId1;
    private readonly int _channelId2;

    public AutoRecServiceTests()
    {
        _directory = Directory.CreateTempSubdirectory("rtsp-autorec-").FullName;
        _configuration = new ConfigurationService(_directory);
        _channelId1 = _configuration.AddChannel(new ChannelConfig { Name = "CCTV1 4K", Url = "rtp://239.1.1.1:8000" }).Id;
        _channelId2 = _configuration.AddChannel(new ChannelConfig { Name = "CCTV1 HD", Url = "rtp://239.1.1.2:8000" }).Id;
        _taskStore = new RecordingTaskStore(
            NullLogger<RecordingTaskStore>.Instance,
            Path.Combine(_directory, "tasks.json"));
        _ruleStore = new AutoRecRuleStore(
            NullLogger<AutoRecRuleStore>.Instance,
            Path.Combine(_directory, "autorec.json"));
        var notifier = new NotifierFake();
        _manager = new RecordingManager(
            _taskStore,
            _configuration,
            new NoopRecordingService(),
            notifier,
            new TaskErrorLogService(notifier),
            NullLogger<RecordingManager>.Instance);
        _epg = new FakeEpgService();
        _service = new AutoRecService(
            _ruleStore,
            _configuration,
            _epg,
            _manager,
            NullLogger<AutoRecService>.Instance);
    }

    [Fact]
    public async Task Scan_CreatesTaskForEveryBoundSourceAndAppliesOffsets()
    {
        var now = DateTimeOffset.Parse("2026-12-05T10:00:00+08:00");
        var programStart = DateTimeOffset.Parse("2026-12-05T11:00:00+08:00");
        _epg.SetPrograms("epg1", "新闻联播", programStart, programStart.AddHours(1));

        var rule = _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding
                {
                    EpgChannelId = "epg1",
                    EpgChannelName = "CCTV1",
                    ChannelIds = [_channelId1, _channelId2]
                }
            ],
            PreOffsetMinutes = 5,
            PostOffsetMinutes = 10
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        var tasks = _manager.GetAllTasks().OrderBy(task => task.ChannelId).ToArray();
        Assert.Equal(2, tasks.Length);
        Assert.All(tasks, task =>
        {
            Assert.Equal(rule.Id, task.AutoRecRuleId);
            Assert.Equal("epg1_news", task.AutoRecProgramId);
            Assert.Equal(programStart.AddMinutes(-5), task.StartTime);
            Assert.Equal(programStart.AddHours(1).AddMinutes(10), task.EndTime);
            Assert.False(task.AutoRecOverride);
        });
    }

    [Fact]
    public async Task Scan_IgnoresDuplicateEpgChannelAliases()
    {
        var now = DateTimeOffset.Parse("2026-12-05T10:00:00+08:00");
        var programStart = DateTimeOffset.Parse("2026-12-05T11:00:00+08:00");
        _epg.SetPrograms("epg1", "新闻联播", programStart, programStart.AddHours(1));
        _epg.AddChannelAlias("epg1", "示例卫视 别名");
        var rule = _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding
                {
                    EpgChannelId = "epg1",
                    EpgChannelName = "示例卫视",
                    ChannelIds = [_channelId1]
                }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        var task = Assert.Single(_manager.GetAllTasks());
        Assert.Equal(rule.Id, task.AutoRecRuleId);
    }

    [Fact]
    public async Task Scan_SkipsWindowCoveredByEarlierRuleInSameScan()
    {
        var now = DateTimeOffset.UtcNow;
        _epg.SetPrograms("epg1", "新闻联播", now.AddHours(1), now.AddHours(2));
        var request = new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings = [new AutoRecBinding { EpgChannelId = "epg1", ChannelIds = [_channelId1] }],
            PreOffsetMinutes = 10
        };
        var first = _service.Create(request);
        _service.Create(request with { Name = "联播", Keywords = ["联播"], PreOffsetMinutes = 5 });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        var task = Assert.Single(_manager.GetAllTasks());
        Assert.Equal(first.Id, task.AutoRecRuleId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scan_FollowsEpgTimeChangeUntilUserOverrides(bool retrying)
    {
        var now = DateTimeOffset.UtcNow;
        var programStart = now.AddHours(1);
        _epg.SetPrograms("epg1", "新闻联播", programStart, programStart.AddHours(1));
        var rule = _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding { EpgChannelId = "epg1", EpgChannelName = "CCTV1", ChannelIds = [_channelId1] }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        var task = Assert.Single(_manager.GetAllTasks());
        if (retrying)
        {
            _taskStore.TryUpdate(task.Id, current => current with { Status = RecordingStatus.Failed });
            task = _taskStore.Add(task with { RetryOfTaskId = task.Id, AutoRetryAttempt = 1, RetryNotBefore = now.AddSeconds(10) });
        }

        _epg.SetPrograms("epg1", "新闻联播", programStart.AddMinutes(30), programStart.AddMinutes(90));
        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        task = _manager.GetTask(task.Id)!;
        Assert.Equal(programStart.AddMinutes(30), task.StartTime);
        Assert.Equal(programStart.AddMinutes(90), task.EndTime);

        var manualStart = programStart.AddHours(2);
        var manualEnd = programStart.AddHours(3);
        await _manager.UpdateTaskTimeAsync(task.Id, manualStart, manualEnd, CancellationToken.None, "手动编辑名称");

        _epg.SetPrograms("epg1", "新闻联播", programStart.AddHours(4), programStart.AddHours(5));
        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        var overridden = _manager.GetTask(task.Id)!;
        Assert.True(overridden.AutoRecOverride);
        Assert.Equal(manualStart, overridden.StartTime);
        Assert.Equal(manualEnd, overridden.EndTime);
        Assert.Equal("手动编辑名称", overridden.DisplayName);
        Assert.StartsWith("手动编辑名称_", overridden.TaskName);
    }

    [Fact]
    public async Task Scan_ContinuesWithOtherSourcesAndProgramsAfterRescheduleConflict()
    {
        var now = DateTimeOffset.UtcNow;
        var programStart = now.AddHours(1);
        var programEnd = programStart.AddHours(1);
        _epg.SetPrograms("epg1", "新闻联播", programStart, programEnd);
        var rule = _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding { EpgChannelId = "epg1", EpgChannelName = "CCTV1", ChannelIds = [_channelId1, _channelId2] }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        var firstSource = Assert.Single(_manager.GetAllTasks(), task => task.ChannelId == _channelId1);
        var secondSource = Assert.Single(_manager.GetAllTasks(), task => task.ChannelId == _channelId2);
        var newEnd = programEnd.AddMinutes(15);
        var manual = await _manager.CreateTaskAsync(new RecordingTaskCreateRequest
        {
            ChannelId = _channelId1,
            StartTime = programStart,
            EndTime = newEnd
        }, CancellationToken.None);
        var nextStart = newEnd.AddHours(1);
        _epg.SetPrograms("epg1",
            ("epg1_news", "新闻联播", programStart, newEnd),
            ("epg1_late_news", "晚间新闻", nextStart, nextStart.AddHours(1)));
        var nextScan = now.AddMinutes(1);

        await _service.ScanAndSyncAsync(nextScan, CancellationToken.None);

        Assert.Equal(programEnd, _manager.GetTask(firstSource.Id)!.EndTime);
        Assert.Equal(newEnd, _manager.GetTask(secondSource.Id)!.EndTime);
        Assert.Equal(newEnd, _manager.GetTask(manual.Id)!.EndTime);
        var laterTasks = _manager.GetAllTasks().Where(task => task.AutoRecProgramId == "epg1_late_news").ToArray();
        Assert.Equal(new[] { _channelId1, _channelId2 }, laterTasks.Select(task => task.ChannelId).Order());
        Assert.Equal(nextScan, _ruleStore.GetById(rule.Id)!.LastSyncAt);
    }

    [Fact]
    public async Task Scan_UpdatesEndTimeOfRecordingLiveTask()
    {
        var now = DateTimeOffset.UtcNow;
        var programStart = now.AddMinutes(30);
        var programEnd = now.AddHours(1);
        _epg.SetPrograms("epg1", "新闻联播", programStart, programEnd);
        _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding { EpgChannelId = "epg1", EpgChannelName = "CCTV1", ChannelIds = [_channelId1] }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        var task = Assert.Single(_manager.GetAllTasks());
        _taskStore.TryUpdate(task.Id, current => current with
        {
            Status = RecordingStatus.Recording,
            StartedAt = now
        });

        _epg.SetPrograms("epg1", "新闻联播", programStart, programEnd.AddMinutes(30));
        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        var updated = _manager.GetTask(task.Id)!;
        Assert.Equal(programEnd.AddMinutes(30), updated.EndTime);
        Assert.False(updated.AutoRecOverride);
    }

    [Fact]
    public async Task SuppressTask_PreventsRecreationAfterUserDeletesIt()
    {
        var now = DateTimeOffset.Parse("2026-12-05T10:00:00+08:00");
        var programStart = DateTimeOffset.Parse("2026-12-05T11:00:00+08:00");
        _epg.SetPrograms("epg1", "新闻联播", programStart, programStart.AddHours(1));
        _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding { EpgChannelId = "epg1", EpgChannelName = "CCTV1", ChannelIds = [_channelId1] }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        var task = Assert.Single(_manager.GetAllTasks());
        _service.SuppressTask(task);
        Assert.True(_manager.DeleteTask(task.Id));

        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        Assert.Empty(_manager.GetAllTasks());
    }

    [Fact]
    public async Task DisableRule_RemovesPendingNonOverriddenTasks()
    {
        var now = DateTimeOffset.Parse("2026-12-05T10:00:00+08:00");
        var programStart = DateTimeOffset.Parse("2026-12-05T11:00:00+08:00");
        _epg.SetPrograms("epg1", "新闻联播", programStart, programStart.AddHours(1));
        var rule = _service.Create(new AutoRecRuleUpsertRequest
        {
            Name = "新闻",
            Keywords = ["新闻"],
            Bindings =
            [
                new AutoRecBinding { EpgChannelId = "epg1", EpgChannelName = "CCTV1", ChannelIds = [_channelId1] }
            ]
        });

        await _service.ScanAndSyncAsync(now, CancellationToken.None);
        Assert.Single(_manager.GetAllTasks());

        _service.Update(rule.Id, new AutoRecRuleUpsertRequest
        {
            Name = rule.Name,
            Keywords = rule.Keywords,
            Bindings = rule.Bindings,
            Enabled = false
        });
        await _service.ScanAndSyncAsync(now, CancellationToken.None);

        Assert.Empty(_manager.GetAllTasks());
    }

    public void Dispose()
    {
        _taskStore.Dispose();
        _ruleStore.Dispose();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch
        {
            // 忽略临时目录清理失败。
        }
    }

    private sealed class FakeEpgService : IEpgService
    {
        private List<EpgChannelWithPrograms> _channels = [];

        public void SetPrograms(string channelId, string title, DateTimeOffset start, DateTimeOffset end) =>
            SetPrograms(channelId, ("epg1_news", title, start, end));

        public void SetPrograms(string channelId, params (string Id, string Title, DateTimeOffset Start, DateTimeOffset End)[] programs)
        {
            _channels =
            [
                new EpgChannelWithPrograms
                {
                    Channel = new EpgChannel { Id = channelId, Name = "CCTV1" },
                    Programs = programs.Select(program => new EpgProgram
                    {
                        Id = program.Id,
                        ChannelId = channelId,
                        Title = program.Title,
                        StartTime = program.Start.UtcDateTime,
                        EndTime = program.End.UtcDateTime
                    }).ToList()
                }
            ];
        }

        public void AddChannelAlias(string channelId, string aliasName)
        {
            var existing = _channels.First(item => item.Channel.Id == channelId);
            _channels.Add(new EpgChannelWithPrograms
            {
                Channel = new EpgChannel { Id = channelId, Name = aliasName },
                Programs = existing.Programs
            });
        }

        public Task<List<EpgChannel>> GetChannelsAsync() => Task.FromResult(_channels.Select(item => item.Channel).ToList());
        public Task<List<EpgProgram>> GetChannelProgramsAsync(string channelId) =>
            Task.FromResult(_channels.FirstOrDefault(item => item.Channel.Id == channelId)?.Programs ?? []);
        public Task<List<EpgChannelWithPrograms>> GetAllChannelProgramsAsync() => Task.FromResult(_channels);
        public Task<List<CurrentProgramInfo>> GetCurrentProgramsAsync() => Task.FromResult(new List<CurrentProgramInfo>());
        public Task RefreshEpgDataAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<List<string>> GetCategoriesAsync() => Task.FromResult(new List<string>());
        public Task<List<EpgChannel>> GetChannelsByCategoryAsync(string category) => Task.FromResult(new List<EpgChannel>());
        public Task<DateTime?> GetLastUpdateTimeAsync() => Task.FromResult<DateTime?>(null);
        public Task SaveEpgDataAsync(EpgDataCache epgData) => Task.CompletedTask;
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
            Stream? output = null, bool resolveVideoResolution = false) =>
            Task.FromResult(new RecordingResult { Success = true, OutputPath = outputPath });
    }

    private sealed class NotifierFake : IRecordingNotifier
    {
        public Task NotifyTaskUpdateAsync(RecordingTaskDto task, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task NotifyTaskErrorLogAsync(TaskErrorLogMessage message, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
