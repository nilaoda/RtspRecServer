using System.Reflection;

namespace RtspRecServer.Shared;

/// <summary>
/// 应用版本号（取自程序集版本，与 csproj 的 Version 保持一致）
/// </summary>
public static class AppVersion
{
    public static string Current { get; } =
        Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
}
