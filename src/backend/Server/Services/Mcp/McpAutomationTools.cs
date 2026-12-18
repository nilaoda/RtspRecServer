using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpAutomationTools(AutoRecService autoRecService, RecordingTimerService timerService)
{
    private static readonly string[] WeekdayNames = ["周一", "周二", "周三", "周四", "周五", "周六", "周日"];

    [McpServerTool(Name = "list_autorec_rules", ReadOnly = true, Idempotent = true)]
    [Description("列出自动录制规则（按 EPG 节目标题/副标题关键词创建任务）。")]
    public string ListAutoRecRules()
    {
        var rules = autoRecService.GetAll();
        if (rules.Count == 0)
        {
            return "没有自动录制规则。";
        }

        var builder = new StringBuilder();
        builder.AppendLine($"自动录制规则共 {rules.Count} 条：");
        foreach (var rule in rules)
        {
            builder.AppendLine(FormatRule(rule));
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "create_autorec_rule", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("创建自动录制规则。bindingsJson 为 JSON 数组，元素形如 {\"epgChannelId\":\"CCTV1\",\"epgChannelName\":\"CCTV-1\",\"channelIds\":[10]}，频道 ID 可通过 list_channels 查询、EPG 频道 ID 可通过 list_epg_channels 查询。")]
    public string CreateAutoRecRule(
        [Description("规则名称")] string name,
        [Description("节目关键词列表，匹配标题/副标题；多个关键词用逗号、分号或换行分隔")] string keywords,
        [Description("EPG 频道与录制源绑定 JSON 数组")] string bindingsJson,
        [Description("可选，开始前余量分钟，0-1440，默认 0")] int? preOffsetMinutes = null,
        [Description("可选，结束后余量分钟，0-1440，默认 0")] int? postOffsetMinutes = null,
        [Description("可选，是否启用，默认 true")] bool? enabled = null)
    {
        var request = new AutoRecRuleUpsertRequest
        {
            Name = name,
            Keywords = ParseKeywords(keywords),
            Bindings = ParseAutoRecBindings(bindingsJson),
            PreOffsetMinutes = preOffsetMinutes ?? 0,
            PostOffsetMinutes = postOffsetMinutes ?? 0,
            Enabled = enabled ?? true
        };

        try
        {
            var created = autoRecService.Create(request);
            return "自动录制规则已创建：\n" + FormatRule(created);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "update_autorec_rule", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("修改自动录制规则；只更新传入的字段。keywords 和 bindingsJson 传了就整体替换。")]
    public string UpdateAutoRecRule(
        [Description("规则 ID")] long id,
        [Description("可选，新的规则名称")] string? name = null,
        [Description("可选，新的节目关键词列表，多个用逗号、分号或换行分隔（整体替换）")] string? keywords = null,
        [Description("可选，新的绑定 JSON 数组（整体替换）")] string? bindingsJson = null,
        [Description("可选，开始前余量分钟，0-1440")] int? preOffsetMinutes = null,
        [Description("可选，结束后余量分钟，0-1440")] int? postOffsetMinutes = null,
        [Description("可选，是否启用")] bool? enabled = null)
    {
        if (name is null && keywords is null && bindingsJson is null &&
            preOffsetMinutes is null && postOffsetMinutes is null && enabled is null)
        {
            throw new McpException("至少提供一个要修改的字段");
        }

        var existing = autoRecService.GetAll().FirstOrDefault(rule => rule.Id == id);
        if (existing is null)
        {
            throw new McpException($"自动录制规则 {id} 不存在");
        }

        var request = new AutoRecRuleUpsertRequest
        {
            Name = name ?? existing.Name,
            Keywords = keywords is null ? existing.Keywords : ParseKeywords(keywords),
            Bindings = bindingsJson is null ? existing.Bindings : ParseAutoRecBindings(bindingsJson),
            PreOffsetMinutes = preOffsetMinutes ?? existing.PreOffsetMinutes,
            PostOffsetMinutes = postOffsetMinutes ?? existing.PostOffsetMinutes,
            Enabled = enabled ?? existing.Enabled
        };

        try
        {
            var updated = autoRecService.Update(id, request);
            if (updated is null)
            {
                throw new McpException($"自动录制规则 {id} 不存在");
            }
            return "自动录制规则已更新：\n" + FormatRule(updated);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_autorec_rule", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("删除自动录制规则，并清理该规则尚未开始的待录任务。")]
    public string DeleteAutoRecRule([Description("规则 ID")] long id)
    {
        if (!autoRecService.Delete(id))
        {
            throw new McpException($"自动录制规则 {id} 不存在");
        }
        return $"自动录制规则 {id} 已删除。";
    }

    [McpServerTool(Name = "sync_autorec", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("立即按当前 EPG 扫描并同步所有启用的自动录制规则（创建、改期或清理自动任务）。")]
    public async Task<string> SyncAutoRecAsync(CancellationToken cancellationToken = default)
    {
        await autoRecService.ScanAndSyncAsync(DateTimeOffset.UtcNow, cancellationToken);
        return "自动录制规则已同步。";
    }

    [McpServerTool(Name = "list_timers", ReadOnly = true, Idempotent = true)]
    [Description("列出按每周重复时间窗口生成录制任务的定时规则。")]
    public string ListTimers()
    {
        var timers = timerService.GetAll();
        if (timers.Count == 0)
        {
            return "没有定时录制规则。";
        }

        var builder = new StringBuilder();
        builder.AppendLine($"定时录制规则共 {timers.Count} 条：");
        foreach (var timer in timers)
        {
            builder.AppendLine(FormatTimer(timer));
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "create_timer", ReadOnly = false, Destructive = false, Idempotent = false)]
    [Description("创建定时录制规则。时间格式 HH:mm；结束时间早于开始时间表示跨午夜窗口（如 23:30-01:00）。")]
    public string CreateTimer(
        [Description("规则名称")] string name,
        [Description("录制频道 ID，可通过 list_channels 查询")] int channelId,
        [Description("开始时间 HH:mm")] string startTime,
        [Description("结束时间 HH:mm")] string endTime,
        [Description("每周生效日，1=周一 … 7=周日，多个用逗号分隔，例如 1,2,3,4,5")] string weekdays,
        [Description("可选，开始前余量分钟，0-1440，默认 0")] int? preOffsetMinutes = null,
        [Description("可选，结束后余量分钟，0-1440，默认 0")] int? postOffsetMinutes = null,
        [Description("可选，生效开始日期 yyyy-MM-dd")] string? startDate = null,
        [Description("可选，生效结束日期 yyyy-MM-dd")] string? endDate = null,
        [Description("可选，是否启用，默认 true")] bool? enabled = null)
    {
        var request = new TimerUpsertRequest
        {
            Name = name,
            ChannelId = channelId,
            StartTime = startTime?.Trim() ?? string.Empty,
            EndTime = endTime?.Trim() ?? string.Empty,
            Weekdays = ToWeekdays(weekdays),
            PreOffsetMinutes = preOffsetMinutes ?? 0,
            PostOffsetMinutes = postOffsetMinutes ?? 0,
            StartDate = NormalizeOptionalDate(startDate),
            EndDate = NormalizeOptionalDate(endDate),
            Enabled = enabled ?? true
        };

        try
        {
            var created = timerService.Create(request);
            return "定时录制规则已创建：\n" + FormatTimer(created);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "update_timer", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("修改定时录制规则；只更新传入的字段。startDate/endDate 传空字符串可清除日期范围限制。")]
    public string UpdateTimer(
        [Description("规则 ID")] long id,
        [Description("可选，新的规则名称")] string? name = null,
        [Description("可选，新的录制频道 ID")] int? channelId = null,
        [Description("可选，新的开始时间 HH:mm")] string? startTime = null,
        [Description("可选，新的结束时间 HH:mm")] string? endTime = null,
        [Description("可选，新的每周生效日，1=周一 … 7=周日，多个用逗号分隔")] string? weekdays = null,
        [Description("可选，开始前余量分钟，0-1440")] int? preOffsetMinutes = null,
        [Description("可选，结束后余量分钟，0-1440")] int? postOffsetMinutes = null,
        [Description("可选，生效开始日期 yyyy-MM-dd；传空字符串清除")] string? startDate = null,
        [Description("可选，生效结束日期 yyyy-MM-dd；传空字符串清除")] string? endDate = null,
        [Description("可选，是否启用")] bool? enabled = null)
    {
        if (name is null && channelId is null && startTime is null && endTime is null &&
            weekdays is null && preOffsetMinutes is null && postOffsetMinutes is null &&
            startDate is null && endDate is null && enabled is null)
        {
            throw new McpException("至少提供一个要修改的字段");
        }

        var existing = timerService.GetAll().FirstOrDefault(timer => timer.Id == id);
        if (existing is null)
        {
            throw new McpException($"定时录制规则 {id} 不存在");
        }

        var request = new TimerUpsertRequest
        {
            Name = name ?? existing.Name,
            ChannelId = channelId ?? existing.ChannelId,
            StartTime = startTime?.Trim() ?? existing.StartTime,
            EndTime = endTime?.Trim() ?? existing.EndTime,
            Weekdays = weekdays is null ? existing.Weekdays.ToArray() : ToWeekdays(weekdays),
            PreOffsetMinutes = preOffsetMinutes ?? existing.PreOffsetMinutes,
            PostOffsetMinutes = postOffsetMinutes ?? existing.PostOffsetMinutes,
            StartDate = startDate is null ? existing.StartDate : NormalizeOptionalDate(startDate),
            EndDate = endDate is null ? existing.EndDate : NormalizeOptionalDate(endDate),
            Enabled = enabled ?? existing.Enabled
        };

        try
        {
            var updated = timerService.Update(id, request);
            if (updated is null)
            {
                throw new McpException($"定时录制规则 {id} 不存在");
            }
            return "定时录制规则已更新：\n" + FormatTimer(updated);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "delete_timer", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("删除定时录制规则，并清理该规则预生成的待录任务。")]
    public string DeleteTimer([Description("规则 ID")] long id)
    {
        if (!timerService.Delete(id))
        {
            throw new McpException($"定时录制规则 {id} 不存在");
        }
        return $"定时录制规则 {id} 已删除。";
    }

    private static AutoRecBinding[] ParseAutoRecBindings(string bindingsJson)
    {
        if (string.IsNullOrWhiteSpace(bindingsJson))
        {
            throw new McpException("bindingsJson 不能为空，应为 JSON 数组");
        }

        try
        {
            var bindings = JsonSerializer.Deserialize(bindingsJson, RtspJsonContext.Default.ListAutoRecBinding);
            if (bindings is null)
            {
                throw new McpException("bindingsJson 不能为空");
            }
            return bindings.ToArray();
        }
        catch (JsonException ex)
        {
            throw new McpException($"bindingsJson 格式无效：{ex.Message}");
        }
    }

    private static string[] ParseKeywords(string? keywords)
    {
        if (string.IsNullOrWhiteSpace(keywords))
        {
            throw new McpException("keywords 不能为空");
        }

        var result = keywords.Split([',', '，', ';', '；', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (result.Length == 0)
        {
            throw new McpException("keywords 不能为空");
        }
        return result;
    }

    private static bool[] ToWeekdays(string? weekdays)
    {
        if (string.IsNullOrWhiteSpace(weekdays))
        {
            throw new McpException("weekdays 不能为空，使用 1=周一 … 7=周日");
        }

        var result = new bool[7];
        foreach (var part in weekdays.Split([',', '，', ' ', ';', '\n', '\r', '\t'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var day) || day is < 1 or > 7)
            {
                throw new McpException($"weekdays 包含无效值：{part}（应为 1-7）");
            }
            result[day - 1] = true;
        }
        return result;
    }

    private static string? NormalizeOptionalDate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatRule(AutoRecRule rule)
    {
        var builder = new StringBuilder();
        builder.Append($"#{rule.Id} {rule.Name} [{(rule.Enabled ? "启用" : "停用")}] 关键词={string.Join("/", rule.Keywords)}");
        builder.Append($" 前后余量={rule.PreOffsetMinutes}/{rule.PostOffsetMinutes}分钟");
        if (rule.Bindings.Length > 0)
        {
            builder.Append(" 绑定=" + string.Join("; ", rule.Bindings.Select(binding =>
                $"{binding.EpgChannelName}({binding.EpgChannelId})→频道[{string.Join(",", binding.ChannelIds)}]")));
        }
        return builder.ToString();
    }

    private static string FormatTimer(RecordingTimer timer)
    {
        var days = string.Join(",", timer.Weekdays
            .Take(WeekdayNames.Length)
            .Select((enabled, index) => enabled ? WeekdayNames[index] : null)
            .Where(name => name is not null));
        var builder = new StringBuilder();
        builder.Append($"#{timer.Id} {timer.Name} [{(timer.Enabled ? "启用" : "停用")}] 频道={timer.ChannelName}({timer.ChannelId}) {timer.StartTime}-{timer.EndTime}");
        if (days.Length > 0) builder.Append($" {days}");
        if (timer.PreOffsetMinutes != 0 || timer.PostOffsetMinutes != 0)
        {
            builder.Append($" 前后余量={timer.PreOffsetMinutes}/{timer.PostOffsetMinutes}分钟");
        }
        if (!string.IsNullOrEmpty(timer.StartDate) || !string.IsNullOrEmpty(timer.EndDate))
        {
            builder.Append($" 生效日期={timer.StartDate ?? "不限"}~{timer.EndDate ?? "不限"}");
        }
        return builder.ToString();
    }
}
