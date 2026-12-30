using System.Text.Json.Serialization;

namespace RtspRecServer.Shared;

public sealed record RecordingTask
{
    public long Id { get; init; }
    public int ChannelId { get; init; }
    public string ChannelName { get; init; } = string.Empty;
    public string? ChannelSourceKey { get; init; }
    public string Url { get; init; } = string.Empty;
    public string TaskName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool IsLive { get; init; }
    public bool IsHls { get; init; }
    public bool IsLookback { get; init; }
    public string? RtspSourceUrl { get; init; }
    public bool? PreferRtspLiveRecording { get; init; }
    public bool? AllowRtspPlaybackExtension { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public RecordingStatus Status { get; init; } = RecordingStatus.Pending;
    public string? FilePath { get; init; }
    public long BytesWritten { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double? PcrElapsedSeconds { get; init; }
    public TsCheckSummary? TsCheck { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryOfTaskId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryRootTaskId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AutoRetryAttempt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetryNotBefore { get; init; }

    // 非空表示该任务由定时规则自动生成
    public long? TimerId { get; init; }
    public DateTimeOffset? TimerWindowStart { get; init; }
    public bool IsSkipped { get; init; }

    // 自动录制（EPG 关键词）任务信息
    public long? AutoRecRuleId { get; init; }
    public string? AutoRecProgramId { get; init; }
    public DateTimeOffset? AutoRecProgramStart { get; init; }
    public DateTimeOffset? AutoRecProgramEnd { get; init; }
    /// <summary>用户手动调整过时间，之后不再跟随 EPG 变化。</summary>
    public bool AutoRecOverride { get; init; }
}

public sealed record RecordingTaskCreateRequest
{
    public int ChannelId { get; init; }
    public string? ExpectedChannelSourceKey { get; init; }
    public bool IsLookback { get; init; }
    public bool StartImmediately { get; init; }
    public bool KeepEndTime { get; init; }
    public bool? PreferRtspLiveRecording { get; init; }
    public bool? AllowRtspPlaybackExtension { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public string? TaskName { get; init; }
    public long? TimerId { get; init; }
}

public sealed record RecordingConflictPreviewRequest
{
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Until { get; init; }
    public RecordingTaskCreateRequest? Draft { get; init; }
    public RecordingTaskCreateRequest[]? Drafts { get; init; }
    public long? TaskId { get; init; }
    public DateTimeOffset? StartTime { get; init; }
    public DateTimeOffset? EndTime { get; init; }
}

public sealed record RecordingConflictPreview(
    int SourceLimit,
    int WriterLimit,
    int PeakSources,
    int PeakWriters,
    bool Estimated,
    List<RecordingConflict> Conflicts)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Truncated { get; init; }
}

public sealed record RecordingConflict(
    DateTimeOffset StartTime,
    DateTimeOffset EndTime,
    int Sources,
    int Writers,
    long[] TaskIds);

public sealed record RecordingTaskEndTimeUpdateRequest
{
    public DateTimeOffset EndTime { get; init; }
    public bool PendingOnly { get; init; }
    public DateTimeOffset? ExpectedStartTime { get; init; }
    public DateTimeOffset? ExpectedEndTime { get; init; }
}

public sealed record RecordingTaskTimeUpdateRequest
{
    public DateTimeOffset? StartTime { get; init; }
    public DateTimeOffset? EndTime { get; init; }
    public string? DisplayName { get; init; }
    public DateTimeOffset? ExpectedStartTime { get; init; }
    public DateTimeOffset? ExpectedEndTime { get; init; }
}

public sealed record RecordingSourceBitrate(int ChannelId, string ChannelSourceKey, double BitrateKbps);

public sealed record RecordingTaskRuntimeSnapshot
{
    public int ActiveSourceCount { get; init; }
    public int SourceLimit { get; init; }
    public int ActiveWriterCount { get; init; }
    public int WriterLimit { get; init; }
    public Dictionary<long, string> PendingReasons { get; init; } = [];
    public Dictionary<long, int> SharedTaskCounts { get; init; } = [];
}

public sealed record RecordingTaskBulkRequest
{
    public long[] TaskIds { get; init; } = [];
}

public sealed record RecordingTaskBulkExtendRequest
{
    public long[] TaskIds { get; init; } = [];
    public int Minutes { get; init; }
}

public sealed record RecordingTaskBulkEndTimeRequest
{
    public long[] TaskIds { get; init; } = [];
    public DateTimeOffset EndTime { get; init; }
}

public sealed record RecordingTaskBulkResult
{
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public long[] SucceededIds { get; init; } = [];
    public long[] FailedIds { get; init; } = [];
}

public sealed record RecordingTaskDto
{
    public bool? PreferRtspLiveRecording { get; init; }
    public bool? AllowRtspPlaybackExtension { get; init; }
    public bool? CanExtendRtspPlayback { get; init; }
    public long Id { get; init; }
    public int ChannelId { get; init; }
    public string ChannelName { get; init; } = string.Empty;
    public string? ChannelSourceKey { get; init; }
    public string TaskName { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public bool IsLive { get; init; }
    public bool IsHls { get; init; }
    public bool IsLookback { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public RecordingStatus Status { get; init; }
    public long BytesWritten { get; init; }
    public string? FilePath { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double? CurrentBitrateKbps { get; init; }
    public double? PcrElapsedSeconds { get; init; }
    public TsCheckSummary? TsCheck { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryOfTaskId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryRootTaskId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AutoRetryAttempt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetryNotBefore { get; init; }

    // 非空表示该任务由定时规则自动生成
    public long? TimerId { get; init; }
    public bool IsSkipped { get; init; }

    // 自动录制（EPG 关键词）任务信息
    public long? AutoRecRuleId { get; init; }
    public string? AutoRecProgramId { get; init; }
    public DateTimeOffset? AutoRecProgramStart { get; init; }
    public DateTimeOffset? AutoRecProgramEnd { get; init; }
    public bool AutoRecOverride { get; init; }
}

public sealed record ActiveRecordingTasks
{
    public RecordingTaskDto[] Items { get; init; } = [];
    public int HistoryTotal { get; init; }
}

public sealed record RecordingFailureGroup(RecordingTaskDto Task, int FailureCount, RecordingTaskDto? ActiveRetry);

public sealed record RecordingFailureSummary(int Total, RecordingFailureGroup[] Items);

public sealed record RecordingTaskHistoryPage
{
    public RecordingTaskDto[] Items { get; init; } = [];
    public int Total { get; init; }
    public int Page { get; init; }
}

public sealed record RecordingTaskStatusUpdate
{
    public long TaskId { get; init; }
    public RecordingStatus Status { get; init; }
    public long BytesWritten { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double? CurrentBitrateKbps { get; init; }
    public double? PcrElapsedSeconds { get; init; }
    public TsCheckSummary? TsCheck { get; init; }
}

public sealed record DiskStatus
{
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
}

public sealed record RecordingFileInfo
{
    public long? TaskId { get; init; }
    public long? RetryRootTaskId { get; init; }
    public int AutoRetryAttempt { get; init; }
    public double? RecordedDurationSeconds { get; init; }
    public bool RecordedDurationEstimated { get; init; }
    public string FileName { get; init; } = string.Empty;
    public string FilePath { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public DateTimeOffset RecordedAt { get; init; }
    public bool IsProtected { get; init; }
}

public sealed record RecordingDurationInfo
{
    public double? DurationSeconds { get; init; }
}

public sealed record RecordingFileProtectionRequest
{
    public string FileName { get; init; } = string.Empty;
    public required bool IsProtected { get; init; }
}

public sealed record RecordingFileDeleteRequest
{
    public string[] FileNames { get; init; } = [];
}

public sealed record RecordingFileDeleteFailure
{
    public string FileName { get; init; } = string.Empty;
    public string Reason { get; init; } = string.Empty;
}

public sealed record RecordingFileDeleteResult
{
    public int Succeeded { get; init; }
    public int Failed { get; init; }
    public string[] SucceededFiles { get; init; } = [];
    public RecordingFileDeleteFailure[] FailedItems { get; init; } = [];
}

public sealed record MediaInfoResponse
{
    public string Content { get; init; } = string.Empty;
}

public sealed record ApiResponse
{
    public string Message { get; init; } = string.Empty;
    
    public static ApiResponse Create(string message) => new() { Message = message };
}

public sealed record RecordingProgress
{
    public long BytesWritten { get; init; }
    public double? PcrElapsedSeconds { get; init; }
    public double? CurrentBitrateKbps { get; init; }
    public TsCheckSummary? TsCheck { get; init; }
}
