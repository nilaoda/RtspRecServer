using System.ComponentModel;
using System.Text;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

[McpServerToolType]
internal sealed class McpRecordingTools(ConfigurationService configuration, RecordingManager manager)
{
    [McpServerTool(Name = "list_recordings", ReadOnly = true, Idempotent = true)]
    [Description("列出录像目录中的文件（不包含正在录制的文件）。可选 query 按文件名搜索，limit 默认 50、最大 200。")]
    public string ListRecordings(
        [Description("可选，按文件名模糊搜索")] string? query = null,
        [Description("可选，最多返回条数，默认 50，最大 200")] int? limit = null)
    {
        var config = configuration.GetAppConfig();
        var recordPath = RecordingDiskStatus.ResolveRecordPath(config.RecordPath);
        if (!Directory.Exists(recordPath))
        {
            return "录像目录不存在或尚未创建。";
        }

        var activePaths = manager.GetActiveOutputPaths();
        var tasksByPath = manager.GetRecordingTasksByPath();
        var files = new DirectoryInfo(recordPath).EnumerateFiles()
            .Where(info => string.Equals(info.Extension, ".ts", StringComparison.OrdinalIgnoreCase))
            .Where(info => info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && !activePaths.Contains(info.FullName))
            .Select(info => RecordingManager.GetRecordingFileInfo(info, tasksByPath.GetValueOrDefault(RecordingManager.RecordingPathKey(info.FullName))))
            .OrderByDescending(file => file.RecordedAt)
            .ToList();
        if (!string.IsNullOrWhiteSpace(query))
        {
            var keyword = query.Trim();
            files = files.Where(file => file.FileName.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (files.Count == 0)
        {
            return "没有匹配的录像文件。";
        }

        var take = Math.Clamp(limit ?? 50, 1, 200);
        var timeZone = configuration.GetTimeZone();
        var builder = new StringBuilder();
        builder.AppendLine($"录像文件共 {files.Count} 个" + (files.Count > take ? $"，仅显示最新 {take} 个：" : "："));
        foreach (var file in files.Take(take))
        {
            builder.Append($"{file.FileName} | {McpToolFormatting.FormatBytes(file.FileSizeBytes)} | {McpToolFormatting.FormatTime(file.RecordedAt, timeZone)}");
            if (file.TaskId is { } taskId) builder.Append($" | 任务#{taskId}");
            if (file.IsProtected) builder.Append(" | 已保护");
            if (file.RecordedDurationSeconds is { } seconds) builder.Append($" | 时长 {FormatDuration(seconds)}");
            builder.AppendLine();
        }
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "delete_recordings", ReadOnly = false, Destructive = true, Idempotent = true)]
    [Description("删除录像文件（按文件名，可用 list_recordings 查询）。失败项会逐条返回原因；日志文件会一并按服务端规则清理。")]
    public string DeleteRecordings(
        [Description("要删除的录像文件名列表（不含目录）")] string[] fileNames)
    {
        if (fileNames is null || fileNames.Length == 0)
        {
            throw new McpException("请提供要删除的录像文件名");
        }

        var config = configuration.GetAppConfig();
        var recordPath = RecordingDiskStatus.ResolveRecordPath(config.RecordPath);
        var result = manager.DeleteRecordingFiles(recordPath, fileNames, "mcp");
        var builder = new StringBuilder();
        builder.AppendLine($"删除完成：成功 {result.Succeeded}，失败 {result.Failed}");
        foreach (var file in result.SucceededFiles) builder.AppendLine($"已删除: {file}");
        foreach (var failure in result.FailedItems) builder.AppendLine($"失败: {failure.FileName} — {failure.Reason}");
        return builder.ToString().TrimEnd();
    }

    [McpServerTool(Name = "set_recording_protection", ReadOnly = false, Destructive = false, Idempotent = true)]
    [Description("设置或解除录像文件的保护标记；受保护的录像不会被自动清理规则删除。")]
    public string SetRecordingProtection(
        [Description("录像文件名（不含目录）")] string fileName,
        [Description("true 保护，false 解除保护")] bool isProtected)
    {
        var config = configuration.GetAppConfig();
        var recordPath = RecordingDiskStatus.ResolveRecordPath(config.RecordPath);
        var error = manager.SetRecordingProtection(recordPath, fileName, isProtected);
        if (error is not null)
        {
            throw new McpException(error);
        }
        return $"已将 {fileName} 设为{(isProtected ? "受保护" : "未保护")}。";
    }

    private static string FormatDuration(double seconds)
    {
        var span = TimeSpan.FromSeconds(seconds);
        return span.TotalHours >= 24
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : span.ToString(@"hh\:mm\:ss");
    }
}
