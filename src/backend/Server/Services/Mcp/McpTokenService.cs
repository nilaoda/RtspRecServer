using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

internal enum McpTokenScope
{
    Read,
    Control
}

internal sealed record McpTokenIdentity(McpTokenScope Scope, DateTimeOffset? ExpiresAt);

/// <summary>
/// 无状态 Bearer 令牌：MCP 令牌只用于 /mcp，不绑定具体资源，按只读/控制两种权限签发。
/// 令牌签名密钥独立于播放签名密钥，修改账号、密码或认证开关会一并吊销。
/// </summary>
internal sealed class McpTokenService
{
    public const string Version = "mcp1";
    private const int MaxExpiresInDays = 3650;
    private const int SignatureLength = 43;
    private readonly ConfigurationService _configuration;
    private readonly Func<DateTimeOffset> _clock;

    public McpTokenService(ConfigurationService configuration)
        : this(configuration, null)
    {
    }

    internal McpTokenService(ConfigurationService configuration, Func<DateTimeOffset>? clock)
    {
        _configuration = configuration;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public McpTokenResponse Issue(McpTokenRequest request)
    {
        var config = _configuration.GetAppConfig();
        if (!config.UseAuth)
        {
            throw new InvalidOperationException("请先启用访问认证并保存设置，MCP 令牌才会生效");
        }

        if (!TryParseScope(request.Scope, out var scope))
        {
            throw new InvalidOperationException("scope 只能为 read 或 control");
        }

        if (request.ExpiresInDays is < 0 or > MaxExpiresInDays)
        {
            throw new InvalidOperationException($"有效期必须在 0-{MaxExpiresInDays} 天之间，0 表示长期有效");
        }

        config = _configuration.EnsureMcpSigningKey();
        var exp = request.ExpiresInDays == 0
            ? 0
            : _clock().AddDays(request.ExpiresInDays).ToUnixTimeSeconds();
        return new McpTokenResponse
        {
            Token = $"{Version}.{ScopeName(scope)}.{FormatExp(exp)}.{Signature(config, scope, exp)}",
            Scope = ScopeName(scope),
            ExpiresAt = exp == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(exp)
        };
    }

    public bool TryValidate(string? token, out McpTokenIdentity identity)
    {
        identity = null!;
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            return false;
        }

        var parts = token.Split('.');
        if (parts.Length != 4 || parts[0] != Version || parts[3].Length != SignatureLength)
        {
            return false;
        }

        if (!TryParseScope(parts[1], out var scope) ||
            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var exp) ||
            exp < 0 || FormatExp(exp) != parts[2])
        {
            return false;
        }

        var config = _configuration.GetAppConfig();
        if (string.IsNullOrEmpty(config.McpSigningKey))
        {
            return false;
        }

        var expected = Signature(config, scope, exp);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(parts[3])))
        {
            return false;
        }

        var now = _clock().ToUnixTimeSeconds();
        if (exp != 0 && (exp < now || exp > 253402300799))
        {
            return false;
        }

        identity = new McpTokenIdentity(scope, exp == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(exp));
        return true;
    }

    internal static bool TryParseScope(string? value, out McpTokenScope scope)
    {
        switch (value)
        {
            case "read":
                scope = McpTokenScope.Read;
                return true;
            case "control":
                scope = McpTokenScope.Control;
                return true;
            default:
                scope = default;
                return false;
        }
    }

    internal static string ScopeName(McpTokenScope scope) => scope == McpTokenScope.Control ? "control" : "read";

    private static string FormatExp(long exp) => exp.ToString(CultureInfo.InvariantCulture);

    private static string Signature(AppConfig config, McpTokenScope scope, long exp)
    {
        var data = $"{Version}\n{ScopeName(scope)}\n{FormatExp(exp)}";
        return WebEncoders.Base64UrlEncode(
            HMACSHA256.HashData(DeriveKey(config), Encoding.UTF8.GetBytes(data)));
    }

    private static byte[] DeriveKey(AppConfig config) =>
        HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(config.McpSigningKey!),
            Encoding.UTF8.GetBytes($"{config.Username.Length}:{config.Username}{config.Password}"));
}
