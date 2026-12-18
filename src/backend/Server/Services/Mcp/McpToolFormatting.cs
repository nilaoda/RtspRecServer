using System.Globalization;
using System.Text;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

internal static class McpToolFormatting
{
    private static readonly string[] SensitiveQueryMarkers =
        ["token", "pass", "pwd", "secret", "key", "auth", "sign", "credential"];

    public static string FormatTime(DateTimeOffset time, TimeZoneInfo timeZone) =>
        TimeZoneInfo.ConvertTime(time, timeZone).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double value = bytes;
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }

    /// <summary>去掉 URL 中的用户名密码，并遮盖常见的敏感查询参数值，避免频道凭证进入模型上下文。</summary>
    public static string SanitizeUrl(string url)
    {
        var sanitized = StripUserInfo(url);
        var queryIndex = sanitized.IndexOf('?');
        if (queryIndex < 0) return sanitized;

        var hashIndex = sanitized.IndexOf('#', queryIndex);
        var queryEnd = hashIndex < 0 ? sanitized.Length : hashIndex;
        var query = sanitized[(queryIndex + 1)..queryEnd];
        if (query.Length == 0) return sanitized;

        var parts = query.Split('&');
        for (var index = 0; index < parts.Length; index++)
        {
            var equals = parts[index].IndexOf('=');
            if (equals > 0 && IsSensitiveQueryKey(parts[index][..equals]))
            {
                parts[index] = parts[index][..equals] + "=***";
            }
        }
        return $"{sanitized[..queryIndex]}?{string.Join("&", parts)}{sanitized[queryEnd..]}";
    }

    private static string StripUserInfo(string url)
    {
        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return url;
        var authorityStart = scheme + 3;
        var authorityEnd = url.IndexOfAny(['/', '?', '#'], authorityStart);
        if (authorityEnd < 0) authorityEnd = url.Length;
        if (authorityEnd <= authorityStart) return url;
        var at = url.LastIndexOf('@', authorityEnd - 1);
        return at >= authorityStart ? string.Concat(url.AsSpan(0, authorityStart), url.AsSpan(at + 1)) : url;
    }

    private static bool IsSensitiveQueryKey(string key)
    {
        foreach (var marker in SensitiveQueryMarkers)
        {
            if (key.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static DateTimeOffset ParseTime(string value, TimeZoneInfo timeZone, string fieldName)
    {
        if (!TryParseTime(value, timeZone, out var result))
        {
            throw new InvalidOperationException(
                $"{fieldName} 时间格式无效：{value}。请使用 ISO 8601（如 2026-12-18T20:00:00+08:00）；未带偏移时按业务时区解释");
        }
        return result;
    }

    public static bool TryParseTime(string? value, TimeZoneInfo timeZone, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        var hasOffset = trimmed.EndsWith('Z') || trimmed.EndsWith('z') ||
            trimmed.LastIndexOf('+') > 10 || trimmed.LastIndexOf('-') > 10;
        if (hasOffset)
        {
            return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out result);
        }

        if (!DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var local) ||
            local.Kind == DateTimeKind.Utc)
        {
            return false;
        }

        try
        {
            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), timeZone);
            result = new DateTimeOffset(utc);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string DescribeTask(RecordingTaskDto task, TimeZoneInfo timeZone)
    {
        var builder = new StringBuilder();
        builder.Append($"#{task.Id} {task.DisplayName} [{task.Status}] 频道={task.ChannelName}({task.ChannelId})");
        builder.Append($" {FormatTime(task.StartTime, timeZone)} ~ {FormatTime(task.EndTime, timeZone)}");
        if (task.BytesWritten > 0)
        {
            builder.Append($" 已写 {FormatBytes(task.BytesWritten)}");
        }
        if (task.CurrentBitrateKbps is > 0)
        {
            builder.Append($" {task.CurrentBitrateKbps:0.#} kbps");
        }
        if (task.IsLive) builder.Append(" 直播");
        if (task.IsLookback) builder.Append(" 回看");
        if (task.AutoRecRuleId.HasValue) builder.Append($" 自动规则#{task.AutoRecRuleId}");
        if (task.TimerId.HasValue) builder.Append($" 定时规则#{task.TimerId}");
        if (task.AutoRecOverride) builder.Append(" 已手动调整时间");
        if (task.ErrorMessage is { Length: > 0 }) builder.Append($" 错误={task.ErrorMessage}");
        if (task.TsCheck is { } check)
        {
            builder.Append($" TS={check.Verdict}({check.ErrorCount}错/{check.WarningCount}警)");
            if (!string.IsNullOrEmpty(check.Video) || !string.IsNullOrEmpty(check.Audio))
            {
                builder.Append($" 编码={check.Video ?? "-"}/{check.Audio ?? "-"}");
            }
        }
        return builder.ToString();
    }

    public static string DescribeTaskDetail(RecordingTaskDto task, TimeZoneInfo timeZone)
    {
        var builder = new StringBuilder();
        builder.AppendLine(DescribeTask(task, timeZone));
        builder.AppendLine($"任务名: {task.TaskName}");
        if (task.FilePath is { Length: > 0 }) builder.AppendLine($"录像文件: {Path.GetFileName(task.FilePath)}");
        if (task.StartedAt.HasValue) builder.AppendLine($"开始录制: {FormatTime(task.StartedAt.Value, timeZone)}");
        if (task.FinishedAt.HasValue) builder.AppendLine($"结束录制: {FormatTime(task.FinishedAt.Value, timeZone)}");
        if (task.RetryOfTaskId.HasValue)
        {
            builder.AppendLine(task.AutoRetryAttempt > 0
                ? $"重试来源: #{task.RetryOfTaskId}（第 {task.AutoRetryAttempt} 次自动重试）"
                : $"重试来源: #{task.RetryOfTaskId}（手动重试）");
        }
        if (task.RetryNotBefore.HasValue) builder.AppendLine($"下次重试不早于: {FormatTime(task.RetryNotBefore.Value, timeZone)}");
        if (task.CanExtendRtspPlayback == true) builder.AppendLine("该任务可延长结束时间");
        if (task.TsCheck is { } check)
        {
            builder.AppendLine($"TS 检测: 判定={check.Verdict}，错误={check.ErrorCount}，警告={check.WarningCount}，码率={check.BitrateKbps:0.#} kbps");
            if (!string.IsNullOrEmpty(check.LastEvent)) builder.AppendLine($"最近异常: {check.LastEvent}");
            if (check.AnomalyEvents.Length > 0)
            {
                builder.AppendLine("异常事件（最早若干条）:");
                foreach (var item in check.AnomalyEvents.Take(5)) builder.AppendLine($"- {item}");
            }
            if (!string.IsNullOrEmpty(check.Video) || !string.IsNullOrEmpty(check.Audio))
            {
                builder.AppendLine($"编码: 视频={check.Video ?? "-"}，音频={check.Audio ?? "-"}");
            }
        }
        return builder.ToString().TrimEnd();
    }

    public static async Task<string> ReadTailLinesAsync(
        string path, int maxLines, int maxBytes = 128 * 1024, CancellationToken cancellationToken = default)
    {
        maxLines = Math.Clamp(maxLines, 1, 500);
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        var readLength = (int)Math.Min(length, maxBytes);
        var buffer = new byte[readLength];
        if (readLength > 0)
        {
            stream.Seek(length - readLength, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer, cancellationToken);
        }

        var text = Encoding.UTF8.GetString(buffer).Replace("\r\n", "\n").Replace('\r', '\n');
        var truncated = length > readLength;
        var lines = text.Split('\n');
        if (truncated && lines.Length > 1)
        {
            lines = lines[1..];
        }

        if (lines.Length > maxLines)
        {
            lines = lines[^maxLines..];
            truncated = true;
        }

        var content = string.Join("\n", lines).TrimEnd('\n');
        return truncated ? $"（内容已截断，仅显示最后 {Math.Min(maxLines, lines.Length)} 行）\n{content}" : content;
    }
}
