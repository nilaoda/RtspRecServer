using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpConfigTools(ConfigurationService configuration)
{
    [McpServerTool(Name = "get_config", ReadOnly = true, Idempotent = true)]
    [Description("读取当前服务配置（不包含密码和签名密钥明文）：站点、时区、端口/地址、路径、并发、EPG 等设置。")]
    public string GetConfig() => FormatConfig(configuration.GetAppConfigView());

    [McpServerTool(Name = "update_config", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("修改服务配置，只更新传入的字段并保存到 recsettings.json。端口和监听地址修改需重启服务生效；修改用户名、密码或认证开关会吊销全部 MCP 令牌（包括当前令牌）。")]
    public string UpdateConfig(
        [Description("可选，网站名称，最多 40 字符")] string? siteName = null,
        [Description("可选，业务时区 IANA 名称，如 Asia/Shanghai")] string? timeZone = null,
        [Description("可选，华为平台回放时区偏移小时，-14 到 14")] int? huaweiTimeOffsetHours = null,
        [Description("可选，中兴平台回放时区偏移小时，-14 到 14")] int? zteTimeOffsetHours = null,
        [Description("可选，Web 监听端口，1-65535，修改后需重启")] int? port = null,
        [Description("可选，录像保存目录")] string? recordPath = null,
        [Description("可选，监听地址列表，多个用逗号分隔，如 0.0.0.0 或 127.0.0.1,::1，修改后需重启")] string? host = null,
        [Description("可选，是否启用访问认证；切换会吊销全部 MCP 令牌")] bool? useAuth = null,
        [Description("可选，网页管理用户名；修改会吊销全部 MCP 令牌")] string? username = null,
        [Description("可选，新的管理密码；留空表示不修改，修改会吊销全部 MCP 令牌")] string? password = null,
        [Description("可选，最大并发收流数，大于 0")] int? maxRecordingTasks = null,
        [Description("可选，最大同时写盘任务数，0 表示自动")] int? maxRecordingWriters = null,
        [Description("可选，录制失败自动重试次数，0-5")] int? maxAutoRetries = null,
        [Description("可选，HLS 回放分片并发数，1-8")] int? hlsPlaybackConcurrency = null,
        [Description("可选，RTSP 封装方式：MP2T/TCP 或 MP2T/RTP/TCP")] string? recordingTransport = null,
        [Description("可选，允许延长录制中的 RTSP 回放")] bool? allowRtspPlaybackExtension = null,
        [Description("可选，优先直接录制 RTSP 直播")] bool? preferRtspLiveRecording = null,
        [Description("可选，是否在录像旁写入同名 .log 日志")] bool? writeRecordingLog = null,
        [Description("可选，实时错误日志内存上限（100-50000 条）")] int? taskErrorLogMaxEntries = null,
        [Description("可选，EPG XMLTV 地址")] string? epgUrl = null,
        [Description("可选，EPG 自动刷新基准时间，格式 HH:mm")] string? epgUpdateTime = null,
        [Description("可选，EPG 自动刷新间隔小时，1-24")] int? epgRefreshIntervalHours = null,
        [Description("可选，EPG 缓存时长小时，1-720")] int? epgCacheDurationHours = null)
    {
        password = string.IsNullOrEmpty(password) ? null : password;
        if (siteName is null && timeZone is null && huaweiTimeOffsetHours is null && zteTimeOffsetHours is null &&
            port is null && recordPath is null && host is null && useAuth is null && username is null &&
            password is null && maxRecordingTasks is null &&
            maxRecordingWriters is null && maxAutoRetries is null && hlsPlaybackConcurrency is null &&
            recordingTransport is null && allowRtspPlaybackExtension is null && preferRtspLiveRecording is null &&
            writeRecordingLog is null && taskErrorLogMaxEntries is null && epgUrl is null && epgUpdateTime is null &&
            epgRefreshIntervalHours is null && epgCacheDurationHours is null)
        {
            throw new McpException("至少提供一个要修改的配置项");
        }

        string[]? parsedHost = null;
        if (host is not null)
        {
            parsedHost = host.Split([',', '，', ' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parsedHost.Length == 0)
            {
                throw new McpException("监听地址不能为空");
            }
        }

        EpgConfigUpdate? epg = null;
        if (epgUrl is not null || epgUpdateTime is not null || epgRefreshIntervalHours is not null || epgCacheDurationHours is not null)
        {
            epg = new EpgConfigUpdate
            {
                Url = epgUrl,
                UpdateTime = epgUpdateTime,
                RefreshIntervalHours = epgRefreshIntervalHours,
                CacheDurationHours = epgCacheDurationHours
            };
        }

        var request = new AppConfigUpdateRequest
        {
            SiteName = siteName,
            TimeZone = timeZone,
            HuaweiTimeOffsetHours = huaweiTimeOffsetHours,
            ZteTimeOffsetHours = zteTimeOffsetHours,
            Port = port,
            RecordPath = recordPath,
            Host = parsedHost,
            UseAuth = useAuth,
            Username = username,
            Password = password,
            MaxRecordingTasks = maxRecordingTasks,
            MaxRecordingWriters = maxRecordingWriters,
            MaxAutoRetries = maxAutoRetries,
            HlsPlaybackConcurrency = hlsPlaybackConcurrency,
            RecordingTransport = recordingTransport,
            AllowRtspPlaybackExtension = allowRtspPlaybackExtension,
            PreferRtspLiveRecording = preferRtspLiveRecording,
            WriteRecordingLog = writeRecordingLog,
            TaskErrorLogMaxEntries = taskErrorLogMaxEntries,
            Epg = epg
        };

        try
        {
            configuration.UpdateAppConfig(request);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }

        var view = configuration.GetAppConfigView();
        var builder = new StringBuilder();
        builder.AppendLine("配置已更新：");
        builder.Append(FormatConfig(view));
        if (view.RestartRequiredFields.Length > 0)
        {
            builder.AppendLine();
            builder.Append("注意：端口或监听地址已修改，需要重启服务才能生效。");
        }
        return builder.ToString().TrimEnd();
    }

    private static string FormatConfig(AppConfigView config)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"站点名称: {config.SiteName}");
        builder.AppendLine($"业务时区: {config.TimeZone}");
        builder.AppendLine($"监听端口: {config.Port}");
        builder.AppendLine($"监听地址: {(config.Host.Length > 0 ? string.Join(", ", config.Host) : "(空)")}");
        builder.AppendLine($"录像目录: {config.RecordPath}");
        builder.AppendLine($"访问认证: {(config.UseAuth ? "启用" : "未启用")}（用户名 {config.Username}，密码{(config.HasPassword ? "已设置" : "未设置")}）");
        builder.AppendLine($"MCP 签名密钥: {(config.HasMcpSigningKey ? "已生成" : "未生成")}");
        builder.AppendLine($"最大并发收流数: {config.MaxRecordingTasks}，最大同时写盘任务数: {config.MaxRecordingWriters}（0=自动）");
        builder.AppendLine($"失败自动重试次数: {config.MaxAutoRetries}，HLS 分片并发数: {config.HlsPlaybackConcurrency}");
        builder.AppendLine($"RTSP 封装: {config.RecordingTransport}，优先直录 RTSP 直播: {(config.PreferRtspLiveRecording ? "是" : "否")}，允许延长 RTSP 回放: {(config.AllowRtspPlaybackExtension ? "是" : "否")}");
        builder.AppendLine($"串流日志: {(config.WriteRecordingLog ? "写入" : "不写入")}，实时错误日志上限: {config.TaskErrorLogMaxEntries} 条");
        builder.AppendLine($"华为/中兴回放时区偏移: {config.HuaweiTimeOffsetHours} / {config.ZteTimeOffsetHours} 小时");
        builder.AppendLine($"EPG: 地址 {config.Epg.Url}，刷新基准 {config.Epg.UpdateTime}，间隔 {config.Epg.RefreshIntervalHours} 小时，缓存 {config.Epg.CacheDurationHours} 小时");
        if (config.RestartRequiredFields.Length > 0)
        {
            builder.Append($"需重启生效的已修改字段: {string.Join(", ", config.RestartRequiredFields)}");
        }
        return builder.ToString().TrimEnd();
    }
}
