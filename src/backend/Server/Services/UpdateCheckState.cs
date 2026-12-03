namespace RtspRecServer.Server.Services;

public sealed record UpdateCheckSnapshot(string? LatestVersion, bool UpdateAvailable);

/// <summary>
/// 保存最近一次更新检测结果，供系统状态接口和 WebSocket 推送读取。
/// </summary>
public sealed class UpdateCheckState
{
    private volatile UpdateCheckSnapshot _snapshot = new(null, false);

    public UpdateCheckSnapshot Snapshot() => _snapshot;

    public void Update(string? latestVersion, bool updateAvailable)
    {
        _snapshot = new UpdateCheckSnapshot(latestVersion, updateAvailable);
    }
}
