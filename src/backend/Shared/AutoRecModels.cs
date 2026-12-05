namespace RtspRecServer.Shared;

/// <summary>自动录制规则中一条 EPG 频道绑定：一个 EPG 频道可对应多个录制源。</summary>
public sealed record AutoRecBinding
{
    public string EpgChannelId { get; init; } = string.Empty;
    public string EpgChannelName { get; init; } = string.Empty;
    public int[] ChannelIds { get; init; } = [];
}

/// <summary>按 EPG 节目关键词自动创建录制任务，并跟随节目表时间变化。</summary>
public sealed record AutoRecRule
{
    public long Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string[] Keywords { get; init; } = [];
    public AutoRecBinding[] Bindings { get; init; } = [];
    public int PreOffsetMinutes { get; init; }
    public int PostOffsetMinutes { get; init; }
    public bool Enabled { get; init; } = true;
    public int LookAheadDays { get; init; } = 3;

    // 用户删除过的节目/源组合，避免下一轮扫描又自动建回来
    public string[] SuppressedProgramKeys { get; init; } = [];
    public DateTimeOffset? LastSyncAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record AutoRecRuleUpsertRequest
{
    public string Name { get; init; } = string.Empty;
    public string[] Keywords { get; init; } = [];
    public AutoRecBinding[] Bindings { get; init; } = [];
    public int PreOffsetMinutes { get; init; }
    public int PostOffsetMinutes { get; init; }
    public bool Enabled { get; init; } = true;
}
