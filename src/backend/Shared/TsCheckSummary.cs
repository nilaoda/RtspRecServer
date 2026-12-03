namespace RtspRecServer.Shared;

public sealed record TsStreamTrack
{
    public int Pid { get; init; }
    public string Label { get; init; } = string.Empty;
}

public sealed record TsCheckSummary
{
    public string Verdict { get; init; } = "unknown";
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public long? ContinuityErrors { get; init; }
    /// <summary>启动预热阶段的连续计数缺口数（组播加入/接收预热），不计入错误统计。</summary>
    public long StartupContinuityGaps { get; init; }
    /// <summary>启动预热阶段被忽略的错误/警告总数（包含连续计数缺口），不计入错误统计。</summary>
    public long StartupAnomalies { get; init; }
    public long PacketCount { get; init; }
    public long BytesScanned { get; init; }
    public double BitrateKbps { get; init; }
    public string? Video { get; init; }
    public string? Audio { get; init; }
    public TsStreamTrack[] VideoTracks { get; init; } = [];
    public TsStreamTrack[] AudioTracks { get; init; } = [];
    public int PidCount { get; init; }
    public string? LastEvent { get; init; }
    /// <summary>最早的若干异常事件（含相对录制开始的 0-based 时刻），便于定位几分几秒出错。</summary>
    public string[] AnomalyEvents { get; init; } = [];
}
