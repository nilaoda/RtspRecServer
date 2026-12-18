using RtspRecServer.Server.Recording;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

public sealed partial class RecordingManager
{
    private readonly record struct DemandWindow(DateTimeOffset Start, DateTimeOffset End, bool Estimated);
    private readonly record struct DemandEvent(DateTimeOffset Time, long? TaskId, LiveRecordingSourceKey? Source, int Delta);

    internal RecordingConflictPreview PreviewConflicts(RecordingConflictPreviewRequest request, DateTimeOffset now)
    {
        var config = _configurationService.GetAppConfig(createIfMissing: false);
        var (tasks, _) = _taskStore.GetActive();
        var events = new List<DemandEvent>();
        DateTimeOffset from, until;
        var estimated = false;

        if (request.Drafts is { } drafts)
        {
            if (request is not { From: null, Until: null, Draft: null, TaskId: null, StartTime: null, EndTime: null })
            {
                throw new InvalidOperationException("请单独提供批量录制草稿");
            }
            var channels = _configurationService.GetChannels(createIfMissing: false).ToDictionary(c => c.Id);
            var candidates = PrepareBatch(drafts, now).Select(draft =>
            {
                var channel = ValidateTaskChannel(draft, channels.GetValueOrDefault(draft.ChannelId), preview: true);
                var task = PlanTask(draft, channel, config, now);
                return (Task: task, Window: GetDemandWindow(task, config, now));
            }).ToArray();
            from = candidates.Min(c => c.Window.Start);
            if (from < now) from = now;
            until = candidates.Max(c => c.Window.End);
            foreach (var candidate in candidates)
            {
                AddEvents(candidate.Task, null, candidate.Window);
            }
        }
        else if (request is { From: { } start, Until: { } end, Draft: null, TaskId: null, StartTime: null, EndTime: null })
        {
            if (end <= start)
            {
                throw new InvalidOperationException("预览结束时间必须大于开始时间");
            }
            // 只预测尚未发生的时段；当天早些时候已经结束的任务不在活动快照中。
            from = start < now ? now : start;
            until = end;
        }
        else if (request is { From: null, Until: null })
        {
            var candidate = PreviewCandidate(request, tasks, config, now);
            var window = GetDemandWindow(candidate, config, now);
            // 仅在草稿实际占用的范围内扫描，编辑时由新窗口替换原任务。
            from = window.Start < now ? now : window.Start;
            until = window.End;
            if (until <= from)
            {
                throw new InvalidOperationException("任务没有可预判的剩余录制时段");
            }
            AddEvents(candidate, request.TaskId, window);
        }
        else
        {
            throw new InvalidOperationException("请单独提供完整的预览窗口、草稿或任务编辑参数");
        }

        foreach (var task in tasks)
        {
            if (task.Id == request.TaskId || task.IsSkipped || IsUnsupportedLookback(task))
            {
                continue;
            }
            AddEvents(task, task.Id, GetDemandWindow(task, config, now));
        }

        return SweepDemand(events, config.MaxRecordingTasks, GetWriterLimit(config), estimated);

        void AddEvents(RecordingTask task, long? id, DemandWindow window)
        {
            var left = window.Start < from ? from : window.Start;
            var right = window.End > until ? until : window.End;
            if (left >= right)
            {
                return;
            }

            estimated |= window.Estimated;
            var source = LiveRecordingSourceKey.FromTask(task);
            events.Add(new DemandEvent(left, id, source, 1));
            events.Add(new DemandEvent(right, id, source, -1));
        }
    }

    private RecordingTask PreviewCandidate(RecordingConflictPreviewRequest request, RecordingTask[] tasks, AppConfig config, DateTimeOffset now)
    {
        if (request is { Draft: { } draft, TaskId: null, StartTime: null, EndTime: null })
        {
            if (draft.StartTime == default || draft.EndTime <= draft.StartTime)
            {
                throw new InvalidOperationException("请提供有效的录制起止时间");
            }
            var plan = PlanTask(draft, GetTaskChannel(draft, preview: true), config, now);
            if (IsUnsupportedLookback(plan))
            {
                throw new InvalidOperationException("该直播源不支持回看录制");
            }
            return plan;
        }

        if (request is not { Draft: null, TaskId: { } id, EndTime: { } end })
        {
            throw new InvalidOperationException("请提供预览窗口、草稿或要编辑的任务及结束时间");
        }
        var current = tasks.FirstOrDefault(task => task.Id == id && !task.IsSkipped);
        if (current is null || IsUnsupportedLookback(current))
        {
            throw new RecordingTaskStateConflictException("任务不存在或不再处于活动状态，请刷新后重试");
        }
        var start = request.StartTime ?? current.StartTime;
        if (end <= start || (current.IsLive && end <= now))
        {
            throw new InvalidOperationException("请提供有效的录制起止时间");
        }
        if (current.Status == RecordingStatus.Recording)
        {
            if (start != current.StartTime)
            {
                throw new RecordingTaskStateConflictException("录制中的任务不能修改开始时间");
            }
            if ((!current.IsLive && current.IsHls) || (end > current.EndTime && CanExtendRtspPlayback(current) == false))
            {
                throw new InvalidOperationException("该回放任务录制中不支持此时间调整");
            }
        }

        var next = current with { StartTime = start, EndTime = end };
        if (next.Status == RecordingStatus.Pending && next.RtspSourceUrl is not null)
        {
            return next with { IsLive = IsPendingRtspLive(next, now), Url = next.RtspSourceUrl };
        }
        if (next.Status == RecordingStatus.Pending && !next.IsLive && !next.IsHls)
        {
            var zone = PlaybackPlatformResolver.ResolveTimeZone(next.Url, config);
            return next with { Url = RecordingUrlBuilder.Rebuild(next, zone, next.AllowRtspPlaybackExtension != false) };
        }
        return next;
    }

    private DemandWindow GetDemandWindow(RecordingTask task, AppConfig config, DateTimeOffset now)
    {
        if (NeedsRtspFallback(task, now))
        {
            task = task with { IsLive = false, Url = task.RtspSourceUrl! };
        }
        var recording = task.Status == RecordingStatus.Recording;
        var start = recording ? task.StartedAt ?? now : GetReadyTime(task);
        if (!recording && start < now)
        {
            start = now;
        }
        if (task.IsLive)
        {
            return new DemandWindow(start, task.EndTime, recording && task.StartedAt is null);
        }

        // 草稿及回退的 RTSP 源尚未带回放参数，固定结束与开放式回放的停止方式不同。
        if (!recording && task.RtspSourceUrl == task.Url)
        {
            var zone = PlaybackPlatformResolver.ResolveTimeZone(task.Url, config);
            task = task with { Url = RecordingUrlBuilder.Build(task, zone, task.AllowRtspPlaybackExtension != false) };
        }
        // 会话启动后停止方式已固定，修改结束时间不能把历史下载切换成按墙钟停止。
        var stopAtWallClock = recording && _activeSessions.TryGetValue(task.Id, out var session)
            ? session.StopAtWallClock
            : ShouldStopAtWallClock(task, start);
        // 历史下载并不占用过去的节目时段。以实际/最早可启动时间加节目时长估算，
        // 下载速度、PCR 进度及片段生成延迟均可能使回放偏离预计窗口。
        var end = stopAtWallClock ? task.EndTime : start + (task.EndTime - task.StartTime);
        return new DemandWindow(start, end, true);
    }

    private static RecordingConflictPreview SweepDemand(List<DemandEvent> events, int sourceLimit, int writerLimit, bool estimated)
    {
        const int maxConflicts = 500;
        const int maxTaskIds = 20_000;
        var remainingIds = maxTaskIds;
        var truncated = false;
        var conflicts = new List<RecordingConflict>();
        var ids = new SortedSet<long>();
        var shared = new Dictionary<LiveRecordingSourceKey, int>();
        var exclusive = 0;
        var writers = 0;
        var peakSources = 0;
        var peakWriters = 0;

        // 同一时刻的增减全部生效后才计算 [time, next)，不按名额排队或移动任务。
        events.Sort((a, b) => a.Time.CompareTo(b.Time));
        for (var i = 0; i < events.Count; i++)
        {
            var change = events[i];
            writers += change.Delta;
            if (change.TaskId is { } id)
            {
                if (change.Delta > 0)
                {
                    ids.Add(id);
                }
                else
                {
                    ids.Remove(id);
                }
            }
            if (change.Source is { } source)
            {
                var count = shared.GetValueOrDefault(source) + change.Delta;
                if (count == 0)
                {
                    shared.Remove(source);
                }
                else
                {
                    shared[source] = count;
                }
            }
            else
            {
                exclusive += change.Delta;
            }

            if (i + 1 == events.Count || events[i + 1].Time == change.Time)
            {
                continue;
            }
            var sources = exclusive + shared.Count;
            peakSources = Math.Max(peakSources, sources);
            peakWriters = Math.Max(peakWriters, writers);
            if (sources <= sourceLimit && writers <= writerLimit)
            {
                continue;
            }
            if (conflicts.Count == maxConflicts || remainingIds == 0)
            {
                truncated = true;
                continue;
            }
            var taskIds = ids.Take(remainingIds).ToArray();
            truncated |= taskIds.Length < ids.Count;
            remainingIds -= taskIds.Length;
            conflicts.Add(new RecordingConflict(change.Time, events[i + 1].Time, sources, writers, taskIds));
        }
        return new RecordingConflictPreview(sourceLimit, writerLimit, peakSources, peakWriters, estimated, conflicts)
        {
            Truncated = truncated
        };
    }
}
