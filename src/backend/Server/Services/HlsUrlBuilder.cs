using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal static class HlsUrlBuilder
{
    /// <summary>
    /// 给支持时移的 HLS 源拼出固定回放窗口。HLS 的 starttime/endtime 使用
    /// 业务时区的本地时间（yyyyMMddHHmmss），playseek 也使用同样的起止格式。
    /// </summary>
    public static string Build(string url, DateTimeOffset start, DateTimeOffset end, TimeZoneInfo timeZone)
    {
        var startLocal = TimeZoneInfo.ConvertTime(start, timeZone).ToString("yyyyMMddHHmmss");
        var endLocal = TimeZoneInfo.ConvertTime(end, timeZone).ToString("yyyyMMddHHmmss");

        if (RecordingUrlBuilder.HasQueryParameter(url, "playseek"))
        {
            return RecordingUrlBuilder.SetQueryParameter(url, "playseek", $"{startLocal}-{endLocal}");
        }

        if (RecordingUrlBuilder.HasQueryParameter(url, "starttime") ||
            RecordingUrlBuilder.HasQueryParameter(url, "endtime"))
        {
            var updated = RecordingUrlBuilder.SetQueryParameter(url, "starttime", startLocal);
            return RecordingUrlBuilder.SetQueryParameter(updated, "endtime", endLocal);
        }

        var withStart = RecordingUrlBuilder.SetQueryParameter(url, "starttime", startLocal);
        return RecordingUrlBuilder.SetQueryParameter(withStart, "endtime", endLocal);
    }

    public static string Build(RecordingTask task, TimeZoneInfo timeZone) =>
        Build(task.Url, task.StartTime, task.EndTime, timeZone);
}
