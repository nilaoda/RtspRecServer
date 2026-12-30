namespace RtspRecServer.Shared;

public sealed record AppConfig
{
    /// <summary>站点名称，用于区分同一局域网内的多个部署</summary>
    public string SiteName { get; init; } = "RTSP Hub";
    /// <summary>业务时区（IANA），用于文件名和定时规则</summary>
    public string TimeZone { get; init; } = "Asia/Shanghai";
    /// <summary>华为平台回放源的 UTC 偏移（小时）</summary>
    public int HuaweiTimeOffsetHours { get; init; } = 8;
    /// <summary>中兴平台回放源的 UTC 偏移（小时）</summary>
    public int ZteTimeOffsetHours { get; init; }
    public int Port { get; init; } = 8080;
    public string RecordPath { get; init; } = "./records";
    public string[] Host { get; init; } = ["0.0.0.0"];
    public HttpsConfig Https { get; init; } = new();
    public bool UseAuth { get; init; }
    public string Username { get; init; } = "admin";
    public string Password { get; init; } = "admin";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaybackSigningKey { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? McpSigningKey { get; init; }
    public int MaxRecordingTasks { get; init; } = 5;
    public int MaxRecordingWriters { get; init; }
    /// <summary>录制失败后的最大自动重试次数，0 表示关闭。</summary>
    public int MaxAutoRetries { get; init; }
    public int HlsPlaybackConcurrency { get; init; } = 2;
    public string RecordingTransport { get; init; } = "MP2T/TCP";
    public bool AllowRtspPlaybackExtension { get; init; }
    public bool PreferRtspLiveRecording { get; init; }
    public bool WriteRecordingLog { get; init; } = true;
    /// <summary>实时错误日志的内存环形缓冲上限（条）</summary>
    public int TaskErrorLogMaxEntries { get; init; } = 10_000;
    public EpgConfig Epg { get; init; } = new();
}

public sealed record EpgConfig
{
    public string Url { get; init; } = "https://epg.zsdc.eu.org/t.xml";
    public string UpdateTime { get; init; } = "08:00";
    public int RefreshIntervalHours { get; init; } = 24;
    public int CacheDurationHours { get; init; } = 24;
}

public sealed record EpgConfigUpdate
{
    public string? Url { get; init; }
    public string? UpdateTime { get; init; }
    public int? RefreshIntervalHours { get; init; }
    public int? CacheDurationHours { get; init; }
}

public sealed record HttpsConfig
{
    public bool Enabled { get; init; }
    public int Port { get; init; } = 8443;
}

public sealed record HttpsConfigUpdate
{
    public bool? Enabled { get; init; }
    public int? Port { get; init; }
}

/// <summary>全量配置更新请求；字段为 null 表示保持原值（密码为空表示不修改）。</summary>
public sealed record AppConfigUpdateRequest
{
    public string? SiteName { get; init; }
    public string? TimeZone { get; init; }
    public int? HuaweiTimeOffsetHours { get; init; }
    public int? ZteTimeOffsetHours { get; init; }
    public int? Port { get; init; }
    public string? RecordPath { get; init; }
    public string[]? Host { get; init; }
    public HttpsConfigUpdate? Https { get; init; }
    public bool? UseAuth { get; init; }
    public string? Username { get; init; }
    public string? Password { get; init; }
    public int? MaxRecordingTasks { get; init; }
    public int? MaxRecordingWriters { get; init; }
    public int? MaxAutoRetries { get; init; }
    public int? HlsPlaybackConcurrency { get; init; }
    public string? RecordingTransport { get; init; }
    public bool? AllowRtspPlaybackExtension { get; init; }
    public bool? PreferRtspLiveRecording { get; init; }
    public bool? WriteRecordingLog { get; init; }
    public int? TaskErrorLogMaxEntries { get; init; }
    public EpgConfigUpdate? Epg { get; init; }
}

/// <summary>暴露给前端的配置视图；不返回明文密码，并附带需要重启才能生效的字段。</summary>
public sealed record AppConfigView
{
    public string SiteName { get; init; } = string.Empty;
    public string TimeZone { get; init; } = string.Empty;
    public int HuaweiTimeOffsetHours { get; init; }
    public int ZteTimeOffsetHours { get; init; }
    public int Port { get; init; }
    public string RecordPath { get; init; } = string.Empty;
    public string[] Host { get; init; } = [];
    public HttpsConfig Https { get; init; } = new();
    public bool UseAuth { get; init; }
    public string Username { get; init; } = string.Empty;
    public bool HasPassword { get; init; }
    public bool HasMcpSigningKey { get; init; }
    public int MaxRecordingTasks { get; init; }
    public int MaxRecordingWriters { get; init; }
    public int MaxAutoRetries { get; init; }
    public int HlsPlaybackConcurrency { get; init; }
    public string RecordingTransport { get; init; } = string.Empty;
    public bool AllowRtspPlaybackExtension { get; init; }
    public bool PreferRtspLiveRecording { get; init; }
    public bool WriteRecordingLog { get; init; }
    public int TaskErrorLogMaxEntries { get; init; }
    public EpgConfig Epg { get; init; } = new();
    public string[] RestartRequiredFields { get; init; } = [];
}