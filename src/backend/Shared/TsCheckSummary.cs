namespace RtspRecServer.Shared;

public sealed record TsStreamTrack
{
    public int Pid { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed record TsCheckAnomalyEvent
{
    /// <summary>相对首包/录制开始的 0-based 时刻；null 表示该事件没有时间信息。</summary>
    public double? TimeSeconds { get; init; }
    /// <summary>TimeSeconds 是否可作为录制相对时刻换算绝对时间；媒体时间绝对值不参与换算。</summary>
    public bool IsRelativeTime { get; init; }
    public bool IsEstimatedTime { get; init; }
    public string Text { get; init; } = string.Empty;
}

/// <summary>本任务收流期间的累计值。未启用或平台无法提供的指标为 null。</summary>
public sealed record UdpReceptionSummary(long? RtpMissingPackets, long? FecRecoveredPackets, long? KernelDrops,
    long? StartupRtpMissingPackets = null);

public sealed record UpstreamSignalAnomaly(int Count, double TimeSeconds, int DurationMs, long NullPackets);

public sealed record TsCheckSummary
{
    public string Verdict { get; init; } = "unknown";
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public long? ContinuityErrors { get; init; }
    public long? TransportErrors { get; init; }
    /// <summary>疑似上游信号异常累计次数和最近一次的码流特征。</summary>
    public UpstreamSignalAnomaly? UpstreamSignal { get; init; }
    public UdpReceptionSummary? UdpReception { get; init; }
    /// <summary>启动预热阶段的连续计数缺口数（组播加入/接收预热），不计入错误统计。</summary>
    public long StartupContinuityGaps { get; init; }
    /// <summary>启动预热阶段被忽略的错误/警告总数（包含连续计数缺口），不计入错误统计。</summary>
    public long StartupAnomalies { get; init; }
    public long PacketCount { get; init; }
    public long BytesScanned { get; init; }
    public double BitrateKbps { get; init; }
    public double? VideoBitrateKbps { get; init; }
    public double? AudioBitrateKbps { get; init; }
    public string? Video { get; init; }
    public string? Audio { get; init; }
    public TsStreamTrack[] VideoTracks { get; init; } = [];
    public TsStreamTrack[] AudioTracks { get; init; } = [];
    public int PidCount { get; init; }
    public string? LastEvent { get; init; }
    /// <summary>最近事件的结构化版本，便于前端同时显示发生时间和相对时刻。</summary>
    public TsCheckAnomalyEvent? LastEventDetails { get; init; }
    /// <summary>检测会话收到首包时的绝对时间（UTC），用于把异常相对时刻换算成发生时间。</summary>
    public DateTimeOffset? DataStartedAt { get; init; }
    /// <summary>最早的若干异常事件（含相对录制开始的 0-based 时刻），便于定位几分几秒出错。</summary>
    public string[] AnomalyEvents { get; init; } = [];
    /// <summary>与 <see cref="AnomalyEvents"/> 对应的结构化异常事件，包含相对时刻和是否估算。</summary>
    public TsCheckAnomalyEvent[] AnomalyEventDetails { get; init; } = [];
}
