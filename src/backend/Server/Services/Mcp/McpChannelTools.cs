using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpChannelTools(
    ConfigurationService configuration,
    ChannelManagementService channelManagement,
    ChannelProbeService probe)
{
    [McpServerTool(Name = "list_channels", ReadOnly = true, Idempotent = true)]
    [Description("列出频道（ID、名称、分组、来源地址，凭证已隐藏）。可选用 query 按名称/地址搜索，或 group 按分组筛选。")]
    public string ListChannels(
        [Description("可选，按频道名称或地址模糊搜索")] string? query = null,
        [Description("可选，按分组名称模糊筛选")] string? group = null)
    {
        IEnumerable<ChannelConfig> channels = configuration.GetChannels();
        if (!string.IsNullOrWhiteSpace(query))
        {
            var keyword = query.Trim();
            channels = channels.Where(channel =>
                channel.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                McpToolFormatting.SanitizeUrl(channel.Url).Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                channel.Id.ToString().Equals(keyword, StringComparison.Ordinal));
        }
        if (!string.IsNullOrWhiteSpace(group))
        {
            var keyword = group.Trim();
            channels = channels.Where(channel =>
                channel.Group?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true);
        }

        var list = channels.OrderBy(channel => channel.Id).ToList();
        if (list.Count == 0)
        {
            return "没有匹配的频道。";
        }

        const int limit = 200;
        var builder = new StringBuilder();
        builder.AppendLine($"共 {list.Count} 个频道" + (list.Count > limit ? $"，仅显示前 {limit} 个：" : "："));
        foreach (var channel in list.Take(limit))
        {
            builder.AppendLine(FormatChannel(channel));
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "create_channel", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("新增频道并返回分配到的频道 ID。频道地址支持 RTSP、udpxy HTTP、rtp://、udp:// 和 HLS 等格式。")]
    public string CreateChannel(
        [Description("频道名称")] string name,
        [Description("频道地址")] string url,
        [Description("可选，频道分组名称")] string? group = null)
    {
        var trimmedName = name?.Trim() ?? string.Empty;
        var trimmedUrl = url?.Trim() ?? string.Empty;
        if (trimmedName.Length == 0 || trimmedUrl.Length == 0)
        {
            throw new McpException("频道名称和地址不能为空");
        }

        var created = channelManagement.Add(new ChannelConfig
        {
            Name = trimmedName,
            Url = trimmedUrl,
            Group = string.IsNullOrWhiteSpace(group) ? null : group.Trim()
        });
        return "频道已创建：\n" + FormatChannel(created);
    }

    [McpServerTool(Name = "update_channel", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("修改频道名称、地址或分组；只更新传入的字段。地址变化会清理旧的检测、模拟录制和播放状态。")]
    public string UpdateChannel(
        [Description("频道 ID")] int id,
        [Description("可选，新的频道名称")] string? name = null,
        [Description("可选，新的频道地址")] string? url = null,
        [Description("可选，新的分组名称；传空字符串可清除分组")] string? group = null,
        [Description("可选，设为 true 清除分组")] bool? clearGroup = null)
    {
        if (name is null && url is null && group is null && clearGroup != true)
        {
            throw new McpException("至少提供 name、url、group 或 clearGroup 之一");
        }

        var existing = configuration.GetChannels().FirstOrDefault(channel => channel.Id == id);
        if (existing is null)
        {
            throw new McpException($"频道 {id} 不存在");
        }

        var newName = existing.Name;
        if (name is not null)
        {
            newName = name.Trim();
            if (newName.Length == 0)
            {
                throw new McpException("频道名称不能为空");
            }
        }

        var newUrl = existing.Url;
        if (url is not null)
        {
            newUrl = url.Trim();
            if (newUrl.Length == 0)
            {
                throw new McpException("频道地址不能为空");
            }
        }

        var newGroup = existing.Group;
        if (clearGroup == true)
        {
            newGroup = null;
        }
        else if (group is not null)
        {
            newGroup = string.IsNullOrWhiteSpace(group) ? null : group.Trim();
        }

        var updated = channelManagement.Update(id, existing with { Name = newName, Url = newUrl, Group = newGroup });
        if (updated is null)
        {
            throw new McpException($"频道 {id} 不存在");
        }
        return "频道已更新：\n" + FormatChannel(updated);
    }

    [McpServerTool(Name = "delete_channel", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("删除频道配置及其检测/模拟录制/播放状态；已有任务和录像记录不受影响。")]
    public string DeleteChannel([Description("频道 ID")] int id)
    {
        if (!channelManagement.Delete(id))
        {
            throw new McpException($"频道 {id} 不存在");
        }
        return $"频道 {id} 已删除。";
    }

    [McpServerTool(Name = "probe_channel", ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("检测单个频道的可访问性、音视频编码、分辨率和实时码率。约需 5 秒。")]
    public async Task<string> ProbeChannelAsync(
        [Description("频道 ID")] int channelId,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<ChannelProbeResult> results;
        try
        {
            results = await probe.ProbeAsync([channelId], 1, 0, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }

        var result = results.FirstOrDefault(item => item.ChannelId == channelId);
        if (result is null)
        {
            throw new McpException($"频道 {channelId} 不存在");
        }

        return FormatResult(result);
    }

    private static string FormatChannel(ChannelConfig channel)
    {
        var builder = new StringBuilder();
        builder.Append($"[{channel.Id}] {channel.Name}");
        if (!string.IsNullOrEmpty(channel.Group)) builder.Append($"（{channel.Group}）");
        builder.Append($" {McpToolFormatting.SanitizeUrl(channel.Url)}");
        return builder.ToString();
    }

    private static string FormatResult(ChannelProbeResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"频道 #{result.ChannelId}: {(result.Accessible ? "可访问" : "不可访问")}（{result.ElapsedSeconds:0.#} 秒，尝试 {result.Attempts} 次）");
        if (!string.IsNullOrEmpty(result.ErrorMessage)) builder.AppendLine($"错误: {result.ErrorMessage}");
        if (result.VideoTracks.Length > 0)
        {
            builder.AppendLine("视频轨: " + string.Join("; ", result.VideoTracks.Select(track => $"PID {track.Pid} {track.Label}")));
        }
        if (result.AudioTracks.Length > 0)
        {
            builder.AppendLine("音频轨: " + string.Join("; ", result.AudioTracks.Select(track => $"PID {track.Pid} {track.Label}")));
        }
        if (!string.IsNullOrEmpty(result.Resolution)) builder.AppendLine($"分辨率: {result.Resolution}");
        if (result.BitrateKbps is { } bitrate) builder.AppendLine($"码率: {bitrate:0.#} kbps");
        if (result.VideoBitrateKbps is { } videoBitrate) builder.AppendLine($"视频码率: {videoBitrate:0.#} kbps");
        if (result.AudioBitrateKbps is { } audioBitrate) builder.AppendLine($"音频码率: {audioBitrate:0.#} kbps");
        if (!string.IsNullOrEmpty(result.TsVerdict))
        {
            builder.AppendLine($"TS 检测: {result.TsVerdict}（错误 {result.ErrorCount}，警告 {result.WarningCount}）");
        }
        return builder.ToString().TrimEnd();
    }
}
