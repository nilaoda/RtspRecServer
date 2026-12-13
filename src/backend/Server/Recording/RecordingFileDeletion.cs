using Serilog;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

internal static class RecordingFileDeletion
{
    public static RecordingFileDeleteResult Delete(IEnumerable<string>? fileNames, Func<string, string?> tryDelete)
    {
        var requested = (fileNames ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            // 前导空格可能是实际文件名的一部分，不能把选中的录像映射到另一个文件。
            .Select(name => name.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? name : name.Trim(' '))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var succeeded = new List<string>(requested.Length);
        var failures = new List<RecordingFileDeleteFailure>();

        foreach (var fileName in requested)
        {
            var error = tryDelete(fileName);
            if (error is null)
            {
                succeeded.Add(fileName);
            }
            else
            {
                failures.Add(new RecordingFileDeleteFailure { FileName = fileName, Reason = error });
            }
        }

        return new RecordingFileDeleteResult
        {
            Succeeded = succeeded.Count,
            Failed = failures.Count,
            SucceededFiles = succeeded.ToArray(),
            FailedItems = failures.ToArray()
        };
    }

    public static string? TryDelete(string fullRoot, string fileName, IReadOnlySet<string> activePaths, string? clientIp)
    {
        var error = RecordingFileResolver.ResolveInactive(fullRoot, fileName, activePaths, "删除", out var fullPath);
        if (error is not null)
        {
            return error;
        }

        if (RecordingFileProtection.IsProtected(fullPath))
        {
            return "录像受保护，请先解除保护";
        }

        long size;
        try
        {
            size = new FileInfo(fullPath).Length;
            File.Delete(fullPath);
        }
        catch (FileNotFoundException)
        {
            return "文件不存在";
        }
        catch (IOException)
        {
            return "文件正在被使用";
        }
        catch (UnauthorizedAccessException)
        {
            return "没有删除权限";
        }

        Log.Information(
            "删除录像文件: {FileName}（{Bytes} 字节），来源 {ClientIp}",
            fileName,
            size,
            clientIp ?? "-");

        DeleteSidecarLog(fullPath, fullRoot);
        return null;
    }

    private static void DeleteSidecarLog(string fullPath, string fullRoot)
    {
        var logPath = Path.ChangeExtension(fullPath, ".log");
        if (!RecordingFileResolver.IsPathUnderRoot(fullRoot, logPath))
        {
            return;
        }

        try
        {
            var info = new FileInfo(logPath);
            if (!info.Exists || info.LinkTarget is not null)
            {
                return;
            }

            File.Delete(logPath);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "删除录像日志失败: {LogPath}", logPath);
        }
    }
}