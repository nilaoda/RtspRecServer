using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpEpgTools(IEpgService epgService, ConfigurationService configuration)
{
    [McpServerTool(Name = "list_epg_channels", ReadOnly = true, Idempotent = true)]
    [Description("列出 EPG 节目表中的频道（与录制频道列表不同）。可按频道名称或分类过滤。")]
    public async Task<string> ListEpgChannelsAsync(
        [Description("可选，按频道名称或分类模糊搜索")] string? query = null,
        CancellationToken cancellationToken = default)
    {
        var channels = await epgService.GetChannelsAsync();
        if (channels.Count == 0)
        {
            return "EPG 暂无频道数据，可先调用 refresh_epg 刷新。";
        }

        IEnumerable<EpgChannel> filtered = channels;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var keyword = query.Trim();
            filtered = filtered.Where(channel =>
                channel.Name?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
                channel.Id?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
                channel.Categories?.Any(category => category?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true) == true);
        }

        var list = filtered.ToList();
        if (list.Count == 0)
        {
            return "没有匹配的 EPG 频道。";
        }

        const int limit = 200;
        var builder = new StringBuilder();
        builder.AppendLine($"EPG 频道共 {list.Count} 个" + (list.Count > limit ? $"，仅显示前 {limit} 个：" : "："));
        foreach (var channel in list.Take(limit))
        {
            builder.Append($"{channel.Id} | {channel.Name}");
            if (channel.Categories is { Count: > 0 }) builder.Append($" | {string.Join("/", channel.Categories)}");
            builder.AppendLine();
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "search_epg_programs", ReadOnly = true, Idempotent = true)]
    [Description("按关键词或频道搜索 EPG 节目。默认从当前时间起 24 小时内；时间使用 ISO 8601，未带时区偏移按业务时区解释。节目频道与录制频道不是同一套 ID，预约录制前请用 list_channels 找到对应录制频道。")]
    public async Task<string> SearchEpgProgramsAsync(
        [Description("可选，按节目标题或副标题模糊搜索")] string? query = null,
        [Description("可选，EPG 频道 ID")] string? channelId = null,
        [Description("可选，起始时间；默认当前时间")] string? from = null,
        [Description("可选，截止时间；默认起始时间后 24 小时")] string? to = null,
        [Description("可选，最多返回条数，默认 20，最大 100")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var timeZone = configuration.GetTimeZone();
        DateTimeOffset fromTime;
        DateTimeOffset toTime;
        try
        {
            fromTime = string.IsNullOrWhiteSpace(from)
                ? DateTimeOffset.UtcNow
                : McpToolFormatting.ParseTime(from, timeZone, nameof(from));
            toTime = string.IsNullOrWhiteSpace(to)
                ? fromTime.AddDays(1)
                : McpToolFormatting.ParseTime(to, timeZone, nameof(to));
        }
        catch (InvalidOperationException ex)
        {
            throw new McpException(ex.Message);
        }

        if (toTime <= fromTime)
        {
            throw new McpException("to 必须晚于 from");
        }

        var keywordText = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var channels = await epgService.GetChannelsAsync();
        var channelNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var channel in channels)
        {
            channelNames.TryAdd(channel.Id, channel.Name);
        }
        IEnumerable<EpgChannelWithPrograms> sources;
        if (!string.IsNullOrWhiteSpace(channelId))
        {
            var id = channelId.Trim();
            var programs = await epgService.GetChannelProgramsAsync(id);
            if (programs.Count == 0 && !channelNames.ContainsKey(id))
            {
                return $"没有找到 EPG 频道 {id} 的节目。";
            }
            var channel = channels.FirstOrDefault(item => item.Id == id) ?? new EpgChannel { Id = id, Name = id };
            sources = [new EpgChannelWithPrograms { Channel = channel, Programs = programs }];
        }
        else
        {
            sources = await epgService.GetAllChannelProgramsAsync();
        }

        var matches = new List<(DateTimeOffset Start, DateTimeOffset End, string ChannelId, string ChannelName, EpgProgram Program)>();
        foreach (var source in sources)
        {
            channelNames.TryGetValue(source.Channel.Id, out var name);
            foreach (var program in source.Programs)
            {
                if (keywordText is not null &&
                    !(program.Title?.Contains(keywordText, StringComparison.OrdinalIgnoreCase) == true ||
                      program.SubTitle?.Contains(keywordText, StringComparison.OrdinalIgnoreCase) == true))
                {
                    continue;
                }

                var start = ToOffset(program.StartTime, timeZone);
                var end = ToOffset(program.EndTime, timeZone);
                if (end <= fromTime || start >= toTime)
                {
                    continue;
                }
                matches.Add((start, end, source.Channel.Id, name ?? source.Channel.Name, program));
            }
        }

        if (matches.Count == 0)
        {
            return "指定时间范围内没有匹配的 EPG 节目。";
        }

        var take = Math.Clamp(limit ?? 20, 1, 100);
        var ordered = matches.OrderBy(item => item.Start).ThenBy(item => item.ChannelName, StringComparer.Ordinal).ToList();
        var builder = new StringBuilder();
        builder.AppendLine($"匹配 {ordered.Count} 个节目" + (ordered.Count > take ? $"，仅显示前 {take} 个：" : "："));
        foreach (var item in ordered.Take(take))
        {
            builder.Append($"[{item.ChannelName}] {McpToolFormatting.FormatTime(item.Start, timeZone)} ~ {McpToolFormatting.FormatTime(item.End, timeZone)} | {item.Program.Title}");
            if (!string.IsNullOrWhiteSpace(item.Program.SubTitle)) builder.Append($" / {item.Program.SubTitle}");
            if (!string.IsNullOrWhiteSpace(item.Program.Category)) builder.Append($" | {item.Program.Category}");
            builder.AppendLine();
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "get_current_programs", ReadOnly = true, Idempotent = true)]
    [Description("获取各 EPG 频道正在播放的节目及进度。可按频道名或节目名过滤。")]
    public async Task<string> GetCurrentProgramsAsync(
        [Description("可选，按频道名或节目名模糊搜索")] string? query = null,
        CancellationToken cancellationToken = default)
    {
        var programs = await epgService.GetCurrentProgramsAsync();
        IEnumerable<CurrentProgramInfo> filtered = programs;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var keyword = query.Trim();
            filtered = filtered.Where(item =>
                item.Channel?.Name?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true ||
                item.CurrentProgram?.Title?.Contains(keyword, StringComparison.OrdinalIgnoreCase) == true);
        }

        var list = filtered.ToList();
        if (list.Count == 0)
        {
            return "当前没有匹配的正在播放节目。";
        }

        const int limit = 100;
        var builder = new StringBuilder();
        builder.AppendLine($"当前节目 {list.Count} 个" + (list.Count > limit ? $"，仅显示前 {limit} 个：" : "："));
        foreach (var item in list.Take(limit))
        {
            builder.Append($"[{item.Channel.Name}] {item.CurrentProgram.Title} | 进度 {item.Progress:0.#}% | 剩余 {item.RemainingMinutes} 分钟");
            if (!string.IsNullOrWhiteSpace(item.CurrentProgram.SubTitle)) builder.Append($" / {item.CurrentProgram.SubTitle}");
            builder.AppendLine();
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "refresh_epg", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = true)]
    [Description("立即刷新 EPG 节目表数据。可能耗时数秒到数十秒。")]
    public async Task<string> RefreshEpgAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await epgService.RefreshEpgDataAsync(cancellationToken);
            return "EPG 数据刷新完成。";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new McpException($"EPG 刷新失败：{ex.Message}");
        }
    }

    private static DateTimeOffset ToOffset(DateTime value, TimeZoneInfo businessTimeZone) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value),
        _ => new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(value, businessTimeZone))
    };
}
