namespace RtspRecServer.Server.Services;

internal sealed record StartupOptions(bool? HttpsEnabled, int? HttpsPort, string[] RemainingArgs)
{
    /// <summary>
    /// 解析并移除自定义启动参数，避免未知参数干扰 ASP.NET Core 命令行配置。
    /// 支持 --https、--https=true/false、--https-port N、--https-port=N。
    /// </summary>
    public static StartupOptions Parse(string[] args)
    {
        bool? httpsEnabled = null;
        int? httpsPort = null;
        var remaining = new List<string>(args.Length);

        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg.Equals("--https", StringComparison.OrdinalIgnoreCase))
            {
                httpsEnabled = true;
                continue;
            }
            if (arg.StartsWith("--https=", StringComparison.OrdinalIgnoreCase))
            {
                if (!bool.TryParse(arg["--https=".Length..], out var enabled))
                {
                    throw new InvalidOperationException("--https 参数必须为 true 或 false");
                }
                httpsEnabled = enabled;
                continue;
            }
            if (arg.Equals("--https-port", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 >= args.Length)
                {
                    throw new InvalidOperationException("--https-port 缺少端口值");
                }
                httpsPort = ParsePort(args[++index]);
                continue;
            }
            if (arg.StartsWith("--https-port=", StringComparison.OrdinalIgnoreCase))
            {
                httpsPort = ParsePort(arg["--https-port=".Length..]);
                continue;
            }

            remaining.Add(arg);
        }

        if (httpsPort is not null && httpsEnabled is null)
        {
            httpsEnabled = true;
        }

        return new StartupOptions(httpsEnabled, httpsPort, [.. remaining]);
    }

    private static int ParsePort(string value)
    {
        if (!int.TryParse(value, out var port) || port is < 1 or > 65535)
        {
            throw new InvalidOperationException("--https-port 必须是 1-65535 之间的端口");
        }
        return port;
    }
}
