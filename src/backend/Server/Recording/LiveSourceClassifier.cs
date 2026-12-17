namespace RtspRecServer.Server.Recording;

internal static class LiveSourceClassifier
{
    public static bool IsLive(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var value = url.Trim();
        if (IsDirectLive(value))
        {
            return true;
        }

        // 带开始/结束时间参数的 HLS 是固定回放窗口，不属于直播任务。
        if (IsHlsCatchup(value))
        {
            return false;
        }

        // 其余 HTTP(S) 按直播源处理：/rtp/、/udp/ 是连续 TS，其他交给 HLS 录制。
        return IsHttpSource(value);
    }

    public static bool IsRtsp(string url) =>
        !string.IsNullOrWhiteSpace(url) && url.TrimStart().StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase);

    public static bool IsDirectLive(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var value = url.Trim();
        return value.StartsWith("rtp://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("udp://", StringComparison.OrdinalIgnoreCase);
    }

    public static string GetTransportDescription(string url, string fallback)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return fallback;
        }

        var value = url.Trim();
        if (value.StartsWith("rtp://", StringComparison.OrdinalIgnoreCase))
        {
            return "RTP/UDP";
        }
        if (value.StartsWith("udp://", StringComparison.OrdinalIgnoreCase))
        {
            return "UDP";
        }
        if (IsHls(value))
        {
            return "HLS";
        }
        if (IsHttpLive(value))
        {
            return "HTTP";
        }

        return fallback;
    }

    public static bool IsHttpLive(string url)
    {
        if (!TryGetHttpUri(url, out var uri))
        {
            return false;
        }

        return uri.AbsolutePath.Contains("/rtp/", StringComparison.OrdinalIgnoreCase) ||
               uri.AbsolutePath.Contains("/udp/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>非 udpxy 的 HTTP(S) 地址按简单 HLS 源处理。</summary>
    public static bool IsHls(string url) =>
        TryGetHttpUri(url, out _) && !IsHttpLive(url);

    internal static bool HasQueryParameter(string url, string name) =>
        TryGetHttpUri(url, out var uri) && HasQueryParameter(uri, name);

    /// <summary>HLS URL 带固定起止时间时按回放任务处理。</summary>
    public static bool IsHlsCatchup(string url)
    {
        if (!IsHls(url) || !TryGetHttpUri(url, out var uri))
        {
            return false;
        }

        return HasQueryParameter(uri, "starttime") ||
               HasQueryParameter(uri, "endtime") ||
               HasQueryParameter(uri, "playseek");
    }

    private static bool HasQueryParameter(Uri uri, string name)
    {
        foreach (var segment in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = segment.IndexOf('=');
            var key = separator >= 0 ? segment[..separator] : segment;
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHttpSource(string url) => TryGetHttpUri(url, out _);

    private static bool TryGetHttpUri(string url, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed))
        {
            return false;
        }

        if (!parsed.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
            !parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}
