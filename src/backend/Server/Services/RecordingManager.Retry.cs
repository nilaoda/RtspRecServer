using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

public sealed partial class RecordingManager
{
    private static readonly int[] RetryDelaysSeconds = [10, 30, 60, 120, 300];

    private bool HasActiveRetry(RecordingTask task)
    {
        var rootId = task.RetryRootTaskId ?? task.Id;
        return _taskStore.GetActive().Tasks.Any(other => other.Id != task.Id && other.RetryRootTaskId == rootId);
    }

    // 自动重试不能像手动重试那样改用用户刚替换的频道源。入队和实际开录前都要核对。
    private bool HasOriginalSource(RecordingTask task)
    {
        var key = GetChannelSourceKey(task);
        try
        {
            return key is not null && _configurationService.GetChannels(createIfMissing: false)
                .Any(channel => channel.Id == task.ChannelId && channel.SourceKey == key);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _logger.LogWarning(ex, "无法核实自动重试频道，任务 {TaskId}", task.Id);
            return false;
        }
    }

    private RecordingTask? PlanAutoRetry(RecordingTask failed, RecordingSession session, DateTimeOffset finishedAt)
    {
        if (_shutdownCompletion is not null || session.SuppressAutoRetry || session.ManualStopRequested || session.ScheduledStopRequested ||
            session.Cancellation.IsCancellationRequested || failed.IsSkipped || failed.AutoRetryAttempt < 0 ||
            failed.AutoRetryAttempt >= RetryDelaysSeconds.Length)
        {
            return null;
        }

        var notBefore = finishedAt.AddSeconds(RetryDelaysSeconds[failed.AutoRetryAttempt]);
        if (failed.IsLive && notBefore >= failed.EndTime)
        {
            return null;
        }

        try
        {
            var config = _configurationService.GetAppConfig(createIfMissing: false);
            if (failed.AutoRetryAttempt >= config.MaxAutoRetries || !HasOriginalSource(failed) || HasActiveRetry(failed))
            {
                return null;
            }

            // 保留原始源、直播/回放模式和规则归属。不能重新按当前时间规划，否则直播可能变成回放。
            var retry = failed with
            {
                Id = 0,
                RetryOfTaskId = failed.Id,
                RetryRootTaskId = failed.RetryRootTaskId ?? failed.Id,
                AutoRetryAttempt = failed.AutoRetryAttempt + 1,
                RetryNotBefore = notBefore,
                Status = RecordingStatus.Pending,
                CreatedAt = finishedAt,
                StartedAt = null,
                FinishedAt = null,
                FilePath = null,
                BytesWritten = 0,
                PcrElapsedSeconds = null,
                TsCheck = null,
                ErrorMessage = null
            };

            // 固定结束的 RTSP 回放录制中可能被缩短，原会话的 URL 未随之更新。
            if (!retry.IsLive && retry.RtspSourceUrl is { } source && retry.AllowRtspPlaybackExtension == false)
            {
                var zone = PlaybackPlatformResolver.ResolveTimeZone(source, config);
                retry = retry with { Url = RecordingUrlBuilder.Build(retry with { Url = source }, zone, allowExtension: false) };
            }
            return retry;
        }
        catch (Exception ex)
        {
            // 配置暂时不可读时也必须保留这次录制真正的失败原因和已写入数据。
            _logger.LogWarning(ex, "无法为录制任务 {TaskId} 安排自动重试", failed.Id);
            return null;
        }
    }

    internal async Task<RecordingTask?> CancelAutoRetryAsync(long id)
    {
        RecordingTask? cancelled;
        lock (_taskTransitionLock)
        {
            cancelled = _taskStore.TryUpdate(id, current =>
            {
                if (current.Status != RecordingStatus.Pending || current.AutoRetryAttempt <= 0)
                {
                    throw new RecordingTaskStateConflictException("任务已不在等待自动重试，请刷新后重试");
                }
                return current with { Status = RecordingStatus.Stopped, FinishedAt = DateTimeOffset.UtcNow };
            });
        }
        if (cancelled is not null)
        {
            await _notifier.NotifyTaskUpdateAsync(ToDto(cancelled), CancellationToken.None);
        }
        return cancelled;
    }
}
