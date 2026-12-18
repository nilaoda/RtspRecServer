namespace RtspRecServer.Shared;

/// <summary>签发 MCP 访问令牌的请求；仅支持 read / control 两种权限。</summary>
public sealed record McpTokenRequest
{
    public string Scope { get; init; } = "read";
    /// <summary>有效天数；0 表示长期有效。</summary>
    public int ExpiresInDays { get; init; }
}

public sealed record McpTokenResponse
{
    public string Token { get; init; } = string.Empty;
    public string Scope { get; init; } = "read";
    /// <summary>为空表示长期有效。</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}
