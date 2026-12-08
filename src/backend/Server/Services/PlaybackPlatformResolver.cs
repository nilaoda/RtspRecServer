using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal static class PlaybackPlatformResolver
{
    public static bool IsHuawei(string? sourceUrl) =>
        sourceUrl?.Contains("/PLTV/", StringComparison.OrdinalIgnoreCase) == true ||
        sourceUrl?.Contains("/TVOD/", StringComparison.OrdinalIgnoreCase) == true;

    public static TimeZoneInfo ResolveTimeZone(string? sourceUrl, AppConfig config)
    {
        var offsetHours = IsHuawei(sourceUrl)
            ? config.HuaweiTimeOffsetHours
            : config.ZteTimeOffsetHours;
        if (offsetHours == 0)
        {
            return TimeZoneInfo.Utc;
        }

        var id = $"UTC{offsetHours:+#;-#}";
        var offset = TimeSpan.FromHours(offsetHours);
        return TimeZoneInfo.CreateCustomTimeZone(id, offset, id, id);
    }
}
