using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

// 仅显式标记的播放端点接受签名。签名覆盖具体资源，不能用于管理接口或其他播放地址。
internal sealed class PlaybackLinks(
    ConfigurationService configuration,
    RecordingTaskStore tasks,
    MulticastScanService? multicastScan = null)
{
    public List<string> Sign(List<string> paths, AppConfig authenticated)
    {
        var config = authenticated;
        if (string.IsNullOrEmpty(config.PlaybackSigningKey))
        {
            config = configuration.GetAppConfig(createIfMissing: true, ensurePlaybackKey: true);
            if (!config.UseAuth || config.Username != authenticated.Username || config.Password != authenticated.Password)
            {
                throw new InvalidOperationException("认证设置已变化，请刷新后重试");
            }
        }

        var key = SigningKey(config);
        Dictionary<int, ChannelConfig>? channels = null;
        var links = new List<string>(paths.Count);
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("/api/", StringComparison.Ordinal) ||
                path.Contains('?') || path.Contains('#'))
            {
                throw new InvalidOperationException("无效的播放地址");
            }
            var decoded = PathString.FromUriComponent(path).Value!;
            var resource = Resource(decoded, config, FindChannel)
                ?? throw new InvalidOperationException("播放地址无效或内容已删除，请刷新后重试");
            links.Add($"{path}?token={Token(key, resource)}");
        }
        return links;

        ChannelConfig? FindChannel(int id)
        {
            channels ??= configuration.GetChannels().ToDictionary(channel => channel.Id);
            return channels.GetValueOrDefault(id);
        }
    }

    public bool IsAuthorized(HttpContext context, AppConfig config)
    {
        var request = context.Request;
        if (context.GetEndpoint()?.Metadata.GetMetadata<PlaybackLinks>() != this ||
            (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) ||
            string.IsNullOrEmpty(config.PlaybackSigningKey) ||
            !request.Query.TryGetValue("token", out var values) || values.Count != 1 ||
            values[0] is not { Length: 43 } token)
        {
            return false;
        }

        var resource = Resource(request.Path.Value!, config,
            id => configuration.GetChannels().FirstOrDefault(channel => channel.Id == id));
        if (resource is null) return false;

        var expected = Token(SigningKey(config), resource);
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(token));
    }

    private string? Resource(string path, AppConfig config, Func<int, ChannelConfig?> findChannel)
    {
        // 绑定频道源，避免删除频道后复用相同 ID 时旧链接指向新的内容。
        return path.Split('/') switch
        {
            ["", "api", "channels", var id, "play.ts"] when int.TryParse(id, out var channelId)
                && findChannel(channelId) is { } channel => $"{path}\n{channel.SourceKey}",
            ["", "api", "multicast-scan", var scanId, "results", var resultId, "play.ts"]
                when Guid.TryParse(scanId, out var id)
                && multicastScan?.FindResult(id, resultId) is { } result => $"{path}\n{result.Url}",
            ["", "api", "tasks", var id, "play", { Length: > 0 }] when long.TryParse(id, out var taskId)
                && tasks.GetById(taskId) is { FilePath: not null } task => $"{path}\n{task.CreatedAt.UtcTicks}\n{task.FilePath}",
            ["", "api", "recordings", "play", { Length: > 0 }] => $"{path}\n{config.RecordPath}",
            _ => null
        };
    }

    // 随机密钥仅保存在服务端，手工修改配置文件中的登录凭据也会使旧签名失效。
    private static byte[] SigningKey(AppConfig config) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(config.PlaybackSigningKey!),
            Encoding.UTF8.GetBytes($"{config.Username.Length}:{config.Username}{config.Password}"));

    private static string Token(byte[] key, string resource) =>
        WebEncoders.Base64UrlEncode(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(resource)));
}
