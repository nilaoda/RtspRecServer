using System.Globalization;
using System.Net;
using System.Net.Sockets;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

internal sealed record MulticastScanTarget(IPAddress GroupAddress, int Port)
{
    public string Id => $"{GroupAddress}-{Port}";
}

internal static class MulticastScanTargetParser
{
    public const int MaxAddresses = 4096;
    public const int MaxPorts = 32;
    public const int MaxTargets = 8192;
    public const int MinDurationSeconds = 1;
    public const int MaxDurationSeconds = 10;
    public const int MinConcurrency = 1;
    public const int MaxConcurrency = 16;

    public static bool TryParse(MulticastScanRequest? request, out List<MulticastScanTarget> targets, out string error)
    {
        targets = [];
        error = string.Empty;
        if (request is null)
        {
            error = "扫描参数不能为空";
            return false;
        }

        if (request.DurationSeconds is < MinDurationSeconds or > MaxDurationSeconds)
        {
            error = $"采样时长必须在 {MinDurationSeconds}-{MaxDurationSeconds} 秒之间";
            return false;
        }

        if (request.Concurrency is < MinConcurrency or > MaxConcurrency)
        {
            error = $"并发数必须在 {MinConcurrency}-{MaxConcurrency} 之间";
            return false;
        }

        if (!TryParsePorts(request.Ports, out var ports, out error))
        {
            return false;
        }

        if (!TryParseAddresses(request, out var addresses, out error))
        {
            return false;
        }

        var total = (long)addresses.Count * ports.Count;
        if (total > MaxTargets)
        {
            error = $"扫描目标过多（{addresses.Count} 个地址 × {ports.Count} 个端口），最多支持 {MaxTargets} 个目标";
            return false;
        }

        targets = new List<MulticastScanTarget>((int)total);
        foreach (var address in addresses)
        {
            foreach (var port in ports)
            {
                targets.Add(new MulticastScanTarget(address, port));
            }
        }

        return true;
    }

    public static bool TryParseLocalAddress(string? text, out IPAddress? localAddress, out string error)
    {
        localAddress = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (!IPAddress.TryParse(text.Trim(), out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            error = "网卡地址必须是 IPv4 地址";
            return false;
        }

        if (!parsed.Equals(IPAddress.Any))
        {
            localAddress = parsed;
        }

        return true;
    }

    public static string BuildUrl(IPAddress groupAddress, int port, bool isRtp, IPAddress? localAddress)
    {
        var portText = port.ToString(CultureInfo.InvariantCulture);
        var url = isRtp
            ? $"rtp://{groupAddress}:{portText}"
            : $"udp://@{groupAddress}:{portText}";
        return localAddress is null ? url : $"{url}?localaddr={localAddress}";
    }

    private static bool TryParseAddresses(
        MulticastScanRequest request,
        out List<IPAddress> addresses,
        out string error)
    {
        addresses = [];
        error = string.Empty;
        var mode = (request.AddressMode ?? string.Empty).Trim().ToLowerInvariant();
        if (mode == "range")
        {
            return TryParseRange(request.StartAddress, request.EndAddress, out addresses, out error);
        }

        if (mode == "template")
        {
            return TryParseTemplate(request.AddressTemplate, out addresses, out error);
        }

        error = "地址模式必须是 template 或 range";
        return false;
    }

    private static bool TryParseRange(
        string? startText,
        string? endText,
        out List<IPAddress> addresses,
        out string error)
    {
        addresses = [];
        error = string.Empty;
        if (!TryParseIPv4(startText, out var start) || !TryParseIPv4(endText, out var end))
        {
            error = "起始地址和结束地址必须是 IPv4 地址";
            return false;
        }

        if (!IsMulticast(start) || !IsMulticast(end))
        {
            error = "组播地址必须在 224.0.0.0-239.255.255.255 范围内";
            return false;
        }

        var startValue = ToUInt32(start);
        var endValue = ToUInt32(end);
        if (startValue > endValue)
        {
            error = "起始地址不能大于结束地址";
            return false;
        }

        var count = (long)endValue - startValue + 1;
        if (count > MaxAddresses)
        {
            error = $"地址数量超过上限 {MaxAddresses}";
            return false;
        }

        addresses = new List<IPAddress>((int)count);
        for (var value = startValue; value <= endValue; value++)
        {
            addresses.Add(FromUInt32(value));
        }

        return true;
    }

    private static bool TryParseTemplate(
        string? template,
        out List<IPAddress> addresses,
        out string error)
    {
        addresses = [];
        error = string.Empty;
        var value = template?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            error = "地址模板不能为空，例如 239.1.{1-254}.1";
            return false;
        }

        var parts = value.Split('.');
        if (parts.Length != 4)
        {
            error = "地址模板必须包含四段，例如 239.1.{1-254}.1";
            return false;
        }

        if (!TryParseFixedOctet(parts[0], out var first) ||
            !TryParseFixedOctet(parts[1], out var second))
        {
            error = "地址模板前两段必须为固定数字";
            return false;
        }

        if (first is < 224 or > 239)
        {
            error = "组播地址必须在 224.0.0.0-239.255.255.255 范围内";
            return false;
        }

        if (!TryParseOctetPart(parts[2], out var thirdStart, out var thirdEnd) ||
            !TryParseOctetPart(parts[3], out var fourthStart, out var fourthEnd))
        {
            error = "地址模板后两段必须是 0-255 的数字或 {起始-结束} 范围";
            return false;
        }

        var count = (long)(thirdEnd - thirdStart + 1) * (fourthEnd - fourthStart + 1);
        if (count > MaxAddresses)
        {
            error = $"地址数量超过上限 {MaxAddresses}";
            return false;
        }

        addresses = new List<IPAddress>((int)count);
        for (var third = thirdStart; third <= thirdEnd; third++)
        {
            for (var fourth = fourthStart; fourth <= fourthEnd; fourth++)
            {
                addresses.Add(new IPAddress([(byte)first, (byte)second, (byte)third, (byte)fourth]));
            }
        }

        return true;
    }

    private static bool TryParseOctetPart(string text, out int start, out int end)
    {
        start = 0;
        end = 0;
        var value = text.Trim();
        if (value.StartsWith('{') && value.EndsWith('}'))
        {
            var inner = value[1..^1];
            var separator = inner.IndexOf('-');
            if (separator <= 0 || separator == inner.Length - 1)
            {
                return false;
            }

            if (!TryParseFixedOctet(inner[..separator], out start) ||
                !TryParseFixedOctet(inner[(separator + 1)..], out end))
            {
                return false;
            }

            return start <= end;
        }

        if (!TryParseFixedOctet(value, out start))
        {
            return false;
        }

        end = start;
        return true;
    }

    private static bool TryParseFixedOctet(string text, out int value)
    {
        value = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !trimmed.All(char.IsAsciiDigit))
        {
            return false;
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
               value is >= 0 and <= 255;
    }

    private static bool TryParsePorts(string? text, out List<int> ports, out string error)
    {
        ports = [];
        error = string.Empty;
        var value = text?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            error = "端口不能为空，例如 5000 或 8000-8010";
            return false;
        }

        var result = new SortedSet<int>();
        var tokens = value.Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            var part = token.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            int start;
            int end;
            var separator = part.IndexOf('-');
            if (separator >= 0)
            {
                if (separator == 0 || separator == part.Length - 1 ||
                    !TryParsePort(part[..separator], out start) ||
                    !TryParsePort(part[(separator + 1)..], out end) ||
                    start > end)
                {
                    error = $"端口范围无效：{part}";
                    return false;
                }
            }
            else
            {
                if (!TryParsePort(part, out start))
                {
                    error = $"端口无效：{part}";
                    return false;
                }

                end = start;
            }

            if ((long)end - start + 1 > MaxPorts - result.Count)
            {
                error = $"端口数量超过上限 {MaxPorts}";
                return false;
            }

            for (var port = start; port <= end; port++)
            {
                result.Add(port);
            }
        }

        if (result.Count == 0)
        {
            error = "端口不能为空，例如 5000 或 8000-8010";
            return false;
        }

        ports = result.ToList();
        return true;
    }

    private static bool TryParsePort(string text, out int port)
    {
        port = 0;
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || !trimmed.All(char.IsAsciiDigit))
        {
            return false;
        }

        return int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
               port is >= 1 and <= 65535;
    }

    private static bool TryParseIPv4(string? text, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(text) ||
            !IPAddress.TryParse(text.Trim(), out var parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        address = parsed;
        return true;
    }

    private static bool IsMulticast(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out var count) && count == 4 && bytes[0] is >= 224 and <= 239;
    }

    private static uint ToUInt32(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16) | ((uint)bytes[2] << 8) | bytes[3];
    }

    private static IPAddress FromUInt32(uint value) =>
        new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
