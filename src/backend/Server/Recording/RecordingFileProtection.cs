using System.Security.Cryptography;
using System.Text;

namespace RtspRecServer.Server.Recording;

internal static class RecordingFileProtection
{
    private static ReadOnlySpan<byte> Signature => "RtspRecServer:recording-protection:v1\n"u8;

    private static string MarkerPath(string fullPath)
    {
        const string suffix = ".lock";
        var name = Path.GetFileName(fullPath);
        if (Encoding.UTF8.GetByteCount(name) + suffix.Length <= 255)
        {
            return fullPath + suffix;
        }

        // 录像名本身可能已占满文件系统的单项长度；标记仍放在同一目录。
        var key = OperatingSystem.IsLinux() ? name : name.Normalize().ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Path.GetDirectoryName(fullPath)!, $".rtsp-{hash}.lock");
    }

    // FileInfo.Attributes 对不存在的文件返回 -1，避免列表查询为每个未保护文件抛异常。
    private static FileAttributes? GetMarkerAttributes(string markerPath)
    {
        var attributes = new FileInfo(markerPath).Attributes;
        return attributes == (FileAttributes)(-1) ? null : attributes;
    }

    public static bool IsProtected(string fullPath)
    {
        try
        {
            return GetMarkerAttributes(MarkerPath(fullPath)) is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public static string? TrySet(string rootPath, string fileName, bool isProtected, IReadOnlySet<string> activePaths)
    {
        var error = RecordingFileResolver.ResolveInactive(rootPath, fileName, activePaths, "操作", out var fullPath);
        if (error is not null)
        {
            return error;
        }

        var markerPath = MarkerPath(fullPath);
        try
        {
            if (GetMarkerAttributes(markerPath) is not { } attributes)
            {
                if (isProtected)
                {
                    using var stream = new FileStream(markerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write(Signature);
                }
                return null;
            }

            // 不跟随链接，不接管或删除用户原有的同名文件。
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 || !IsOwnMarker(markerPath))
            {
                return "保护标记异常，请检查同名 .lock 文件";
            }
            if (!isProtected)
            {
                File.Delete(markerPath);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "无法更改录像保护状态，请检查文件和目录权限";
        }
    }

    private static bool IsOwnMarker(string markerPath)
    {
        if (new FileInfo(markerPath).Length != Signature.Length)
        {
            return false;
        }

        using var stream = File.OpenRead(markerPath);
        Span<byte> content = stackalloc byte[Signature.Length];
        stream.ReadExactly(content);
        return content.SequenceEqual(Signature) && stream.ReadByte() == -1;
    }
}
