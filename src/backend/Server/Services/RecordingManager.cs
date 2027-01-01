using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text;
using RtspRecServer.Server.Recording;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal sealed record AutoRecTaskContext(
    long RuleId,
    string ProgramId,
    DateTimeOffset ProgramStart,
    DateTimeOffset ProgramEnd);

public sealed class RecordingTaskStateConflictException(string message) : InvalidOperationException(message)
{
}

public sealed partial class RecordingManager
{
    private readonly RecordingTaskStore _taskStore;
    private readonly ConfigurationService _configurationService;
    private readonly IRecordingService _recordingService;
    private readonly IRecordingNotifier _notifier;
    private readonly TaskErrorLogService _errorLog;
    private readonly ILogger<RecordingManager> _logger;
    private readonly ConcurrentDictionary<long, RecordingSession> _activeSessions = new();
    private readonly object _taskTransitionLock = new();
    private Task? _shutdownCompletion;

    public RecordingManager(
        RecordingTaskStore taskStore,
        ConfigurationService configurationService,
        IRecordingService recordingService,
        IRecordingNotifier notifier,
        TaskErrorLogService errorLog,
        ILogger<RecordingManager> logger)
    {
        _taskStore = taskStore;
        _configurationService = configurationService;
        _recordingService = recordingService;
        _notifier = notifier;
        _errorLog = errorLog;
        _logger = logger;
    }

    public int ActiveCount => _activeSessions.Count;

    public IReadOnlyCollection<RecordingTask> GetAllTasks()
    {
        var tasks = _taskStore.GetAll().OrderBy(t => t.Id).ToList();
        var mergedTasks = new List<RecordingTask>(tasks.Count);
        
        foreach (var task in tasks)
        {
            if (task.Status == RecordingStatus.Recording && _activeSessions.TryGetValue(task.Id, out var session))
            {
                mergedTasks.Add(task with 
                { 
                    BytesWritten = session.BytesWritten,
                    PcrElapsedSeconds = session.GetPcrElapsedSeconds()
                });
            }
            else
            {
                mergedTasks.Add(task);
            }
        }
        
        return mergedTasks;
    }

    internal ActiveRecordingTasks GetActiveTasks()
    {
        var (tasks, historyTotal) = _taskStore.GetActive();
        Array.Sort(tasks, (left, right) => left.Id.CompareTo(right.Id));
        var items = Array.ConvertAll(tasks, task =>
        {
            var dto = ToDto(task);
            if (task.Status != RecordingStatus.Recording || !_activeSessions.TryGetValue(task.Id, out var session))
            {
                return dto;
            }

            return dto with
            {
                BytesWritten = session.BytesWritten,
                PcrElapsedSeconds = session.GetPcrElapsedSeconds(),
                CurrentBitrateKbps = session.GetCurrentBitrateKbps()
            };
        });
        return new ActiveRecordingTasks { Items = items, HistoryTotal = historyTotal };
    }

    internal List<RecordingSourceBitrate> GetSourceBitrates(ChannelProbeService probes)
    {
        // 按媒体时长加权，避免短任务的码率波动主导预测。只在显式查询时扫描一次历史。
        var totals = new Dictionary<(int Id, string Key), (double Bytes, double Seconds)>();
        foreach (var task in _taskStore.GetAll())
        {
            if (task.Status != RecordingStatus.Completed || task.IsSkipped || task.BytesWritten <= 0 ||
                GetChannelSourceKey(task) is not { } key)
            {
                continue;
            }

            var seconds = GetMediaSeconds(task);
            if (seconds <= 0 || !double.IsFinite(seconds))
            {
                continue;
            }

            var source = (task.ChannelId, key);
            var total = totals.GetValueOrDefault(source);
            totals[source] = (total.Bytes + task.BytesWritten, total.Seconds + seconds);
        }

        var rates = new List<RecordingSourceBitrate>(totals.Count);
        foreach (var (source, total) in totals)
        {
            var kbps = total.Bytes * 8 / 1000 / total.Seconds;
            if (kbps > 0 && double.IsFinite(kbps))
            {
                rates.Add(new RecordingSourceBitrate(source.Id, source.Key, kbps));
            }
        }
        foreach (var channel in _configurationService.GetChannels())
        {
            if (probes.GetProfileBitrate(channel) is > 0 and var kbps && double.IsFinite(kbps))
            {
                var key = channel.SourceKey;
                if (!totals.ContainsKey((channel.Id, key)))
                {
                    rates.Add(new RecordingSourceBitrate(channel.Id, key, kbps));
                }
            }
        }
        return rates;
    }

    private static double GetMediaSeconds(RecordingTask task)
    {
        if (task.PcrElapsedSeconds is > 0 and var pcr && double.IsFinite(pcr))
        {
            return pcr;
        }

        // TS 分析器按收流耗时计算码率。回放可能加速下载，没有 PCR 时只能用完成的节目时间段。
        if (task.IsLive && !task.IsLookback)
        {
            if (task.TsCheck?.BitrateKbps is > 0 and var kbps && double.IsFinite(kbps))
            {
                return task.BytesWritten * 8.0 / 1000 / kbps;
            }
            if (task.StartedAt is { } start && task.FinishedAt is { } finish && finish > start)
            {
                return (finish - start).TotalSeconds;
            }
        }
        return (task.EndTime - task.StartTime).TotalSeconds;
    }

    private static Dictionary<long, RecordingTask> IndexRetryParents(IReadOnlyCollection<RecordingTask> tasks)
    {
        var parentIds = tasks.Where(task => task.RetryRootTaskId is null && task.RetryOfTaskId.HasValue)
            .Select(task => task.RetryOfTaskId!.Value).ToHashSet();
        return parentIds.Count == 0
            ? new Dictionary<long, RecordingTask>()
            : tasks.Where(task => parentIds.Contains(task.Id)).ToDictionary(task => task.Id);
    }

    private static long GetRootId(RecordingTask task, IReadOnlyDictionary<long, RecordingTask> retries)
    {
        // 已知根 ID 时无需查找；旧记录只沿更小的父 ID 追溯，防止坏数据形成环。
        while (task.RetryRootTaskId is null && task.RetryOfTaskId is { } parentId &&
               parentId < task.Id && retries.TryGetValue(parentId, out var parent))
        {
            task = parent;
        }
        return task.RetryRootTaskId ?? task.RetryOfTaskId ?? task.Id;
    }

    internal RecordingFailureSummary GetFailureSummary(DateTimeOffset now)
    {
        var tasks = _taskStore.GetAll();
        var since = now.AddDays(-1);
        var parents = IndexRetryParents(tasks);

        static bool IsLater(RecordingTask task, RecordingTask failure) =>
            task.FinishedAt is { } finished && finished != failure.FinishedAt
                ? finished > failure.FinishedAt
                : task.Id > failure.Id;

        var groups = new Dictionary<long, (RecordingTask Failure, int Count, RecordingTask? ActiveRetry)>();
        foreach (var task in tasks)
        {
            if (task.Status != RecordingStatus.Failed || task.FinishedAt is not { } finished || finished < since || finished > now)
            {
                continue;
            }

            var rootId = GetRootId(task, parents);
            if (!groups.TryGetValue(rootId, out var group))
            {
                groups.Add(rootId, (task, 1, null));
                continue;
            }
            if (IsLater(task, group.Failure))
            {
                group.Failure = task;
            }
            group.Count++;
            groups[rootId] = group;
        }

        // 手动重试可能从同一父任务分叉，停止的分支不能覆盖其他分支的成功或进行中状态。
        foreach (var retry in tasks)
        {
            if ((retry.RetryRootTaskId ?? retry.RetryOfTaskId) is null || retry.FinishedAt > now)
            {
                continue;
            }
            var rootId = GetRootId(retry, parents);
            if (!groups.TryGetValue(rootId, out var group))
            {
                continue;
            }
            if (retry.Status == RecordingStatus.Completed && IsLater(retry, group.Failure))
            {
                groups.Remove(rootId);
            }
            else if (retry.Status is RecordingStatus.Pending or RecordingStatus.Recording &&
                     (group.ActiveRetry is null || retry.Id > group.ActiveRetry.Id))
            {
                group.ActiveRetry = retry;
                groups[rootId] = group;
            }
        }

        var items = groups.Values.OrderByDescending(group => group.Failure.FinishedAt)
            .ThenByDescending(group => group.Failure.Id)
            .Take(5)
            .Select(group => new RecordingFailureGroup(ToDto(group.Failure), group.Count,
                group.ActiveRetry is null ? null : ToDto(group.ActiveRetry)))
            .ToArray();
        return new RecordingFailureSummary(groups.Count, items);
    }

    internal RecordingTaskHistoryPage GetTaskHistory(
        int page = 1,
        int pageSize = 20,
        string? q = null,
        RecordingStatus? status = null,
        string? source = null,
        DateTimeOffset? from = null,
        DateTimeOffset? until = null,
        bool finishedOnly = false)
    {
        var query = q?.Trim() ?? string.Empty;
        var idOnly = query.StartsWith('#');
        var idText = idOnly ? query[1..] : query;
        var hasId = long.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
                    id.ToString(CultureInfo.InvariantCulture) == idText;

        var matches = _taskStore.GetAll().Where(task =>
        {
            if (task.Status is not (RecordingStatus.Completed or RecordingStatus.Failed or RecordingStatus.Stopped) ||
                (status.HasValue && task.Status != status) || (finishedOnly && task.FinishedAt is null))
            {
                return false;
            }

            var time = task.FinishedAt ?? task.EndTime;
            if (time < from || time >= until)
            {
                return false;
            }

            var taskSource = task.AutoRecRuleId.HasValue ? "auto" : task.TimerId.HasValue ? "timer" : "manual";
            if (source is not null && source != taskSource)
            {
                return false;
            }

            if (query.Length == 0 || (hasId && task.Id == id))
            {
                return true;
            }

            return !idOnly && (task.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                               task.TaskName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                               task.ChannelName?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        }).ToList();

        pageSize = Math.Clamp(pageSize, 1, 100);
        var lastPage = matches.Count == 0 ? 1 : (matches.Count - 1) / pageSize + 1;
        page = Math.Clamp(page, 1, lastPage);
        var items = matches.OrderByDescending(task => task.FinishedAt ?? task.EndTime)
            .ThenByDescending(task => task.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(ToDto)
            .ToArray();
        return new RecordingTaskHistoryPage { Items = items, Total = matches.Count, Page = page };
    }

    internal RecordingTask[] GetPendingTasks()
    {
        var pending = _taskStore.GetPending();
        Array.Sort(pending, (left, right) =>
        {
            var byStart = left.StartTime.CompareTo(right.StartTime);
            return byStart != 0 ? byStart : left.Id.CompareTo(right.Id);
        });
        return pending;
    }

    public RecordingTask? GetTask(long id)
    {
        var task = _taskStore.GetById(id);
        if (task?.Status == RecordingStatus.Recording && _activeSessions.TryGetValue(id, out var session))
        {
            return task with 
            { 
                BytesWritten = session.BytesWritten,
                PcrElapsedSeconds = session.GetPcrElapsedSeconds()
            };
        }
        return task;
    }

    public Task<RecordingTask> CreateTaskAsync(RecordingTaskCreateRequest request, CancellationToken cancellationToken) =>
        CreateTaskAsync(request, null, null, cancellationToken);

    private static RecordingTaskCreateRequest[] PrepareBatch(RecordingTaskCreateRequest[] drafts, DateTimeOffset now)
    {
        if (drafts.Length == 0 || drafts.Any(d => d is null) ||
            drafts.Select(d => d.ChannelId).Distinct().Count() != drafts.Length)
        {
            throw new InvalidOperationException("请选择频道，每个频道只能添加一次");
        }

        var first = drafts[0];
        if (first.StartTime == default || first.EndTime <= first.StartTime ||
            drafts.Any(d => d.StartTime != first.StartTime || d.EndTime != first.EndTime ||
                d.StartImmediately != first.StartImmediately || d.KeepEndTime != first.KeepEndTime ||
                d.IsLookback || d.TimerId.HasValue))
        {
            throw new InvalidOperationException("批量录制需要相同且有效的起止时间");
        }

        // 所有协议共用同一时间基准，避免逐个创建时 RTSP 与其他频道的时段错开。
        if (!first.StartImmediately)
        {
            return drafts;
        }
        // 只手动指定结束时间时，填写表单花费的时间不能顺延到节目结束之后。
        var duration = first.EndTime - (first.KeepEndTime ? now : first.StartTime);
        if (duration <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("立即录制的结束时间必须晚于当前时间");
        }
        if (duration > DateTimeOffset.MaxValue - now)
        {
            throw new InvalidOperationException("录制时间超出有效范围");
        }
        return drafts.Select(d => d with { StartTime = now, EndTime = now + duration }).ToArray();
    }

    internal async Task<ChannelBulkEditResult> CreateTasksAsync(
        RecordingTaskCreateRequest[] drafts, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var succeeded = new List<int>();
        var failed = new List<ChannelBulkEditFailure>();
        foreach (var draft in PrepareBatch(drafts, now))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await CreateTaskAsync(draft, null, null, cancellationToken, batchTime: now);
                succeeded.Add(draft.ChannelId);
            }
            catch (InvalidOperationException ex)
            {
                failed.Add(new ChannelBulkEditFailure { Id = draft.ChannelId, Message = ex.Message });
            }
        }
        return new ChannelBulkEditResult
        {
            Succeeded = succeeded.Count,
            Failed = failed.Count,
            SucceededIds = succeeded.ToArray(),
            FailedItems = failed.ToArray()
        };
    }

    internal Task<RecordingTask> CreateTimerTaskAsync(RecordingTaskCreateRequest request, DateTimeOffset windowStart, CancellationToken cancellationToken) =>
        CreateTaskAsync(request, null, windowStart, cancellationToken);

    internal Task<RecordingTask> CreateAutoRecTaskAsync(
        RecordingTaskCreateRequest request,
        AutoRecTaskContext autoRec,
        CancellationToken cancellationToken) =>
        CreateTaskAsync(request, null, null, cancellationToken, autoRec);

    public async Task<RecordingTask?> RetryTaskAsync(long id, CancellationToken cancellationToken)
    {
        var original = _taskStore.GetById(id);
        if (original is null)
        {
            return null;
        }

        return await CreateTaskAsync(new RecordingTaskCreateRequest
        {
            ChannelId = original.ChannelId,
            StartTime = original.StartTime,
            EndTime = original.EndTime,
            TaskName = original.DisplayName,
            IsLookback = original.IsLookback,
            PreferRtspLiveRecording = original.PreferRtspLiveRecording,
            AllowRtspPlaybackExtension = original.AllowRtspPlaybackExtension
        }, id, null, cancellationToken);
    }

    private ChannelConfig GetTaskChannel(RecordingTaskCreateRequest request, bool preview)
    {
        var channel = _configurationService.GetChannels(createIfMissing: !preview).FirstOrDefault(c => c.Id == request.ChannelId);
        return ValidateTaskChannel(request, channel, preview);
    }

    private ChannelConfig ValidateTaskChannel(RecordingTaskCreateRequest request, ChannelConfig? channel, bool preview)
    {
        if (request.ExpectedChannelSourceKey is { } expectedKey &&
            !string.Equals(channel?.SourceKey, expectedKey, StringComparison.Ordinal))
        {
            throw new RecordingTaskStateConflictException("录制源已变化或已删除，请刷新频道列表并重新选择");
        }

        if (channel is null)
        {
            if (!preview)
            {
                _logger.LogError("创建录制任务失败：频道不存在，频道ID: {ChannelId}", request.ChannelId);
            }
            throw new InvalidOperationException("频道不存在");
        }
        return channel;
    }

    private static RecordingTask PlanTask(RecordingTaskCreateRequest request, ChannelConfig channel, AppConfig config, DateTimeOffset now)
    {
        var isRtsp = LiveSourceClassifier.IsRtsp(channel.Url);
        var rtspSourceUrl = isRtsp && !RecordingUrlBuilder.HasPlaybackParameters(channel.Url) ? channel.Url : null;
        var preferRtspLive = request.PreferRtspLiveRecording ?? config.PreferRtspLiveRecording;
        var allowRtspExtension = request.AllowRtspPlaybackExtension ?? config.AllowRtspPlaybackExtension;
        if (request.StartImmediately && rtspSourceUrl is not null && !request.IsLookback)
        {
            var duration = request.EndTime - request.StartTime;
            request = request with { StartTime = now, EndTime = now + duration };
        }
        var isHls = LiveSourceClassifier.IsHls(channel.Url);
        var isHlsCatchup = isHls &&
            (request.IsLookback || LiveSourceClassifier.IsHlsCatchup(channel.Url) ||
             request.StartTime < now.AddMinutes(-1));
        var rtspLive = rtspSourceUrl is not null && preferRtspLive && !request.IsLookback && request.StartTime >= now;
        var isLive = rtspLive || (!isHlsCatchup && LiveSourceClassifier.IsLive(channel.Url));

        return new RecordingTask
        {
            ChannelId = channel.Id,
            ChannelName = channel.Name,
            ChannelSourceKey = channel.SourceKey,
            Url = channel.Url,
            IsLive = isLive,
            IsHls = isHls,
            IsLookback = request.IsLookback,
            RtspSourceUrl = rtspSourceUrl,
            PreferRtspLiveRecording = isRtsp ? preferRtspLive : null,
            AllowRtspPlaybackExtension = isRtsp ? allowRtspExtension : null,
            StartTime = request.StartTime,
            EndTime = request.EndTime,
            CreatedAt = now,
            TimerId = request.TimerId
        };
    }

    private async Task<RecordingTask> CreateTaskAsync(
        RecordingTaskCreateRequest request,
        long? retryTaskId,
        DateTimeOffset? timerWindowStart,
        CancellationToken cancellationToken,
        AutoRecTaskContext? autoRec = null,
        DateTimeOffset? batchTime = null)
    {
        if (request.EndTime <= request.StartTime)
        {
            throw new InvalidOperationException("结束时间必须大于开始时间");
        }

        _logger.LogInformation("开始创建录制任务，频道ID: {ChannelId}, 开始时间: {StartTime}, 结束时间: {EndTime}",
            request.ChannelId, request.StartTime, request.EndTime);

        var channel = GetTaskChannel(request, preview: false);
        var now = batchTime ?? DateTimeOffset.UtcNow;
        var config = _configurationService.GetAppConfig();
        var plan = PlanTask(request, channel, config, now);
        if (batchTime.HasValue && plan.IsLive && plan.EndTime <= now)
        {
            throw new InvalidOperationException("直播录制的结束时间必须晚于当前时间");
        }

        // 文件名和播放时间统一使用配置的业务时区（默认 Asia/Shanghai），
        // 避免服务端容器为 UTC 时，文件名/playseek 与界面时间相差 8 小时。
        var timeZone = _configurationService.GetTimeZone();
        var baseName = string.IsNullOrWhiteSpace(request.TaskName)
            ? (plan.IsLive ? "Live" : "Playback")
            : request.TaskName.Trim();
        var task = plan with
        {
            TaskName = BuildTaskName(baseName, channel.Name, plan.IsLive, plan.StartTime, plan.EndTime, timeZone),
            DisplayName = baseName,
            CreatedAt = DateTimeOffset.UtcNow,
            TimerWindowStart = timerWindowStart,
            AutoRecRuleId = autoRec?.RuleId,
            AutoRecProgramId = autoRec?.ProgramId,
            AutoRecProgramStart = autoRec?.ProgramStart,
            AutoRecProgramEnd = autoRec?.ProgramEnd
        };

        var playbackUrl = task.Url;
        if (!task.IsLive)
        {
            var playbackTimeZone = _configurationService.GetPlaybackTimeZone(channel.Url);
            playbackUrl = task.IsHls
                ? HlsUrlBuilder.Build(channel.Url, task.StartTime, task.EndTime, playbackTimeZone)
                : RecordingUrlBuilder.Build(task, playbackTimeZone, request.AllowRtspPlaybackExtension ?? config.AllowRtspPlaybackExtension);
        }

        var prepared = task with { Url = playbackUrl };
        if (IsUnsupportedLookback(prepared))
        {
            // 在加入存储前就设置终态，调度器永远看不到可启动的直播任务。
            prepared = FailUnsupportedLookback(prepared, DateTimeOffset.UtcNow);
        }

        RecordingTask created;
        lock (_taskTransitionLock)
        {
            if (retryTaskId is { } id)
            {
                var original = _taskStore.GetById(id);
                if (original is null || !CanRetry(original))
                {
                    throw new InvalidOperationException("仅可重试已结束的失败或停止任务，请等待录制收尾完成");
                }
                if (HasActiveRetry(original))
                {
                    throw new InvalidOperationException("该任务已有排队或录制中的重试");
                }
                prepared = prepared with { RetryOfTaskId = original.Id, RetryRootTaskId = original.RetryRootTaskId ?? original.Id };
                if (original.IsLookback != request.IsLookback)
                {
                    throw new InvalidOperationException("原任务的回看状态已变化，请重新重试");
                }
                if (!original.IsLookback &&
                    ((original.IsLive && !LiveSourceClassifier.IsRtsp(original.Url)) || task.IsLive) &&
                    task.EndTime <= DateTimeOffset.UtcNow)
                {
                    throw new InvalidOperationException("原直播时段已结束，请选择新的录制时间");
                }
            }

            if (_taskStore.GetAll().Any(t => !t.IsSkipped && t.ChannelId == request.ChannelId &&
                                             t.StartTime == task.StartTime &&
                                             t.EndTime == task.EndTime &&
                                             (!retryTaskId.HasValue || !CanRetry(t))))
            {
                throw new InvalidOperationException("已存在相同参数的录制任务");
            }

            created = _taskStore.Add(prepared);
        }

        await PublishCreatedTaskAsync(created, cancellationToken);
        return created;
    }

    private async Task PublishCreatedTaskAsync(RecordingTask created, CancellationToken cancellationToken)
    {
        _logger.LogInformation("录制任务创建成功，任务ID: {TaskId}, 任务名称: {TaskName}, 频道: {ChannelName}",
            created.Id, created.TaskName, created.ChannelName);
        if (created.Status == RecordingStatus.Failed)
        {
            _errorLog.RecordTaskChange(null, created);
            _logger.LogWarning("回看录制任务创建失败，任务ID: {TaskId}, 原因: {ErrorMessage}", created.Id, created.ErrorMessage);
        }

        await _notifier.NotifyTaskUpdateAsync(
            ToDto(created), created.Status == RecordingStatus.Failed ? CancellationToken.None : cancellationToken);
    }

    private static bool IsUnsupportedLookback(RecordingTask task) =>
        task.IsLookback && (LiveSourceClassifier.IsDirectLive(task.Url) || LiveSourceClassifier.IsHttpLive(task.Url));

    private static RecordingTask FailUnsupportedLookback(RecordingTask task, DateTimeOffset now) => task with
    {
        Status = RecordingStatus.Failed,
        ErrorMessage = "该频道不支持回看录制",
        FinishedAt = now
    };

    private bool CanRetry(RecordingTask task) =>
        (task.Status is RecordingStatus.Failed or RecordingStatus.Stopped) && !IsActive(task.Id);

    public async Task<RecordingTask?> SkipTimerTaskAsync(long id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecordingTask? skipped;
        lock (_taskTransitionLock)
        {
            skipped = _taskStore.TryUpdate(id, current =>
            {
                if (current.IsSkipped)
                {
                    return current;
                }
                if (!current.TimerId.HasValue || current.Status != RecordingStatus.Pending)
                {
                    throw new InvalidOperationException("只能跳过尚未开始的定时任务");
                }

                return current with { Status = RecordingStatus.Stopped, IsSkipped = true, FinishedAt = DateTimeOffset.UtcNow };
            });
        }

        if (skipped is not null)
        {
            _logger.LogInformation("已跳过本次定时录制，规则 {TimerId}，任务 {TaskId}", skipped.TimerId, id);
            await _notifier.NotifyTaskUpdateAsync(ToDto(skipped), CancellationToken.None);
        }
        return skipped;
    }

    public bool DeleteTask(long id)
    {
        lock (_taskTransitionLock)
        {
            if (_activeSessions.ContainsKey(id))
            {
                return false;
            }

            return _taskStore.Remove(id);
        }
    }

    /// <summary>
    /// 删除定时规则预生成的未开始任务（规则更新/删除后由 RecordingTimerService 调用）。
    /// </summary>
    public int RemovePendingTasksByTimer(long timerId)
    {
        var removed = RemovePendingByRule(t => t.TimerId == timerId);

        if (removed > 0)
        {
            _logger.LogInformation("已清理定时规则 {TimerId} 预生成的 {Count} 个待录任务", timerId, removed);
        }
        return removed;
    }

    private int RemovePendingByRule(Func<RecordingTask, bool> matches)
    {
        lock (_taskTransitionLock)
        {
            var removed = 0;
            foreach (var task in _taskStore.GetActive().Tasks.Where(matches))
            {
                if (task.Status == RecordingStatus.Pending && _taskStore.Remove(task.Id))
                {
                    removed++;
                }
                else if (_activeSessions.TryGetValue(task.Id, out var session))
                {
                    // 规则删除或重建不打断当前录制，但失败后不能再按旧规则生成任务。
                    session.SuppressAutoRetry = true;
                }
            }
            return removed;
        }
    }

    public async Task<bool> StopTaskAsync(long id, CancellationToken cancellationToken)
    {
        _logger.LogInformation("尝试停止录制任务，任务ID: {TaskId}", id);

        RecordingSession? session = null;
        lock (_taskTransitionLock)
        {
            if (!_activeSessions.TryGetValue(id, out session) || !session.RequestManualStop())
            {
                session = null;
            }
        }

        if (session is not null)
        {
            await session.Completion;
            _logger.LogInformation("录制任务停止成功，任务ID: {TaskId}", id);
            return true;
        }

        _logger.LogWarning("停止录制任务失败：任务未在运行中，任务ID: {TaskId}", id);
        return false;
    }

    public async Task<RecordingTaskBulkResult> StopTasksAsync(
        IReadOnlyCollection<long> taskIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var distinctIds = taskIds.Where(id => id > 0).Distinct().ToArray();
        var sessions = new List<(long Id, RecordingSession Session)>();

        lock (_taskTransitionLock)
        {
            foreach (var id in distinctIds)
            {
                if (_activeSessions.TryGetValue(id, out var session) && session.RequestManualStop())
                {
                    sessions.Add((id, session));
                }
            }
        }

        if (sessions.Count > 0)
        {
            await Task.WhenAll(sessions.Select(item => item.Session.Completion));
        }

        var succeededIds = sessions.Select(item => item.Id).ToArray();
        var succeededSet = succeededIds.ToHashSet();
        var failedIds = distinctIds.Where(id => !succeededSet.Contains(id)).ToArray();
        _logger.LogInformation(
            "批量停止任务完成：成功 {Succeeded}，失败 {Failed}",
            succeededIds.Length,
            failedIds.Length);

        return new RecordingTaskBulkResult
        {
            Succeeded = succeededIds.Length,
            Failed = failedIds.Length,
            SucceededIds = succeededIds,
            FailedIds = failedIds
        };
    }

    public RecordingTaskBulkResult DeleteTasks(IReadOnlyCollection<long> taskIds)
    {
        var distinctIds = taskIds.Where(id => id > 0).Distinct().ToArray();
        var succeededIds = new List<long>();
        var failedIds = new List<long>();
        foreach (var id in distinctIds)
        {
            if (DeleteTask(id))
            {
                succeededIds.Add(id);
            }
            else
            {
                failedIds.Add(id);
            }
        }

        _logger.LogInformation(
            "批量删除任务记录完成：成功 {Succeeded}，失败 {Failed}",
            succeededIds.Count,
            failedIds.Count);

        return new RecordingTaskBulkResult
        {
            Succeeded = succeededIds.Count,
            Failed = failedIds.Count,
            SucceededIds = succeededIds.ToArray(),
            FailedIds = failedIds.ToArray()
        };
    }

    public async Task<RecordingTask?> UpdateTaskEndTimeAsync(
        long id,
        DateTimeOffset endTime,
        CancellationToken cancellationToken,
        bool pendingOnly = false,
        DateTimeOffset? expectedStartTime = null,
        DateTimeOffset? expectedEndTime = null)
    {
        if (pendingOnly && (expectedStartTime.HasValue || expectedEndTime.HasValue))
        {
            return await UpdateTaskTimeAsync(id, new RecordingTaskTimeUpdateRequest
            {
                EndTime = endTime,
                ExpectedStartTime = expectedStartTime,
                ExpectedEndTime = expectedEndTime
            }, cancellationToken);
        }

        (RecordingTask? Task, RecordingSession? Session) update;
        lock (_taskTransitionLock)
        {
            update = ChangeTaskEndTime(id, _ => endTime, false, pendingOnly: pendingOnly,
                expectedStartTime: expectedStartTime, expectedEndTime: expectedEndTime);
        }
        return update.Task is null ? null : await PublishTaskEditAsync(update.Task, update.Session, cancellationToken);
    }

    public Task<RecordingTask?> UpdateTaskTimeAsync(
        long id,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken,
        string? displayName = null) => UpdateTaskTimeAsync(id, new RecordingTaskTimeUpdateRequest
        {
            StartTime = startTime,
            EndTime = endTime,
            DisplayName = displayName
        }, cancellationToken);

    /// <summary>手动编辑待录制任务；只有实际调整时间才停止跟随 EPG。</summary>
    public Task<RecordingTask?> UpdateTaskTimeAsync(
        long id,
        RecordingTaskTimeUpdateRequest request,
        CancellationToken cancellationToken) => UpdatePendingTaskAsync(id, request, fromAutoRec: false, cancellationToken);

    /// <summary>EPG 同步更新尚未开始且未被手动调整的自动任务时间。</summary>
    internal Task<RecordingTask?> UpdateAutoRecTaskTimeAsync(
        long id,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        CancellationToken cancellationToken) => UpdatePendingTaskAsync(id, new RecordingTaskTimeUpdateRequest
        {
            StartTime = startTime,
            EndTime = endTime
        }, fromAutoRec: true, cancellationToken);

    /// <summary>EPG 同步更新尚未被手动调整的录制中任务的结束时间。</summary>
    internal async Task<RecordingTask?> UpdateAutoRecTaskEndTimeAsync(
        long id,
        DateTimeOffset endTime,
        CancellationToken cancellationToken)
    {
        (RecordingTask? Task, RecordingSession? Session) update;
        lock (_taskTransitionLock)
        {
            update = ChangeTaskEndTime(id, _ => endTime, false, fromAutoRec: true);
        }
        return update.Task is null ? null : await PublishTaskEditAsync(update.Task, update.Session, cancellationToken);
    }

    public async Task<RecordingTask?> ClearAutoRecOverrideAsync(long id, CancellationToken cancellationToken)
    {
        RecordingTask? updated;
        lock (_taskTransitionLock)
        {
            updated = _taskStore.TryUpdate(id, current =>
                current.AutoRecRuleId.HasValue && current.Status == RecordingStatus.Pending
                    ? current with { AutoRecOverride = false }
                    : null);
        }

        if (updated is null)
        {
            return null;
        }

        await _notifier.NotifyTaskUpdateAsync(ToDto(updated), cancellationToken);
        return updated;
    }

    private static bool IsPendingRtspLive(RecordingTask task, DateTimeOffset now) =>
        task.AutoRetryAttempt > 0
            ? task.IsLive
            : task.PreferRtspLiveRecording == true && !task.IsLookback && task.StartTime >= now;

    private RecordingTask RebuildPendingRtspTask(RecordingTask task, DateTimeOffset now)
    {
        var source = task.RtspSourceUrl!;
        var isLive = IsPendingRtspLive(task, now);
        var name = string.IsNullOrWhiteSpace(task.DisplayName) ? (isLive ? "Live" : "Playback") : task.DisplayName;
        var updated = task with
        {
            IsLive = isLive,
            Url = source,
            TaskName = BuildTaskName(name, task.ChannelName, isLive, task.StartTime, task.EndTime, _configurationService.GetTimeZone())
        };
        return isLive ? updated : updated with
        {
            Url = RecordingUrlBuilder.Build(updated, _configurationService.GetPlaybackTimeZone(source),
                task.AllowRtspPlaybackExtension != false)
        };
    }

    private async Task<RecordingTask?> UpdatePendingTaskAsync(
        long id,
        RecordingTaskTimeUpdateRequest request,
        bool fromAutoRec,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecordingTask? updated;
        lock (_taskTransitionLock)
        {
            updated = _taskStore.TryUpdate(id, current => ChangePendingTask(current, request, fromAutoRec));
        }
        return updated is null ? null : await PublishTaskEditAsync(updated, null, cancellationToken);
    }

    private RecordingTask? ChangePendingTask(RecordingTask current, RecordingTaskTimeUpdateRequest request, bool fromAutoRec)
    {
        if (fromAutoRec && (!current.AutoRecRuleId.HasValue || current.AutoRecOverride))
        {
            return null;
        }

        if (current.Status != RecordingStatus.Pending)
        {
            throw new RecordingTaskStateConflictException("任务状态已变化，无法保存本次编辑，请刷新后重试");
        }

        EnsureExpectedWindow(current, request.ExpectedStartTime, request.ExpectedEndTime);
        if (request is { StartTime: null, EndTime: null, DisplayName: null })
        {
            throw new InvalidOperationException("请提供要修改的任务名称或时间");
        }

        var startTime = request.StartTime ?? current.StartTime;
        var endTime = request.EndTime ?? current.EndTime;
        var now = DateTimeOffset.UtcNow;
        if (current.IsLive && (current.EndTime <= now || endTime <= now))
        {
            throw new RecordingTaskStateConflictException("直播任务的结束时间必须晚于当前时间，请刷新后重试");
        }

        var displayName = request.DisplayName?.Trim();
        if (displayName is { Length: 0 })
        {
            throw new InvalidOperationException("任务名称不能为空");
        }

        if (startTime == current.StartTime && endTime == current.EndTime)
        {
            // 仅改名使用任务已有的时间和频道快照，不重新判重或生成回放地址。
            return displayName is null || displayName == current.DisplayName ? current : current with
            {
                DisplayName = displayName,
                TaskName = BuildTaskName(displayName, current.ChannelName, current.IsLive, current.StartTime, current.EndTime,
                    _configurationService.GetTimeZone())
            };
        }

        if (endTime <= startTime)
        {
            throw new InvalidOperationException("结束时间必须大于开始时间");
        }

        if (_taskStore.GetAll().Any(task =>
                task.Id != current.Id &&
                !task.IsSkipped &&
                task.ChannelId == current.ChannelId &&
                task.StartTime == startTime &&
                task.EndTime == endTime))
        {
            throw new InvalidOperationException("已存在相同参数的录制任务");
        }

        var baseName = displayName ??
            (string.IsNullOrWhiteSpace(current.DisplayName) ? (current.IsLive ? "Live" : "Playback") : current.DisplayName);
        var next = current with
        {
            StartTime = startTime,
            EndTime = endTime,
            DisplayName = baseName,
            TaskName = BuildTaskName(baseName, current.ChannelName, current.IsLive, startTime, endTime, _configurationService.GetTimeZone()),
            AutoRecOverride = current.AutoRecOverride || (!fromAutoRec && current.AutoRecRuleId.HasValue)
        };
        if (current.RtspSourceUrl is not null)
        {
            return RebuildPendingRtspTask(next, now);
        }
        if (current.IsLive)
        {
            return next;
        }

        var playbackTimeZone = _configurationService.GetPlaybackTimeZone(current.Url);
        return next with
        {
            Url = current.IsHls
                ? HlsUrlBuilder.Build(next, playbackTimeZone)
                : RecordingUrlBuilder.Rebuild(next, playbackTimeZone, next.AllowRtspPlaybackExtension != false)
        };
    }

    private static void EnsureExpectedWindow(
        RecordingTask current,
        DateTimeOffset? expectedStartTime,
        DateTimeOffset? expectedEndTime)
    {
        if ((expectedStartTime is { } start && start != current.StartTime) ||
            (expectedEndTime is { } end && end != current.EndTime))
        {
            throw new RecordingTaskStateConflictException("任务时间已变化，无法保存本次编辑，请刷新后重试");
        }
    }

    /// <summary>删除规则下尚未开始、且未被用户手动调整的自动任务。</summary>
    public int RemovePendingAutoRecTasksByRule(long ruleId)
    {
        var removed = RemovePendingByRule(t => t.AutoRecRuleId == ruleId && !t.AutoRecOverride);

        if (removed > 0)
        {
            _logger.LogInformation("已清理自动录制规则 {RuleId} 预生成的 {Count} 个待录任务", ruleId, removed);
        }
        return removed;
    }

    public async Task<RecordingTaskBulkResult> ExtendLiveTasksAsync(IReadOnlyCollection<long> taskIds, int minutes, CancellationToken cancellationToken)
    {
        if (minutes is not (5 or 15 or 30))
        {
            throw new InvalidOperationException("请选择延长 5、15 或 30 分钟");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var updates = new List<(RecordingTask Task, RecordingSession? Session)>();
        var failed = new List<long>();
        // 在推送通知之前应用整批修改，避免其他任务在等待通知时达到旧的结束时间。
        lock (_taskTransitionLock)
        {
            foreach (var id in taskIds.Where(id => id > 0).Distinct())
            {
                try
                {
                    var (task, session) = ChangeTaskEndTime(id, task => task.EndTime.AddMinutes(minutes), true);
                    if (task is not null)
                    {
                        updates.Add((task, session));
                        continue;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                {
                    // 某条任务可能已结束，其他任务仍可延长。
                }
                failed.Add(id);
            }
        }

        await Task.WhenAll(updates.Select(update => PublishTaskEditAsync(update.Task, update.Session, CancellationToken.None)));
        return new RecordingTaskBulkResult
        {
            Succeeded = updates.Count,
            Failed = failed.Count,
            SucceededIds = updates.Select(update => update.Task.Id).ToArray(),
            FailedIds = failed.ToArray()
        };
    }

    public async Task<RecordingTaskBulkResult> UpdateTasksEndTimeAsync(
        IReadOnlyCollection<long> taskIds,
        DateTimeOffset endTime,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var updates = new List<(RecordingTask Task, RecordingSession? Session)>();
        var succeededIds = new List<long>();
        var failedIds = new List<long>();
        // 在推送通知之前应用整批修改，避免其他任务在等待通知时达到旧的结束时间。
        lock (_taskTransitionLock)
        {
            foreach (var id in taskIds.Where(id => id > 0).Distinct())
            {
                try
                {
                    var (task, session) = ChangeTaskEndTime(id, _ => endTime, recordingOnly: false);
                    if (task is not null)
                    {
                        updates.Add((task, session));
                        succeededIds.Add(id);
                        continue;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentOutOfRangeException)
                {
                    // 某条任务可能已结束、已开始或不允许延长，其他任务仍可修改。
                }
                failedIds.Add(id);
            }
        }

        await Task.WhenAll(updates.Select(update => PublishTaskEditAsync(update.Task, update.Session, CancellationToken.None)));
        return new RecordingTaskBulkResult
        {
            Succeeded = succeededIds.Count,
            Failed = failedIds.Count,
            SucceededIds = succeededIds.ToArray(),
            FailedIds = failedIds.ToArray()
        };
    }

    // 调用方持有 _taskTransitionLock。
    private (RecordingTask? Task, RecordingSession? Session) ChangeTaskEndTime(
        long id,
        Func<RecordingTask, DateTimeOffset> getEndTime,
        bool recordingOnly,
        bool fromAutoRec = false,
        bool pendingOnly = false,
        DateTimeOffset? expectedStartTime = null,
        DateTimeOffset? expectedEndTime = null)
    {
        _activeSessions.TryGetValue(id, out var session);
        var hasExpectedWindow = expectedStartTime.HasValue || expectedEndTime.HasValue;
        var updated = _taskStore.TryUpdate(id, current =>
        {
            if (fromAutoRec &&
                (!current.AutoRecRuleId.HasValue || current.AutoRecOverride || current.Status != RecordingStatus.Recording))
            {
                return null;
            }

            EnsureExpectedWindow(current, expectedStartTime, expectedEndTime);
            if (session is not null && (session.ScheduledStopRequested || session.ManualStopRequested))
            {
                const string message = "任务正在停止，无法修改结束时间";
                throw hasExpectedWindow ? new RecordingTaskStateConflictException(message) : new InvalidOperationException(message);
            }

            if (pendingOnly && current.Status != RecordingStatus.Pending)
            {
                throw new RecordingTaskStateConflictException("任务状态已变化，无法保存本次编辑，请刷新后重试");
            }

            if (recordingOnly && (session is null || current.Status != RecordingStatus.Recording))
            {
                throw new InvalidOperationException("仅正在录制的直播任务支持批量延长");
            }

            if (current.Status is not (RecordingStatus.Pending or RecordingStatus.Recording))
            {
                const string message = "仅等待中或录制中的任务可修改结束时间";
                throw hasExpectedWindow ? new RecordingTaskStateConflictException(message) : new InvalidOperationException(message);
            }

            var endTime = getEndTime(current);
            if (endTime <= current.StartTime)
            {
                throw new InvalidOperationException("结束时间必须大于开始时间");
            }

            if (current.IsLive && endTime <= DateTimeOffset.UtcNow)
            {
                throw new InvalidOperationException("结束时间必须晚于当前时间");
            }

            if (current.IsHls && !current.IsLive && current.Status == RecordingStatus.Recording)
            {
                throw new InvalidOperationException("HLS 回放任务开始后无法修改结束时间");
            }

            if (!current.IsLive && !current.IsHls && current.Status == RecordingStatus.Recording &&
                endTime > current.EndTime && CanExtendRtspPlayback(current) == false)
            {
                throw new InvalidOperationException("该 RTSP 回放任务未允许延长或使用固定结束时间，录制中只能缩短");
            }

            var next = current with
            {
                EndTime = endTime,
                AutoRecOverride = current.AutoRecOverride || (!fromAutoRec && current.AutoRecRuleId.HasValue)
            };
            if (current.Status == RecordingStatus.Pending && current.RtspSourceUrl is not null)
            {
                return RebuildPendingRtspTask(next, DateTimeOffset.UtcNow);
            }
            // 回放任务在待录制阶段重建 URL；HLS 回放使用 starttime/endtime，RTSP 回放使用 playseek/starttime。
            if (!current.IsLive && current.Status == RecordingStatus.Pending)
            {
                var playbackTimeZone = _configurationService.GetPlaybackTimeZone(current.Url);
                return next with
                {
                    Url = current.IsHls
                        ? HlsUrlBuilder.Build(next, playbackTimeZone)
                        : RecordingUrlBuilder.Rebuild(next, playbackTimeZone, next.AllowRtspPlaybackExtension != false)
                };
            }

            return next;
        });

        if (updated is not null)
        {
            session?.UpdateEndTime(updated.EndTime);
        }
        return (updated, session);
    }

    private async Task<RecordingTask> PublishTaskEditAsync(RecordingTask updated, RecordingSession? session, CancellationToken cancellationToken)
    {
        var current = _taskStore.GetById(updated.Id) ?? updated;
        var result = session is null || current.Status != RecordingStatus.Recording
            ? current
            : current with
            {
                BytesWritten = session.BytesWritten,
                PcrElapsedSeconds = session.GetPcrElapsedSeconds()
            };
        var dto = ToDto(result) with
        {
            CurrentBitrateKbps = session?.GetCurrentBitrateKbps()
        };
        await _notifier.NotifyTaskUpdateAsync(dto, cancellationToken);
        _logger.LogInformation("录制任务已更新，任务ID: {TaskId}, 名称: {TaskName}, 时间: {StartTime} ~ {EndTime}",
            updated.Id, updated.TaskName, updated.StartTime, updated.EndTime);
        return result;
    }

    public async Task FailMissedTaskAsync(RecordingTask task, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        RecordingTask? previousTask = null;
        var failed = _taskStore.TryUpdate(task.Id, current =>
        {
            if (current.Status != RecordingStatus.Pending || current.EndTime > now)
            {
                return null;
            }

            previousTask = current;
            return IsUnsupportedLookback(current)
                ? FailUnsupportedLookback(current, now)
                : current with
                {
                    Status = RecordingStatus.Failed,
                    ErrorMessage = "已超过计划结束时间，未启动",
                    FinishedAt = now
                };
        });

        if (failed is null)
        {
            return;
        }

        _errorLog.RecordTaskChange(previousTask, failed);
        _logger.LogWarning("直播任务已错过结束时间，标记失败，任务ID: {TaskId}", task.Id);
        await _notifier.NotifyTaskUpdateAsync(ToDto(failed), cancellationToken);
    }

    public void StopSessionsDue(DateTimeOffset now)
    {
        lock (_taskTransitionLock)
        {
            foreach (var session in _activeSessions.Values)
            {
                if (session.IsDue(now))
                {
                    session.RequestScheduledStop();
                }
            }
        }
    }

    public async Task ReconcileInterruptedTasksAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var interruptedTasks = _taskStore.GetAll()
            .Where(task => task.Status == RecordingStatus.Recording)
            .ToList();

        foreach (var task in interruptedTasks)
        {
            if (_activeSessions.ContainsKey(task.Id))
            {
                continue;
            }

            RecordingTask? previousTask = null;
            var failed = _taskStore.TryUpdate(task.Id, current =>
            {
                previousTask = current;
                return current.Status == RecordingStatus.Recording
                    ? current with
                    {
                        Status = RecordingStatus.Failed,
                        ErrorMessage = "服务重启中断",
                        FinishedAt = now
                    }
                    : null;
            });

            if (failed is null)
            {
                continue;
            }

            _errorLog.RecordTaskChange(previousTask, failed);
            _logger.LogWarning("录制任务因服务重启中断，任务ID: {TaskId}", failed.Id);
            await _notifier.NotifyTaskUpdateAsync(ToDto(failed), cancellationToken);
        }
    }

    private static bool NeedsRtspFallback(RecordingTask task, DateTimeOffset now) =>
        task is { Status: RecordingStatus.Pending, IsLive: true, RtspSourceUrl: not null, AutoRetryAttempt: 0 } &&
        now > task.StartTime.AddSeconds(1);

    internal async Task<RecordingTask?> PreparePendingRtspTaskAsync(long id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        RecordingTask? current;
        RecordingTask? updated = null;
        lock (_taskTransitionLock)
        {
            current = _taskStore.GetById(id);
            if (current is not null && NeedsRtspFallback(current, now))
            {
                updated = _taskStore.TryUpdate(id, task => task.Status == RecordingStatus.Pending && task.IsLive
                    ? RebuildPendingRtspTask(task, now)
                    : null);
                current = updated ?? _taskStore.GetById(id);
            }
        }
        if (updated is not null)
        {
            await _notifier.NotifyTaskUpdateAsync(ToDto(updated), cancellationToken);
        }
        return current;
    }

    public async Task<bool> TryStartTaskAsync(RecordingTask task, CancellationToken cancellationToken, AppConfig? config = null)
    {
        var prepared = await PreparePendingRtspTaskAsync(task.Id, DateTimeOffset.UtcNow, cancellationToken);
        if (prepared is null || (task.IsLive && !prepared.IsLive && GetTimeWaitReason(prepared, DateTimeOffset.UtcNow) is not null))
        {
            return false;
        }
        config ??= _configurationService.GetAppConfig();
        RecordingTask? started = null;
        RecordingTask? startFailure = null;
        RecordingTask? previousForStartFailure = null;
        RecordingSession? session = null;
        string? outputPath = null;
        LiveRecordingSourceKey? sourceKey = null;
        var timeZone = _configurationService.GetTimeZone();
        var sessionCompletion = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

        lock (_taskTransitionLock)
        {
            if (_shutdownCompletion is not null)
            {
                return false;
            }

            var currentTask = _taskStore.GetById(task.Id);
            if (currentTask is null || currentTask.Status != RecordingStatus.Pending)
            {
                _logger.LogWarning("录制任务启动失败：任务不存在或已不在等待状态，任务ID: {TaskId}", task.Id);
                return false;
            }

            // 暂不启动已改期的任务，由下一轮调度按新窗口判断是否到点。
            if (currentTask.StartTime != task.StartTime || currentTask.EndTime != task.EndTime)
            {
                return false;
            }

            if (_activeSessions.ContainsKey(task.Id))
            {
                _logger.LogWarning("录制任务启动失败：任务已在运行中，任务ID: {TaskId}", task.Id);
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (currentTask.AutoRetryAttempt > 0 &&
                (GetTimeWaitReason(currentTask, now) is not null || (currentTask.IsLive && currentTask.EndTime <= now) ||
                 (currentTask.RetryOfTaskId is { } parentId && IsActive(parentId))))
            {
                return false;
            }

            DateTimeOffset startedAt = default;
            string? taskName = null;
            var unsupported = IsUnsupportedLookback(currentTask);
            sourceKey = LiveRecordingSourceKey.FromTask(currentTask);
            if (!unsupported && GetRecordingCapacity(config).GetWaitReason(sourceKey) is not null)
            {
                return false;
            }
            var sourceChanged = currentTask.AutoRetryAttempt > 0 && !HasOriginalSource(currentTask);
            if (!unsupported && !sourceChanged)
            {
                startedAt = DateTimeOffset.UtcNow;
                // 直播任务可能在预约时间之后才真正启动，文件名按实际启动时间生成。
                taskName = currentTask.TaskName;
                // 仅对正常创建流程生成的自动命名直播任务重命名；历史任务保留原名。
                if (currentTask.IsLive &&
                    !string.IsNullOrWhiteSpace(currentTask.DisplayName) &&
                    !string.IsNullOrWhiteSpace(currentTask.ChannelName))
                {
                    var autoNamePrefix = $"{currentTask.DisplayName}_{currentTask.ChannelName}_";
                    var autoNameSuffix = currentTask.TaskName.Length > autoNamePrefix.Length
                        ? currentTask.TaskName[autoNamePrefix.Length..]
                        : string.Empty;
                    if (currentTask.TaskName.StartsWith(autoNamePrefix, StringComparison.Ordinal) &&
                        autoNameSuffix.Length == 14 &&
                        autoNameSuffix.All(char.IsAsciiDigit))
                    {
                        var actualStartLocal = TimeZoneInfo.ConvertTime(startedAt, timeZone);
                        taskName = $"{autoNamePrefix}{actualStartLocal:yyyyMMddHHmmss}";
                    }
                }

                // 文件系统可能很慢；只持有任务转换锁，不占用任务存储的状态锁。
                outputPath = GetAvailableOutputPath(ResolveRecordPath(config.RecordPath), taskName);
            }

            var updated = _taskStore.TryUpdate(task.Id, current =>
            {
                if (current.Status != RecordingStatus.Pending)
                {
                    return null;
                }
                if (unsupported || sourceChanged)
                {
                    previousForStartFailure = current;
                    return unsupported ? FailUnsupportedLookback(current, now) : current with
                    {
                        Status = RecordingStatus.Failed,
                        ErrorMessage = "录制源已变化或无法核实，自动重试已终止",
                        FinishedAt = now
                    };
                }
                // 探测路径期间若任务发生变化，丢弃旧快照并等待下次调度。
                if (!ReferenceEquals(current, currentTask) || taskName is null || outputPath is null)
                {
                    return null;
                }

                return current with
                {
                    TaskName = taskName,
                    Status = RecordingStatus.Recording,
                    StartedAt = startedAt,
                    FilePath = outputPath
                };
            });

            if (updated is null)
            {
                return false;
            }

            if (updated.Status == RecordingStatus.Failed)
            {
                startFailure = updated;
            }
            else
            {
                started = updated;
                var sessionStopAtWallClock = ShouldStopAtWallClock(started, DateTimeOffset.UtcNow);
                var sessionStopByPlaybackDuration = !started.IsLive && !started.IsHls &&
                    !sessionStopAtWallClock;
                session = new RecordingSession(
                    started.Id, outputPath!, started.IsLive, sessionStopAtWallClock, sessionStopByPlaybackDuration,
                    started.StartTime, started.StartedAt ?? DateTimeOffset.UtcNow, started.EndTime, sourceKey);
                session.Completion = sessionCompletion.Task;
                if (!_activeSessions.TryAdd(started.Id, session))
                {
                    RecordingTask? previousTask = null;
                    var conflict = _taskStore.TryUpdate(started.Id, current =>
                    {
                        previousTask = current;
                        return current with
                        {
                            Status = RecordingStatus.Failed,
                            ErrorMessage = "任务已在运行中",
                            FinishedAt = DateTimeOffset.UtcNow
                        };
                    });
                    if (conflict is not null)
                    {
                        _errorLog.RecordTaskChange(previousTask, conflict);
                    }
                    _logger.LogWarning("录制任务启动失败：任务已在运行中，任务ID: {TaskId}", task.Id);
                    return false;
                }
            }
        }

        if (startFailure is not null)
        {
            _errorLog.RecordTaskChange(previousForStartFailure, startFailure);
            _logger.LogWarning("录制任务启动失败，任务ID: {TaskId}, 原因: {ErrorMessage}",
                startFailure.Id, startFailure.ErrorMessage);
            try
            {
                await _notifier.NotifyTaskUpdateAsync(ToDto(startFailure), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "发送录制任务失败通知失败，任务ID: {TaskId}", startFailure.Id);
            }
            return false;
        }

        if (started is null || session is null || outputPath is null)
        {
            return false;
        }

        _logger.LogInformation("录制任务输出路径: {OutputPath}", outputPath);
        // 回放 URL 已在创建任务时构造；直播任务直接使用原始地址。
        try
        {
            await _notifier.NotifyTaskUpdateAsync(ToDto(started), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送录制任务启动通知失败，任务ID: {TaskId}", started.Id);
        }

        // 直播及未过期的开放式回放按墙钟结束；迟启动的开放式 RTSP 回放按播放时长结束。
        var duration = session.StopAtWallClock || session.StopByPlaybackDuration || session.EndTime <= started.StartTime
            ? (TimeSpan?)null
            : session.EndTime - started.StartTime;

        _ = Task.Run(async () =>
        {
            var lastUpdate = DateTimeOffset.UtcNow;
            var lastBytes = 0L;
            double? lastReportedRate = null;
            var recordingLog = RecordingLogWriter.Create(outputPath, config.WriteRecordingLog, timeZone);
            try
            {
                recordingLog?.WriteStart(
                    started,
                    outputPath,
                    LiveSourceClassifier.GetTransportDescription(started.Url, config.RecordingTransport),
                    started.StartedAt ?? DateTimeOffset.Now);
                var result = await _recordingService.RecordAsync(started, outputPath, duration, config.RecordingTransport, (progress) =>
                {
                    session.BytesWritten = progress.BytesWritten;
                    session.UpdateBitrate(progress);
                    session.UpdatePcrElapsedSeconds(progress.PcrElapsedSeconds); // 更新PCR时长
                    if (session.StopByPlaybackDuration && progress.PcrElapsedSeconds.HasValue)
                    {
                        lock (_taskTransitionLock)
                        {
                            if (_activeSessions.TryGetValue(started.Id, out var active) &&
                                ReferenceEquals(active, session) && !session.ManualStopRequested &&
                                session.IsDue(DateTimeOffset.UtcNow))
                            {
                                session.RequestScheduledStop();
                            }
                        }
                    }
                    recordingLog?.WriteProgress(progress);

                    // 分片尾部可能刚上报过相同的字节数，完整周期的速率仍需推送。
                    var rateChanged = progress.CurrentBitrateKbps is > 0 && progress.CurrentBitrateKbps != lastReportedRate;
                    if (rateChanged || (DateTimeOffset.UtcNow - lastUpdate > TimeSpan.FromSeconds(1) && progress.BytesWritten != lastBytes))
                    {
                        lastReportedRate = progress.CurrentBitrateKbps;
                        lastUpdate = DateTimeOffset.UtcNow;
                        lastBytes = progress.BytesWritten;
                        var currentBitrate = session.GetCurrentBitrateKbps();
                        var pcrElapsed = session.GetPcrElapsedSeconds();
                        var update = _taskStore.UpdateProgress(started.Id, progress.BytesWritten, progress.TsCheck, out var previousTask);

                        if (update is not null)
                        {
                            _errorLog.RecordTaskChange(previousTask, update);
                            _ = _notifier.NotifyTaskUpdateAsync(
                                ToDto(update) with { CurrentBitrateKbps = currentBitrate, PcrElapsedSeconds = pcrElapsed },
                                CancellationToken.None);
                        }
                    }
                }, session.Cancellation.Token);

                var finishedAt = DateTimeOffset.UtcNow;
                var finalPcrElapsedSeconds = result.PcrElapsedSeconds ?? session.GetPcrElapsedSeconds();
                var fileBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : 0L;
                var finalBytesWritten = Math.Max(result.BytesWritten, fileBytes);
                var currentBitrate = session.GetCurrentBitrateKbps();
                RecordingTask previousForFinal;
                RecordingTask completed;
                RecordingTask? retry;
                RecordingStatus finalStatus;
                string? finalErrorMessage;

                // 与修改结束时间共用锁：先更新时使用新时长，先完成时拒绝后续更新。
                lock (_taskTransitionLock)
                {
                    var finishedOnSchedule = session.ScheduledStopRequested && result.ErrorMessage is null && result.BytesWritten > 0;
                    finalStatus = result.ErrorMessage is not null
                        ? RecordingStatus.Failed
                        : session.ManualStopRequested
                            ? RecordingStatus.Stopped
                            : result.Success || finishedOnSchedule
                                ? RecordingStatus.Completed
                                : RecordingStatus.Failed;
                    finalErrorMessage = result.ErrorMessage;
                    if (finalStatus == RecordingStatus.Failed && session.ScheduledStopRequested && finalErrorMessage is null)
                    {
                        finalErrorMessage = "到达计划结束时间，未录到数据";
                    }

                    if (_taskStore.GetById(started.Id) is not { Status: RecordingStatus.Recording } current)
                    {
                        return;
                    }
                    previousForFinal = current;
                    var retryable = result.RetryableSourceFailure;
                    // RTSP 播放和回放允许自然 EOF；直播录制只有到达计划结束时间才算完成。
                    if (finalStatus == RecordingStatus.Completed && current.IsLive && LiveSourceClassifier.IsRtsp(current.Url) &&
                        !session.ScheduledStopRequested && finishedAt < current.EndTime)
                    {
                        finalStatus = RecordingStatus.Failed;
                        retryable = true;
                        finalErrorMessage = "RTSP 直播源提前断流，未到计划结束时间";
                    }
                    if (finalStatus == RecordingStatus.Completed && !current.IsLive && !current.IsHls)
                    {
                        var plannedDurationSeconds = (current.EndTime - current.StartTime).TotalSeconds;
                        var actualPcrSeconds = finalPcrElapsedSeconds ?? 0;
                        // 实际 PCR 比当前目标少超过一分钟时判定失败。
                        if (plannedDurationSeconds > 60 && actualPcrSeconds < plannedDurationSeconds - 60)
                        {
                            finalStatus = RecordingStatus.Failed;
                            finalErrorMessage = $"录制时长不足：预估 {plannedDurationSeconds:F1}s，实际 PCR {actualPcrSeconds:F1}s (差距 > 60s)";
                        }
                    }

                    completed = current with
                    {
                        Status = finalStatus,
                        BytesWritten = finalBytesWritten,
                        ErrorMessage = finalErrorMessage ?? (finalStatus == RecordingStatus.Failed ? "录制异常停止" : null),
                        FinishedAt = finishedAt,
                        PcrElapsedSeconds = finalPcrElapsedSeconds,
                        TsCheck = result.TsCheck ?? current.TsCheck
                    };
                    var plannedRetry = finalStatus == RecordingStatus.Failed && retryable
                        ? PlanAutoRetry(completed, session, finishedAt)
                        : null;
                    retry = _taskStore.FinishRecording(completed, plannedRetry);
                }

                _logger.LogInformation("录制任务完成，任务ID: {TaskId}, 状态: {Status}, 写入字节数: {BytesWritten}",
                    started.Id, finalStatus, finalBytesWritten);

                if (finalStatus == RecordingStatus.Failed)
                {
                    _logger.LogError("录制任务 {TaskId} 失败。频道: {ChannelName}, URL: {Url}, 输出路径: {OutputPath}, 具体原因: {ErrorMessage}",
                        started.Id, started.ChannelName, started.Url, outputPath, finalErrorMessage ?? "未知错误");
                }

                recordingLog?.WriteFinal(
                    finalStatus,
                    finalBytesWritten,
                    finalPcrElapsedSeconds,
                    finalErrorMessage,
                    completed.TsCheck);

                _errorLog.RecordTaskChange(previousForFinal, completed);
                await NotifyFinalTaskAsync(ToDto(completed) with { CurrentBitrateKbps = currentBitrate });
                if (retry is not null)
                {
                    _logger.LogInformation("录制任务 {TaskId} 已安排第 {Attempt} 次自动重试，任务 {RetryId}，最早于 {RetryAt} 启动",
                        completed.Id, retry.AutoRetryAttempt, retry.Id, retry.RetryNotBefore);
                    if (_taskStore.GetById(retry.Id) is { Status: RecordingStatus.Pending } pending)
                    {
                        await NotifyFinalTaskAsync(ToDto(pending));
                    }
                }
            }
            catch (Exception ex)
            {
                recordingLog?.WriteError(ex);
                _logger.LogError(ex, "录制任务发生严重异常 {TaskId}。频道: {ChannelName}, URL: {Url}, 错误堆栈: {StackTrace}", 
                    started.Id, started.ChannelName, started.Url, ex.StackTrace);
                var currentBitrate = session.GetCurrentBitrateKbps();
                RecordingTask? previousForFailure = null;
                RecordingTask? failed;
                lock (_taskTransitionLock)
                {
                    failed = _taskStore.TryUpdate(started.Id, current =>
                    {
                        if (current.Status != RecordingStatus.Recording)
                        {
                            return null;
                        }
                        previousForFailure = current;
                        return current with
                        {
                            Status = RecordingStatus.Failed,
                            ErrorMessage = $"{ex.Message} (Stack: {ex.StackTrace?.Split('\n').FirstOrDefault()?.Trim()})",
                            FinishedAt = DateTimeOffset.UtcNow
                        };
                    });
                }

                var failedFileBytes = File.Exists(outputPath) ? new FileInfo(outputPath).Length : session.BytesWritten;
                recordingLog?.WriteFinal(RecordingStatus.Failed, failedFileBytes, null, ex.Message, failed?.TsCheck);

                if (failed is not null)
                {
                    _errorLog.RecordTaskChange(previousForFailure, failed);
                    await NotifyFinalTaskAsync(ToDto(failed) with { CurrentBitrateKbps = currentBitrate });
                }
            }
            finally
            {
                try
                {
                    recordingLog?.Dispose();
                }
                finally
                {
                    _activeSessions.TryRemove(started.Id, out _);
                    sessionCompletion.TrySetResult(null);
                }
            }
        }, CancellationToken.None);

        _logger.LogInformation("录制任务启动成功，任务ID: {TaskId}", started.Id);
        return true;
    }

    private async Task NotifyFinalTaskAsync(RecordingTaskDto task)
    {
        try
        {
            await _notifier.NotifyTaskUpdateAsync(task, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "发送录制任务收尾通知失败，任务ID: {TaskId}", task.Id);
        }
    }

    public bool IsActive(long id)
    {
        return _activeSessions.ContainsKey(id);
    }

    internal RecordingTaskRuntimeSnapshot GetTaskRuntime(DateTimeOffset now)
    {
        var config = _configurationService.GetAppConfig();
        lock (_taskTransitionLock)
        {
            var capacity = GetRecordingCapacity(config);
            return new RecordingTaskRuntimeSnapshot
            {
                ActiveSourceCount = capacity.SourceCount,
                SourceLimit = capacity.SourceLimit,
                ActiveWriterCount = capacity.WriterCount,
                WriterLimit = capacity.WriterLimit,
                PendingReasons = _taskStore.GetPending().ToDictionary(
                    task => task.Id,
                    task => GetTimeWaitReason(task, now) ?? capacity.GetWaitReason(LiveRecordingSourceKey.FromTask(task)) ?? "dispatch")
            };
        }
    }

    internal static string? GetTimeWaitReason(RecordingTask task, DateTimeOffset now)
    {
        if (task.RetryNotBefore > now)
        {
            return "retryBackoff";
        }
        if (now < task.StartTime)
        {
            return "scheduled";
        }

        return now < GetReadyTime(task) ? "catchup" : null;
    }

    // 近实时回放从节目开始后一分钟起录，给回放片段留出生成时间。
    private static DateTimeOffset GetReadyTime(RecordingTask task)
    {
        var ready = !task.IsLive && task.StartTime >= task.CreatedAt.AddMinutes(-1)
            ? task.StartTime.AddMinutes(1)
            : task.StartTime;
        return task.RetryNotBefore is { } retryAt && retryAt > ready ? retryAt : ready;
    }

    internal static bool? CanExtendRtspPlayback(RecordingTask task) =>
        !task.IsLive && !task.IsHls && LiveSourceClassifier.IsRtsp(task.Url)
            ? task.AllowRtspPlaybackExtension != false && RecordingUrlBuilder.IsOpenEnded(task.Url)
            : null;

    private static bool ShouldStopAtWallClock(RecordingTask task, DateTimeOffset now)
    {
        if (task.IsLive)
        {
            return true;
        }

        // HLS 回放如果窗口还没结束，仍按墙钟停止；历史窗口交给 ENDLIST 自然结束。
        if (task.IsHls)
        {
            return task.EndTime > now;
        }

        return RecordingUrlBuilder.IsOpenEnded(task.Url) && task.EndTime > now;
    }

    internal void SyncRtpWarmups(RecordingTask[] pending, DateTimeOffset now, AppConfig config)
    {
        if (_recordingService is not RecordingServiceRouter router) return;
        lock (_taskTransitionLock)
        {
            if (_shutdownCompletion is not null) return;
            var capacity = GetRecordingCapacity(config);
            var slots = Math.Min(capacity.SourceLimit - capacity.SourceCount, capacity.WriterLimit - capacity.WriterCount);
            var cutoff = now.AddSeconds(3);
            var upcoming = new Dictionary<LiveRecordingSourceKey, RecordingTask>();
            foreach (var task in pending)
            {
                if (upcoming.Count >= slots || task.StartTime > cutoff) break;
                if (task.StartTime <= now || task.AutoRetryAttempt > 0 || task.IsHls || _taskStore.GetById(task.Id) != task ||
                    LiveRecordingSourceKey.FromTask(task) is not { UdpSource.IsRtp: true } key ||
                    !UdpEndpointReceiver.IsMulticast(key.UdpSource.GroupAddress) || capacity.SharedSources.Contains(key))
                    continue;
                upcoming.TryAdd(key, task);
            }
            router.SharedSources.SyncWarmups(upcoming, capacity.SharedSources, config);
        }
    }

    private RecordingCapacity GetRecordingCapacity(AppConfig config)
    {
        var activeSessions = _activeSessions.Values;
        var sharedSources = new HashSet<LiveRecordingSourceKey>();
        var exclusiveSources = 0;
        foreach (var session in activeSessions)
        {
            if (session.SourceKey is { } activeSource)
            {
                sharedSources.Add(activeSource);
            }
            else
            {
                // 每个回放任务仍独立占用一个上游名额。
                exclusiveSources++;
            }
        }

        return new RecordingCapacity(activeSessions.Count, GetWriterLimit(config), config.MaxRecordingTasks, exclusiveSources, sharedSources);
    }

    internal static int GetWriterLimit(AppConfig config) =>
        config.MaxRecordingWriters > 0 ? config.MaxRecordingWriters : Math.Max(2, config.MaxRecordingTasks);

    private readonly record struct RecordingCapacity(
        int WriterCount, int WriterLimit, int SourceLimit, int ExclusiveSourceCount, HashSet<LiveRecordingSourceKey> SharedSources)
    {
        public int SourceCount => ExclusiveSourceCount + SharedSources.Count;

        public string? GetWaitReason(LiveRecordingSourceKey? source)
        {
            if (WriterCount >= WriterLimit)
            {
                return "writerLimit";
            }

            return SourceCount >= SourceLimit && (source is null || !SharedSources.Contains(source.Value))
                ? "sourceLimit"
                : null;
        }
    }

    internal RecordingFileDeleteResult DeleteRecordingFiles(string rootPath, IEnumerable<string>? fileNames, string? clientIp)
    {
        var fullRoot = Path.GetFullPath(rootPath);
        return RecordingFileDeletion.Delete(fileNames, fileName =>
        {
            // 逐个文件与任务启动互斥，避免沿用整批开始时的活动路径快照。
            lock (_taskTransitionLock)
            {
                return RecordingFileDeletion.TryDelete(fullRoot, fileName, GetActiveOutputPaths(), clientIp);
            }
        });
    }

    internal string? SetRecordingProtection(string rootPath, string fileName, bool isProtected)
    {
        lock (_taskTransitionLock)
        {
            return RecordingFileProtection.TrySet(rootPath, fileName, isProtected, GetActiveOutputPaths());
        }
    }

    internal Dictionary<string, RecordingTask> GetRecordingTasksByPath()
    {
        var snapshot = _taskStore.GetAll();
        var parents = IndexRetryParents(snapshot);
        var tasks = new Dictionary<string, RecordingTask>(StringComparer.Ordinal);
        foreach (var task in snapshot)
        {
            if (task.Status == RecordingStatus.Recording || string.IsNullOrEmpty(task.FilePath))
            {
                continue;
            }

            var key = RecordingPathKey(task.FilePath);
            if (task.Id > (tasks.GetValueOrDefault(key)?.Id ?? 0))
            {
                tasks[key] = task.RetryRootTaskId is null && task.RetryOfTaskId.HasValue
                    ? task with { RetryRootTaskId = GetRootId(task, parents) }
                    : task;
            }
        }
        return tasks;
    }

    internal static RecordingFileInfo GetRecordingFileInfo(FileInfo info, RecordingTask? task)
    {
        double? duration = null;
        var estimated = false;
        if (task is not null && info.Length == 0)
        {
            duration = 0;
        }
        else if (task?.PcrElapsedSeconds is > 0 and var pcr && double.IsFinite(pcr))
        {
            duration = pcr;
        }
        // 回放可能加速下载，不能用下载耗时或计划时段代替实际媒体时长。
        else if (task is { IsLive: true, IsLookback: false, StartedAt: { } start, FinishedAt: { } finish } && finish > start)
        {
            duration = (finish - start).TotalSeconds;
            estimated = true;
        }

        return new RecordingFileInfo
        {
            TaskId = task?.Id,
            RetryRootTaskId = task?.RetryRootTaskId ?? task?.RetryOfTaskId,
            AutoRetryAttempt = task?.AutoRetryAttempt ?? 0,
            RecordedDurationSeconds = duration,
            RecordedDurationEstimated = estimated,
            FileName = info.Name,
            FilePath = info.FullName,
            FileSizeBytes = info.Length,
            RecordedAt = info.LastWriteTimeUtc,
            IsProtected = RecordingFileProtection.IsProtected(info.FullName)
        };
    }

    internal static string RecordingPathKey(string path)
    {
        // 与旧版录像列表一致：只对 Windows 盘符和 UNC 路径统一分隔符、忽略大小写。
        var drivePath = path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '/' or '\\';
        return drivePath || path.StartsWith(@"\\", StringComparison.Ordinal)
            ? path.Replace('\\', '/').ToLowerInvariant()
            : path;
    }

    public IReadOnlySet<string> GetActiveOutputPaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var session in _activeSessions.Values)
        {
            if (!string.IsNullOrWhiteSpace(session.OutputPath))
            {
                paths.Add(Path.GetFullPath(session.OutputPath));
            }
        }

        return paths;
    }

    internal Task ShutdownAsync()
    {
        lock (_taskTransitionLock)
        {
            if (_shutdownCompletion is not null)
            {
                return _shutdownCompletion;
            }

            // 与启动共用锁，关闭后不再接收新会话。已在停止中的会话也必须等待收尾。
            var sessions = _activeSessions.Values;
            var warmups = _recordingService is RecordingServiceRouter router
                ? router.SharedSources.StopWarmupsAsync() : Task.CompletedTask;
            _shutdownCompletion = Task.WhenAll(sessions.Select(session => session.Completion).Append(warmups));
            foreach (var session in sessions)
            {
                if (!session.ScheduledStopRequested)
                {
                    session.RequestManualStop();
                }
            }
            return _shutdownCompletion;
        }
    }

    private string GetAvailableOutputPath(string directory, string taskName)
    {
        // 频道和任务名称可以包含 Windows 禁用的字符（如节目标题里的冒号）。
        const string invalidCharacters = "<>:\"/\\|?*";
        const int maxFileNameBytes = 255;
        const string logExtension = ".log";
        var name = new string(taskName.Select(c => char.IsControl(c) || invalidCharacters.Contains(c) ? '_' : c).ToArray());
        var hasExtension = name.EndsWith(".ts", StringComparison.OrdinalIgnoreCase);
        var extension = hasExtension ? name[^3..] : ".ts";
        var stem = hasExtension ? name[..^3] : name;
        // 历史任务仍按 FilePath 读取录像和日志，文件删除后也不能让重试任务复用该路径。
        var reservedPaths = new HashSet<string>(GetActiveOutputPaths(), StringComparer.OrdinalIgnoreCase);
        foreach (var task in _taskStore.GetAll())
        {
            if (!string.IsNullOrEmpty(task.FilePath))
            {
                reservedPaths.Add(task.FilePath);
            }
        }

        for (var collision = 1; ; collision++)
        {
            var suffix = collision == 1 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"_{collision}");
            // 同时给较长的 .log 扩展名和本次碰撞编号留出字节。
            var stemBudget = maxFileNameBytes - logExtension.Length - suffix.Length;
            var candidateStem = FitUtf8FileStem(stem, stemBudget);
            if (IsReservedFileStem(candidateStem))
            {
                candidateStem = "_" + FitUtf8FileStem(stem, stemBudget - 1);
            }

            var path = Path.Combine(directory, $"{candidateStem}{suffix}{extension}");
            if (!reservedPaths.Contains(path) && !Path.Exists(path) && !Path.Exists(Path.ChangeExtension(path, logExtension)))
            {
                return path;
            }
        }
    }

    private static string FitUtf8FileStem(string stem, int byteBudget)
    {
        var length = 0;
        while (length < stem.Length)
        {
            var remaining = stem.AsSpan(length);
            var elementLength = StringInfo.GetNextTextElementLength(remaining);
            var elementBytes = Encoding.UTF8.GetByteCount(remaining[..elementLength]);
            if (elementBytes > byteBudget)
            {
                break;
            }

            byteBudget -= elementBytes;
            length += elementLength;
        }

        return length == 0 ? "Recording" : stem[..length];
    }

    private static bool IsReservedFileStem(string stem)
    {
        var firstDot = stem.IndexOf('.');
        var firstPart = (firstDot < 0 ? stem : stem[..firstDot]).TrimEnd().ToUpperInvariant();
        return firstPart is "CON" or "PRN" or "AUX" or "NUL" ||
            (firstPart.Length == 4 && (firstPart.StartsWith("COM", StringComparison.Ordinal) || firstPart.StartsWith("LPT", StringComparison.Ordinal)) &&
             "123456789¹²³".Contains(firstPart[3]));
    }

    private static string ResolveRecordPath(string recordPath)
    {
        var basePath = AppContext.BaseDirectory;
        var combined = Path.IsPathRooted(recordPath)
            ? recordPath
            : Path.Combine(basePath, recordPath);
        return Path.GetFullPath(combined);
    }

    private static string BuildTaskName(
        string baseName,
        string channelName,
        bool isLive,
        DateTimeOffset start,
        DateTimeOffset end,
        TimeZoneInfo timeZone)
    {
        var startLocal = TimeZoneInfo.ConvertTime(start, timeZone);
        var suffix = isLive
            ? $"{channelName}_{startLocal:yyyyMMddHHmmss}"
            : $"{channelName}_{startLocal:yyyyMMddHHmmss}_{TimeZoneInfo.ConvertTime(end, timeZone):yyyyMMddHHmmss}";
        return $"{baseName}_{suffix}";
    }

    internal static RecordingTaskDto ToDto(RecordingTask task)
    {
        return new RecordingTaskDto
        {
            Id = task.Id,
            ChannelId = task.ChannelId,
            ChannelName = task.ChannelName,
            ChannelSourceKey = GetChannelSourceKey(task),
            TaskName = task.TaskName,
            DisplayName = task.DisplayName,
            IsLive = task.IsLive,
            IsHls = task.IsHls,
            IsLookback = task.IsLookback,
            PreferRtspLiveRecording = task.PreferRtspLiveRecording,
            AllowRtspPlaybackExtension = task.AllowRtspPlaybackExtension,
            CanExtendRtspPlayback = CanExtendRtspPlayback(task),
            StartTime = task.StartTime,
            EndTime = task.EndTime,
            Status = task.Status,
            BytesWritten = task.BytesWritten,
            FilePath = task.FilePath,
            ErrorMessage = task.ErrorMessage,
            StartedAt = task.StartedAt,
            FinishedAt = task.FinishedAt,
            PcrElapsedSeconds = task.PcrElapsedSeconds,
            TsCheck = task.TsCheck,
            RetryOfTaskId = task.RetryOfTaskId,
            RetryRootTaskId = task.RetryRootTaskId,
            AutoRetryAttempt = task.AutoRetryAttempt,
            RetryNotBefore = task.RetryNotBefore,
            TimerId = task.TimerId,
            IsSkipped = task.IsSkipped,
            AutoRecRuleId = task.AutoRecRuleId,
            AutoRecProgramId = task.AutoRecProgramId,
            AutoRecProgramStart = task.AutoRecProgramStart,
            AutoRecProgramEnd = task.AutoRecProgramEnd,
            AutoRecOverride = task.AutoRecOverride
        };
    }

    private static string? GetChannelSourceKey(RecordingTask task)
    {
        if (!string.IsNullOrWhiteSpace(task.ChannelSourceKey))
        {
            return task.ChannelSourceKey;
        }

        // 旧任务只有在保留了原始源地址时才能推断身份；Url 可能已被改写为回放地址。
        return !string.IsNullOrWhiteSpace(task.ChannelName) &&
               task.RtspSourceUrl is { } source && LiveSourceClassifier.IsRtsp(source) &&
               !RecordingUrlBuilder.HasPlaybackParameters(source)
            ? ChannelConfig.ComputeSourceKey(task.ChannelName, source)
            : null;
    }

    private sealed class RecordingSession
    {
        public RecordingSession(
            long taskId,
            string outputPath,
            bool isLive,
            bool stopAtWallClock,
            bool stopByPlaybackDuration,
            DateTimeOffset startTime,
            DateTimeOffset startedAt,
            DateTimeOffset endTime,
            LiveRecordingSourceKey? sourceKey)
        {
            TaskId = taskId;
            OutputPath = outputPath;
            IsLive = isLive;
            StopAtWallClock = stopAtWallClock;
            StopByPlaybackDuration = stopByPlaybackDuration;
            StartTime = startTime;
            StartedAt = startedAt;
            SourceKey = sourceKey;
            _endTimeUtcTicks = endTime.ToUniversalTime().Ticks;
        }

        public long TaskId { get; }
        public string OutputPath { get; }
        public bool IsLive { get; }
        public bool StopAtWallClock { get; }
        public bool StopByPlaybackDuration { get; }
        public DateTimeOffset StartTime { get; }
        public DateTimeOffset StartedAt { get; }
        public LiveRecordingSourceKey? SourceKey { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Completion { get; set; } = Task.CompletedTask;
        public long BytesWritten { get; set; }
        public bool ManualStopRequested => _manualStopRequested;
        public bool SuppressAutoRetry { get; set; }

        private volatile bool _manualStopRequested;
        private long _endTimeUtcTicks;
        private int _scheduledStopRequested;

        public DateTimeOffset EndTime => new(Interlocked.Read(ref _endTimeUtcTicks), TimeSpan.Zero);
        public bool ScheduledStopRequested => Volatile.Read(ref _scheduledStopRequested) != 0;

        public void UpdateEndTime(DateTimeOffset endTime)
        {
            Interlocked.Exchange(ref _endTimeUtcTicks, endTime.ToUniversalTime().Ticks);
        }

        public bool IsDue(DateTimeOffset now)
        {
            if (StopAtWallClock && EndTime <= now)
            {
                return true;
            }

            if (!StopByPlaybackDuration)
            {
                return false;
            }

            // PCR 可用时按内容时长提前结束，墙钟时长作硬上限以防 PCR 停滞。
            var playbackDurationSeconds = (EndTime - StartTime).TotalSeconds;
            var pcrElapsedSeconds = GetPcrElapsedSeconds();
            var wallClockElapsedSeconds = (now - StartedAt).TotalSeconds;
            return (pcrElapsedSeconds.HasValue && pcrElapsedSeconds.Value >= playbackDurationSeconds) ||
                   wallClockElapsedSeconds >= playbackDurationSeconds;
        }

        public bool RequestManualStop()
        {
            if (ManualStopRequested)
            {
                return false;
            }

            _manualStopRequested = true;
            Cancellation.Cancel();
            return true;
        }

        public bool RequestScheduledStop()
        {
            if (Interlocked.Exchange(ref _scheduledStopRequested, 1) != 0)
            {
                return false;
            }

            Cancellation.Cancel();
            return true;
        }
        
        // 实时码率相关字段
        private long _lastBytesWritten = 0;
        private DateTimeOffset _lastBitrateUpdate = DateTimeOffset.MinValue;
        private double _currentBitrateKbps = 0;
        private readonly object _bitrateLock = new();
        
        // PCR进度由录制线程更新，调度线程会并发读取。
        private readonly object _pcrLock = new();
        private double? _pcrElapsedSeconds = null;

        public double? GetPcrElapsedSeconds()
        {
            lock (_pcrLock)
            {
                return _pcrElapsedSeconds;
            }
        }

        public void UpdatePcrElapsedSeconds(double? seconds)
        {
            if (seconds.HasValue)
            {
                lock (_pcrLock)
                {
                    _pcrElapsedSeconds = seconds;
                }
            }
        }
        
        public double GetCurrentBitrateKbps()
        {
            lock (_bitrateLock)
            {
                return _currentBitrateKbps;
            }
        }
        
        public void UpdateBitrate(RecordingProgress progress)
        {
            lock (_bitrateLock)
            {
                if (progress.CurrentBitrateKbps is { } rate)
                {
                    _currentBitrateKbps = rate;
                    return;
                }

                var currentBytes = progress.BytesWritten;
                var now = DateTimeOffset.UtcNow;
                var timeDiff = (now - _lastBitrateUpdate).TotalSeconds;
                
                if (timeDiff >= 1.0 && _lastBytesWritten > 0) // 每秒更新一次
                {
                    var bytesDiff = currentBytes - _lastBytesWritten;
                    _currentBitrateKbps = (bytesDiff * 8.0) / (timeDiff * 1000.0); // kbps（1 kbps = 1000 bit/s）
                    _lastBytesWritten = currentBytes;
                    _lastBitrateUpdate = now;
                }
                else if (_lastBytesWritten == 0)
                {
                    _lastBytesWritten = currentBytes;
                    _lastBitrateUpdate = now;
                }
            }
        }
    }
}
