namespace RtspRecServer.Shared;

public sealed record MulticastScanRequest
{
    /// <summary>接收组播使用的本机网卡地址；为空时使用系统默认路由。</summary>
    public string? LocalAddress { get; init; }
    /// <summary>template 或 range。</summary>
    public string AddressMode { get; init; } = "template";
    public string? StartAddress { get; init; }
    public string? EndAddress { get; init; }
    /// <summary>例如 239.1.{1-254}.1，支持第三、第四段范围。</summary>
    public string? AddressTemplate { get; init; }
    /// <summary>端口列表，例如 5000,5140,8000-8010。</summary>
    public string Ports { get; init; } = "5000";
    public int DurationSeconds { get; init; } = 3;
    public int Concurrency { get; init; } = 8;
    public bool SkipExisting { get; init; } = true;
}

public sealed record MulticastScanInterface
{
    public string Name { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string? Description { get; init; }
}

public sealed record MulticastScanResult
{
    public string Id { get; init; } = string.Empty;
    public string GroupAddress { get; init; } = string.Empty;
    public int Port { get; init; }
    /// <summary>rtp 或 udp。</summary>
    public string Protocol { get; init; } = "udp";
    public string Url { get; init; } = string.Empty;
    public string? ServiceName { get; init; }
    public string? ProviderName { get; init; }
    public int? ProgramNumber { get; init; }
    public string? Resolution { get; init; }
    public double? BitrateKbps { get; init; }
    public double? VideoBitrateKbps { get; init; }
    public double? AudioBitrateKbps { get; init; }
    public TsStreamTrack[] VideoTracks { get; init; } = [];
    public TsStreamTrack[] AudioTracks { get; init; } = [];
    public string TsVerdict { get; init; } = "unknown";
    public int ErrorCount { get; init; }
    public int WarningCount { get; init; }
    public long PacketCount { get; init; }
    public double ElapsedSeconds { get; init; }
    public DateTimeOffset FoundAt { get; init; }
    public int? ExistingChannelId { get; init; }
    public string? ExistingChannelName { get; init; }
}

public sealed record MulticastScanSnapshot
{
    public string Status { get; init; } = "idle";
    public Guid? ScanId { get; init; }
    public MulticastScanRequest? Request { get; init; }
    public int TotalTargets { get; init; }
    public int CompletedTargets { get; init; }
    public int ActiveTargets { get; init; }
    public int SkippedExisting { get; init; }
    public int FoundCount { get; init; }
    public bool Stopping { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public double ElapsedSeconds { get; init; }
    public string? ErrorMessage { get; init; }
    public List<MulticastScanResult> Results { get; init; } = [];
}
