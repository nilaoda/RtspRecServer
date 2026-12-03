namespace RtspRecServer.Shared;

public sealed record SystemStatus
{
    public string Version { get; init; } = string.Empty;
    /// <summary>GitHub 最新发布版本；检测失败或尚未检测时为 null</summary>
    public string? LatestVersion { get; init; }
    /// <summary>是否存在比当前版本更新的发布</summary>
    public bool UpdateAvailable { get; init; }
    public string CurrentUser { get; init; } = string.Empty;
    public DateTimeOffset SystemTime { get; init; }
    public DiskStatus Disk { get; init; } = new();
}
