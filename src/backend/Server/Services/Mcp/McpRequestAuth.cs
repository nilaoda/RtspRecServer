namespace RtspRecServer.Server.Services.Mcp;

/// <summary>当前 /mcp 请求的令牌权限，由认证中间件写入 HttpContext.Items。</summary>
internal sealed record McpRequestAuth(McpTokenScope Scope)
{
    public const string ContextItemKey = "RtspRecServer.McpAuth";

    public static void Set(HttpContext context, McpTokenScope scope) =>
        context.Items[ContextItemKey] = new McpRequestAuth(scope);

    /// <summary>未启用认证时中间件写入 Control；缺失上下文时默认按最小权限 Read 处理。</summary>
    public static McpTokenScope GetScope(IServiceProvider? services)
    {
        var accessor = services?.GetService(typeof(IHttpContextAccessor)) as IHttpContextAccessor;
        return accessor?.HttpContext?.Items[ContextItemKey] is McpRequestAuth auth
            ? auth.Scope
            : McpTokenScope.Read;
    }
}
