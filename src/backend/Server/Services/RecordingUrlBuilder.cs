using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal static class RecordingUrlBuilder
{
    public static string Build(RecordingTask task, TimeZoneInfo timeZone)
    {
        var url = task.Url;
        if (url.Contains("playseek=", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        if (url.Contains("/PLTV/", StringComparison.OrdinalIgnoreCase))
        {
            // playseek 使用 RTSP 源所在时区的本地时间（不是服务端本地时区）。
            var startLocal = TimeZoneInfo.ConvertTime(task.StartTime, timeZone).ToString("yyyyMMddHHmmss");
            var endLocal = TimeZoneInfo.ConvertTime(task.EndTime, timeZone).AddMinutes(1).ToString("yyyyMMddHHmmss");
            var separator = url.Contains('?') ? '&' : '?';
            return $"{url}{separator}playseek={startLocal}-{endLocal}";
        }

        if (url.Contains("starttime=", StringComparison.OrdinalIgnoreCase))
        {
            return url;
        }

        var startUtc = task.StartTime.ToUniversalTime().ToString("yyyyMMddTHHmmssZ");
        var endUtc = task.EndTime.ToUniversalTime().AddMinutes(1).ToString("yyyyMMddTHHmmssZ");
        var querySeparator = url.Contains('?') ? '&' : '?';
        return $"{url}{querySeparator}starttime={startUtc}&endtime={endUtc}";
    }
}
