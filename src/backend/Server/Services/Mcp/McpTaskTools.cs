using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpTaskTools(
    RecordingManager manager,
    ConfigurationService configuration,
    AutoRecService autoRecService)
{
    private TimeZoneInfo TimeZone => configuration.GetTimeZone();

    [McpServerTool(Name = "list_active_tasks", ReadOnly = true, Idempotent = true)]
    [Description("列出当前待录制和录制中的任务，返回任务 ID、状态、时间范围、已写大小和 TS 检测摘要。")]
    public string ListActiveTasks()
    {
        var active = manager.GetActiveTasks();
        var timeZone = TimeZone;
        var builder = new StringBuilder();
        if (active.Items.Length == 0)
        {
            builder.Append($"当前没有待录或录制中的任务（历史任务 {active.HistoryTotal} 条）。");
            return builder.ToString();
        }

        builder.AppendLine($"待录/录制中 {active.Items.Length} 个任务（历史任务 {active.HistoryTotal} 条）：");
        foreach (var task in active.Items)
        {
            builder.AppendLine(McpToolFormatting.DescribeTask(task, timeZone));
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "search_task_history", ReadOnly = true, Idempotent = true)]
    [Description("分页查询已结束的历史任务。可按关键字/频道搜索，按状态（Completed/Failed/Stopped）、来源（manual/timer/auto）和时间范围筛选。时间使用 ISO 8601，未带时区偏移时按业务时区解释。")]
    public string SearchTaskHistory(
        [Description("可选，页码，从 1 开始")] int? page = null,
        [Description("可选，每页条数 1-100，默认 20")] int? pageSize = null,
        [Description("可选，按任务名/频道名搜索，或 #任务ID")] string? query = null,
        [Description("可选，状态：Completed、Failed 或 Stopped")] string? status = null,
        [Description("可选，来源：manual、timer 或 auto")] string? source = null,
        [Description("可选，起始时间（按结束时间筛选）")] string? from = null,
        [Description("可选，截止时间")] string? until = null)
    {
        RecordingStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            parsedStatus = status.Trim().ToLowerInvariant() switch
            {
                "completed" => RecordingStatus.Completed,
                "failed" => RecordingStatus.Failed,
                "stopped" => RecordingStatus.Stopped,
                _ => throw new McpException("status 只能为 Completed、Failed 或 Stopped")
            };
        }

        if (!string.IsNullOrWhiteSpace(source) && source.Trim() is not ("manual" or "timer" or "auto"))
        {
            throw new McpException("source 只能为 manual、timer 或 auto");
        }

        var timeZone = TimeZone;
        var fromTime = ParseOptionalTime(from, timeZone, "from");
        var untilTime = ParseOptionalTime(until, timeZone, "until");
        if (fromTime.HasValue && untilTime.HasValue && fromTime >= untilTime)
        {
            throw new McpException("from 必须早于 until");
        }

        var result = manager.GetTaskHistory(
            page ?? 1,
            Math.Clamp(pageSize ?? 20, 1, 100),
            query,
            parsedStatus,
            string.IsNullOrWhiteSpace(source) ? null : source.Trim(),
            fromTime,
            untilTime);
        if (result.Items.Length == 0)
        {
            return $"没有匹配的历史任务（共 0 条）。";
        }

        var builder = new StringBuilder();
        builder.AppendLine($"历史任务共 {result.Total} 条，第 {result.Page} 页：");
        foreach (var task in result.Items)
        {
            builder.AppendLine(McpToolFormatting.DescribeTask(task, timeZone));
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "get_task", ReadOnly = true, Idempotent = true)]
    [Description("读取单个任务详情，包括时间、错误信息、重试关系和 TS 检测摘要。")]
    public string GetTask([Description("任务 ID")] long id)
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            throw new McpException($"任务 {id} 不存在");
        }
        return McpToolFormatting.DescribeTaskDetail(RecordingManager.ToDto(task), TimeZone);
    }

    [McpServerTool(Name = "get_task_log", ReadOnly = true, Idempotent = true)]
    [Description("读取录制任务的同名 .log 日志尾部。")]
    public async Task<string> GetTaskLogAsync(
        [Description("任务 ID")] long id,
        [Description("可选，返回最后多少行，默认 80，最大 500")] int? lines = null,
        CancellationToken cancellationToken = default)
    {
        var task = manager.GetTask(id);
        if (task?.FilePath is null)
        {
            throw new McpException($"任务 {id} 没有录制文件，无法读取日志");
        }

        var logPath = Path.ChangeExtension(task.FilePath, ".log");
        if (!File.Exists(logPath))
        {
            throw new McpException("录制日志不存在（可能未开启写入录制日志）");
        }

        var content = await McpToolFormatting.ReadTailLinesAsync(logPath, lines ?? 80, cancellationToken: cancellationToken);
        return $"任务 #{id} 录制日志（{Path.GetFileName(logPath)}）：\n{content}";
    }

    [McpServerTool(Name = "get_failure_summary", ReadOnly = true, Idempotent = true)]
    [Description("汇总最近 24 小时的录制失败，包含失败次数和排队/录制中的重试。")]
    public string GetFailureSummary()
    {
        var summary = manager.GetFailureSummary(DateTimeOffset.UtcNow);
        if (summary.Total == 0)
        {
            return "最近 24 小时没有录制失败。";
        }

        var timeZone = TimeZone;
        var builder = new StringBuilder();
        builder.AppendLine($"最近 24 小时录制失败分组 {summary.Total} 个，显示前 {summary.Items.Length} 个：");
        foreach (var group in summary.Items)
        {
            builder.AppendLine(McpToolFormatting.DescribeTask(group.Task, timeZone) + $"（失败 {group.FailureCount} 次）");
            if (group.ActiveRetry is { } retry)
            {
                builder.AppendLine("  重试中: " + McpToolFormatting.DescribeTask(retry, timeZone));
            }
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "diagnose_task", ReadOnly = true, Idempotent = true)]
    [Description("排查任务失败或异常：组合任务详情、TS 检测和录制日志尾部，一次调用给出上下文。")]
    public async Task<string> DiagnoseTaskAsync(
        [Description("任务 ID")] long id,
        [Description("可选，日志尾部行数，默认 60，最大 500")] int? logLines = null,
        CancellationToken cancellationToken = default)
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            throw new McpException($"任务 {id} 不存在");
        }

        var timeZone = TimeZone;
        var builder = new StringBuilder();
        builder.AppendLine(McpToolFormatting.DescribeTaskDetail(RecordingManager.ToDto(task), timeZone));
        if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
        {
            builder.AppendLine($"失败原因: {task.ErrorMessage}");
        }
        if (task.FilePath is { Length: > 0 })
        {
            var logPath = Path.ChangeExtension(task.FilePath, ".log");
            if (File.Exists(logPath))
            {
                var log = await McpToolFormatting.ReadTailLinesAsync(logPath, logLines ?? 60, cancellationToken: cancellationToken);
                builder.AppendLine();
                builder.AppendLine($"录制日志尾部（{Path.GetFileName(logPath)}）：");
                builder.AppendLine(log);
            }
            else
            {
                builder.AppendLine("录制日志不存在。");
            }
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "get_task_media_info", ReadOnly = true, Idempotent = true)]
    [Description("使用 mediainfo 读取任务录像文件的媒体信息（分辨率、码率、时长等）。")]
    public async Task<string> GetTaskMediaInfoAsync(
        [Description("任务 ID")] long taskId,
        CancellationToken cancellationToken = default)
    {
        var task = manager.GetTask(taskId);
        if (task?.FilePath is null || !File.Exists(task.FilePath))
        {
            throw new McpException($"任务 {taskId} 的录像文件不存在");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var content = await MediaInfoReader.ReadAsync(task.FilePath);
        if (string.IsNullOrWhiteSpace(content))
        {
            return "mediainfo 没有返回内容（可能未安装或文件无法解析）。";
        }
        if (content.Length > 6000)
        {
            content = content[..6000] + "\n（输出过长已截断）";
        }
        return content.TrimEnd();
    }

    [McpServerTool(Name = "create_recording_task", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("创建录制任务。时间使用 ISO 8601，未带时区偏移时按业务时区解释。直播源通常 IsLive 自动识别；回看/时移请设置 isLookback。")]
    public async Task<string> CreateRecordingTaskAsync(
        [Description("频道 ID（可先用 list_channels 查询）")] int channelId,
        [Description("开始时间，例如 2026-12-18T20:00:00+08:00")] string startTime,
        [Description("结束时间，必须晚于开始时间")] string endTime,
        [Description("可选，显示名称；留空按服务端默认命名")] string? taskName = null,
        [Description("可选，是否为回看/时移录制，默认 false")] bool? isLookback = null,
        [Description("可选，是否立即开始录制，默认 false")] bool? startImmediately = null,
        [Description("可选，立即录制时结束时间是否保持固定（不随开始时间顺延）")] bool? keepEndTime = null,
        [Description("可选，覆盖“优先直接录制 RTSP 直播”设置")] bool? preferRtspLiveRecording = null,
        [Description("可选，覆盖“允许延长录制中的 RTSP 回放”设置")] bool? allowRtspPlaybackExtension = null,
        CancellationToken cancellationToken = default)
    {
        var timeZone = TimeZone;
        DateTimeOffset start, end;
        try
        {
            start = McpToolFormatting.ParseTime(startTime, timeZone, nameof(startTime));
            end = McpToolFormatting.ParseTime(endTime, timeZone, nameof(endTime));
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }

        var request = new RecordingTaskCreateRequest
        {
            ChannelId = channelId,
            StartTime = start,
            EndTime = end,
            TaskName = string.IsNullOrWhiteSpace(taskName) ? null : taskName.Trim(),
            IsLookback = isLookback ?? false,
            StartImmediately = startImmediately ?? false,
            KeepEndTime = keepEndTime ?? false,
            PreferRtspLiveRecording = preferRtspLiveRecording,
            AllowRtspPlaybackExtension = allowRtspPlaybackExtension
        };

        try
        {
            var created = await manager.CreateTaskAsync(request, cancellationToken);
            return "录制任务已创建：\n" + McpToolFormatting.DescribeTaskDetail(RecordingManager.ToDto(created), timeZone);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "update_task_time", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("修改尚未开始的任务的开始/结束时间或显示名称。时间为 ISO 8601，未带偏移按业务时区解释。可传 expectedStartTime/expectedEndTime 做并发校验。")]
    public async Task<string> UpdateTaskTimeAsync(
        [Description("任务 ID")] long id,
        [Description("可选，新的开始时间")] string? startTime = null,
        [Description("可选，新的结束时间")] string? endTime = null,
        [Description("可选，新的显示名称")] string? displayName = null,
        [Description("可选，期望的原开始时间，用于并发保护")] string? expectedStartTime = null,
        [Description("可选，期望的原结束时间，用于并发保护")] string? expectedEndTime = null,
        CancellationToken cancellationToken = default)
    {
        startTime = string.IsNullOrWhiteSpace(startTime) ? null : startTime.Trim();
        endTime = string.IsNullOrWhiteSpace(endTime) ? null : endTime.Trim();
        expectedStartTime = string.IsNullOrWhiteSpace(expectedStartTime) ? null : expectedStartTime.Trim();
        expectedEndTime = string.IsNullOrWhiteSpace(expectedEndTime) ? null : expectedEndTime.Trim();
        if (startTime is null && endTime is null && displayName is null)
        {
            throw new McpException("至少提供 startTime、endTime 或 displayName 之一");
        }

        var timeZone = TimeZone;
        DateTimeOffset? start = null, end = null, expectedStart = null, expectedEnd = null;
        try
        {
            if (startTime is not null) start = McpToolFormatting.ParseTime(startTime, timeZone, nameof(startTime));
            if (endTime is not null) end = McpToolFormatting.ParseTime(endTime, timeZone, nameof(endTime));
            if (expectedStartTime is not null) expectedStart = McpToolFormatting.ParseTime(expectedStartTime, timeZone, nameof(expectedStartTime));
            if (expectedEndTime is not null) expectedEnd = McpToolFormatting.ParseTime(expectedEndTime, timeZone, nameof(expectedEndTime));
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }

        try
        {
            var updated = await manager.UpdateTaskTimeAsync(id, new RecordingTaskTimeUpdateRequest
            {
                StartTime = start,
                EndTime = end,
                DisplayName = displayName,
                ExpectedStartTime = expectedStart,
                ExpectedEndTime = expectedEnd
            }, cancellationToken);
            if (updated is null)
            {
                throw new McpException($"任务 {id} 不存在或当前状态不允许修改");
            }
            return "任务已更新：\n" + McpToolFormatting.DescribeTaskDetail(RecordingManager.ToDto(updated), timeZone);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "stop_task", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("停止正在录制的任务（等待录制收尾完成）。")]
    public async Task<string> StopTaskAsync(
        [Description("任务 ID")] long id,
        CancellationToken cancellationToken = default)
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            throw new McpException($"任务 {id} 不存在");
        }
        if (!manager.IsActive(id))
        {
            throw new McpException($"任务 {id} 未在录制中");
        }

        try
        {
            var stopped = await manager.StopTaskAsync(id, cancellationToken);
            if (!stopped)
            {
                throw new McpException($"任务 {id} 未在录制中");
            }
            return $"任务 {id} 已停止。";
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "retry_task", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("对已结束的失败或停止任务创建一次重试（会新建任务，保留原录像）。")]
    public async Task<string> RetryTaskAsync(
        [Description("任务 ID")] long id,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var retry = await manager.RetryTaskAsync(id, cancellationToken);
            if (retry is null)
            {
                throw new McpException($"任务 {id} 不存在");
            }
            return "已创建重试任务：\n" + McpToolFormatting.DescribeTaskDetail(RecordingManager.ToDto(retry), TimeZone);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_task", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("删除任务记录（不删除录像文件）。正在录制的任务需先停止。")]
    public string DeleteTask([Description("任务 ID")] long id)
    {
        var task = manager.GetTask(id);
        if (task is null)
        {
            throw new McpException($"任务 {id} 不存在");
        }
        if (manager.IsActive(id))
        {
            throw new McpException("任务正在录制，无法删除，请先停止");
        }
        if (!manager.DeleteTask(id))
        {
            throw new McpException($"任务 {id} 删除失败");
        }

        autoRecService.SuppressTask(task);
        return $"任务 {id} 已删除（录像文件仍保留）。";
    }

    [McpServerTool(Name = "stop_tasks", ReadOnly = false, Destructive = true, Idempotent = false)]
    [Description("批量停止正在录制的任务，返回成功和失败的任务 ID。")]
    public async Task<string> StopTasksAsync(
        [Description("任务 ID 列表，多个用逗号分隔，如 1,2,3")] string taskIds,
        CancellationToken cancellationToken = default)
    {
        var ids = ParseTaskIds(taskIds);
        var result = await manager.StopTasksAsync(ids, cancellationToken);
        return FormatBulkResult("停止任务", result);
    }

    [McpServerTool(Name = "delete_tasks", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("批量删除任务记录（不删除录像文件）。正在录制的任务会失败，需先停止。")]
    public string DeleteTasks([Description("任务 ID 列表，多个用逗号分隔，如 1,2,3")] string taskIds)
    {
        var ids = ParseTaskIds(taskIds);
        var tasks = ids
            .Select(id => manager.GetTask(id))
            .Where(task => task is not null)
            .Cast<RecordingTask>()
            .ToDictionary(task => task.Id);
        var result = manager.DeleteTasks(ids);
        foreach (var id in result.SucceededIds)
        {
            if (tasks.TryGetValue(id, out var task))
            {
                autoRecService.SuppressTask(task);
            }
        }
        return FormatBulkResult("删除任务记录", result);
    }

    [McpServerTool(Name = "extend_live_tasks", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("批量延长正在录制的直播任务的结束时间。")]
    public async Task<string> ExtendLiveTasksAsync(
        [Description("直播任务 ID 列表，多个用逗号分隔，如 1,2,3")] string taskIds,
        [Description("延长的分钟数")] int minutes,
        CancellationToken cancellationToken = default)
    {
        var ids = ParseTaskIds(taskIds);
        try
        {
            var result = await manager.ExtendLiveTasksAsync(ids, minutes, cancellationToken);
            return FormatBulkResult("延长直播任务", result);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static long[] ParseTaskIds(string taskIds)
    {
        if (string.IsNullOrWhiteSpace(taskIds))
        {
            throw new McpException("请提供至少一个任务 ID，多个用逗号分隔");
        }

        var ids = new List<long>();
        foreach (var part in taskIds.Split([',', '，', ' ', ';', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, out var id) || id <= 0)
            {
                throw new McpException($"任务 ID 无效：{part}");
            }
            ids.Add(id);
        }

        if (ids.Count == 0)
        {
            throw new McpException("请提供至少一个任务 ID，多个用逗号分隔");
        }
        return ids.Distinct().ToArray();
    }

    private static string FormatBulkResult(string action, RecordingTaskBulkResult result)
    {
        var builder = new StringBuilder();
        builder.Append($"{action}完成：成功 {result.Succeeded}，失败 {result.Failed}");
        if (result.SucceededIds.Length > 0) builder.Append($"；成功 ID: {string.Join(",", result.SucceededIds)}");
        if (result.FailedIds.Length > 0) builder.Append($"；失败 ID: {string.Join(",", result.FailedIds)}");
        return builder.ToString();
    }

    private static DateTimeOffset? ParseOptionalTime(string? value, TimeZoneInfo timeZone, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            return McpToolFormatting.ParseTime(value, timeZone, fieldName);
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }
    }
}
