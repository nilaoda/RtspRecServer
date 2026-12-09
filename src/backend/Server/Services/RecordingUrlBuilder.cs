using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal static class RecordingUrlBuilder
{
    // 允许延长时使用远期结束时间，否则使用任务实际结束时间。
    private const string OpenEndedPlayseekEnd = "20991231235959";

    public static string Build(RecordingTask task, TimeZoneInfo timeZone, bool allowExtension = true)
    {
        var url = task.Url;
        if (HasPlaybackParameters(url))
        {
            return url;
        }

        if (PlaybackPlatformResolver.IsHuawei(url))
        {
            // 华为 playseek 使用平台偏移后的本地时间。
            var startLocal = TimeZoneInfo.ConvertTime(task.StartTime, timeZone).ToString("yyyyMMddHHmmss");
            var endLocal = allowExtension ? OpenEndedPlayseekEnd : TimeZoneInfo.ConvertTime(task.EndTime, timeZone).ToString("yyyyMMddHHmmss");
            return SetQueryParameter(url, "playseek", $"{startLocal}-{endLocal}");
        }

        return SetQueryParameter(url, "starttime", FormatStartTime(task.StartTime, timeZone));
    }

    private static string FormatStartTime(DateTimeOffset startTime, TimeZoneInfo sourceTimeZone)
    {
        var sourceLocal = TimeZoneInfo.ConvertTime(startTime, sourceTimeZone);
        return sourceTimeZone.GetUtcOffset(startTime) == TimeSpan.Zero
            ? sourceLocal.ToString("yyyyMMdd'T'HHmmss'Z'")
            : sourceLocal.ToString("yyyyMMdd'T'HHmmsszzz");
    }

    /// <summary>
    /// 按任务的新起止时间重建回放 URL。与 Build 不同，已有 playseek/starttime
    /// 会被替换而不是原样保留，用于用户调整回放任务的时间。
    /// </summary>
    public static string Rebuild(RecordingTask task, TimeZoneInfo timeZone, bool allowExtension = true)
    {
        var url = task.Url;
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (HasQueryParameter(url, "playseek"))
        {
            var startLocal = TimeZoneInfo.ConvertTime(task.StartTime, timeZone).ToString("yyyyMMddHHmmss");
            var endLocal = allowExtension ? OpenEndedPlayseekEnd : TimeZoneInfo.ConvertTime(task.EndTime, timeZone).ToString("yyyyMMddHHmmss");
            return SetQueryParameter(url, "playseek", $"{startLocal}-{endLocal}");
        }

        if (HasQueryParameter(url, "starttime") || HasQueryParameter(url, "endtime"))
        {
            var startTime = FormatStartTime(task.StartTime, timeZone);
            var updated = SetQueryParameter(url, "starttime", startTime);
            return RemoveQueryParameter(updated, "endtime");
        }

        return Build(task, timeZone, allowExtension);
    }

    internal static bool HasPlaybackParameters(string url) =>
        HasQueryParameter(url, "playseek") || HasQueryParameter(url, "starttime") || HasQueryParameter(url, "endtime");

    /// <summary>回放 URL 是否只带开始时间，结束时间可随任务调整。</summary>
    public static bool IsOpenEnded(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        var playseek = GetQueryParameterValue(url, "playseek");
        if (playseek is not null)
        {
            return playseek.EndsWith("-", StringComparison.Ordinal) ||
                   playseek.EndsWith($"-{OpenEndedPlayseekEnd}", StringComparison.Ordinal);
        }

        var starttime = GetQueryParameterValue(url, "starttime");
        if (starttime is not null)
        {
            return GetQueryParameterValue(url, "endtime") is null;
        }

        return true;
    }

    internal static bool HasQueryParameter(string url, string name) =>
        GetQueryParameterValue(url, name) is not null;

    private static string? GetQueryParameterValue(string url, string name)
    {
        foreach (var segment in GetQuery(url).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!GetParameterName(segment).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var separator = segment.IndexOf('=');
            return separator >= 0 ? segment[(separator + 1)..] : string.Empty;
        }

        return null;
    }

    internal static string SetQueryParameter(string url, string name, string value)
    {
        var hashIndex = url.IndexOf('#');
        var fragment = hashIndex >= 0 ? url[hashIndex..] : string.Empty;
        var withoutFragment = hashIndex >= 0 ? url[..hashIndex] : url;
        var queryIndex = withoutFragment.IndexOf('?');
        var basePart = queryIndex >= 0 ? withoutFragment[..queryIndex] : withoutFragment;
        var query = queryIndex >= 0 ? withoutFragment[(queryIndex + 1)..] : string.Empty;
        var segments = query.Length == 0
            ? Array.Empty<string>()
            : query.Split('&', StringSplitOptions.RemoveEmptyEntries);
        var replaced = false;

        for (var i = 0; i < segments.Length; i++)
        {
            if (!GetParameterName(segments[i]).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var separator = segments[i].IndexOf('=');
            var key = separator >= 0 ? segments[i][..separator] : segments[i];
            segments[i] = $"{key}={value}";
            replaced = true;
        }

        if (!replaced)
        {
            segments = [.. segments, $"{name}={value}"];
        }

        return $"{basePart}?{string.Join('&', segments)}{fragment}";
    }

    private static string RemoveQueryParameter(string url, string name)
    {
        var hashIndex = url.IndexOf('#');
        var fragment = hashIndex >= 0 ? url[hashIndex..] : string.Empty;
        var withoutFragment = hashIndex >= 0 ? url[..hashIndex] : url;
        var queryIndex = withoutFragment.IndexOf('?');
        if (queryIndex < 0)
        {
            return url;
        }

        var basePart = withoutFragment[..queryIndex];
        var segments = withoutFragment[(queryIndex + 1)..]
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(segment => !GetParameterName(segment).Equals(name, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return segments.Length == 0
            ? $"{basePart}{fragment}"
            : $"{basePart}?{string.Join('&', segments)}{fragment}";
    }

    private static string GetQuery(string url)
    {
        var hashIndex = url.IndexOf('#');
        var withoutFragment = hashIndex >= 0 ? url[..hashIndex] : url;
        var queryIndex = withoutFragment.IndexOf('?');
        return queryIndex >= 0 ? withoutFragment[(queryIndex + 1)..] : string.Empty;
    }

    private static string GetParameterName(string segment)
    {
        var separator = segment.IndexOf('=');
        return separator >= 0 ? segment[..separator] : segment;
    }
}
