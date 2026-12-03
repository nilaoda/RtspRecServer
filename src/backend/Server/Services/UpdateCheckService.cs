using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

/// <summary>
/// 通过 GitHub Releases 的 302 跳转检测最新版本。
/// 每 12 小时检查一次；任何失败都静默忽略，不影响录制和其他业务。
/// </summary>
public sealed class UpdateCheckService : BackgroundService
{
    private const string LatestReleaseUrl = "https://github.com/nilaoda/RtspRecServer/releases/latest";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(15);

    private readonly UpdateCheckState _state;
    private readonly ILogger<UpdateCheckService> _logger;

    public UpdateCheckService(UpdateCheckState state, ILogger<UpdateCheckService> logger)
    {
        _state = state;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                // 更新检测失败不影响程序运行，也不向用户报错
                _logger.LogDebug(ex, "检查更新失败");
            }

            try
            {
                await Task.Delay(CheckInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        // 每次检测使用独立的 HttpClient，任何创建/网络异常都会被上层循环静默捕获
        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RtspRecServer-UpdateCheck");

        using var response = await client.GetAsync(
            LatestReleaseUrl,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        var location = response.Headers.Location;
        if (location is null)
        {
            return;
        }

        var locationUrl = location.IsAbsoluteUri
            ? location.AbsoluteUri
            : new Uri(new Uri(LatestReleaseUrl), location).AbsoluteUri;

        var latest = ParseVersion(locationUrl);
        var current = ParseVersion(AppVersion.Current);
        if (latest is null || current is null)
        {
            return;
        }

        var updateAvailable = latest > current;
        _state.Update(latest.ToString(), updateAvailable);
        if (updateAvailable)
        {
            _logger.LogInformation("发现新版本: {LatestVersion}（当前 {CurrentVersion}）", latest, current);
        }
    }

    internal static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var segment = value.TrimEnd('/').Split('/').LastOrDefault();
        if (string.IsNullOrWhiteSpace(segment))
        {
            return null;
        }

        var text = segment.TrimStart('v', 'V');
        var end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] == '.'))
        {
            end++;
        }

        if (end == 0)
        {
            return null;
        }

        var versionText = text[..end].TrimEnd('.');
        return Version.TryParse(versionText, out var version) ? version : null;
    }
}
