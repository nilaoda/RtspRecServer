using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services.Mcp;

/// <summary>写操作工具名单；read 令牌只能看到并调用名单之外的只读工具。</summary>
internal static class McpToolCatalog
{
    private static readonly HashSet<string> ControlToolNames = new(StringComparer.Ordinal)
    {
        "create_recording_task",
        "update_task_time",
        "stop_task",
        "retry_task",
        "delete_task",
        "delete_recordings",
        "set_recording_protection",
        "refresh_epg",
        "create_channel",
        "update_channel",
        "delete_channel",
        "create_autorec_rule",
        "update_autorec_rule",
        "delete_autorec_rule",
        "sync_autorec",
        "create_timer",
        "update_timer",
        "delete_timer",
        "update_config",
        "stop_tasks",
        "delete_tasks",
        "extend_live_tasks"
    };

    public static bool IsControl(string? name) => name is not null && ControlToolNames.Contains(name);
}

[McpServerToolType]
internal sealed class McpSystemTools(
    ConfigurationService configuration,
    UpdateCheckState updateCheckState,
    RecordingManager manager)
{
    [McpServerTool(Name = "get_system_status", ReadOnly = true, Idempotent = true)]
    [Description("获取服务版本、更新状态、业务时区、磁盘空间和当前任务数量等运行概览。")]
    public string GetSystemStatus()
    {
        var config = configuration.GetAppConfig();
        var disk = RecordingDiskStatus.Read(config.RecordPath);
        var update = updateCheckState.Snapshot();
        var active = manager.GetActiveTasks();
        var timeZone = configuration.GetTimeZone();
        var builder = new StringBuilder();
        builder.AppendLine($"站点: {config.SiteName}");
        builder.AppendLine($"版本: {AppVersion.Current}" + (update.UpdateAvailable && !string.IsNullOrEmpty(update.LatestVersion)
            ? $"（可更新到 {update.LatestVersion}）"
            : "（已是最新或未检测）"));
        builder.AppendLine($"业务时区: {config.TimeZone}");
        builder.AppendLine($"当前时间: {McpToolFormatting.FormatTime(DateTimeOffset.Now, timeZone)}");
        if (disk.TotalBytes > 0)
        {
            builder.AppendLine($"录制磁盘: 可用 {McpToolFormatting.FormatBytes(disk.FreeBytes)} / 总计 {McpToolFormatting.FormatBytes(disk.TotalBytes)}");
        }
        else
        {
            builder.AppendLine("录制磁盘: 空间信息不可用");
        }
        var pending = active.Items.Count(task => task.Status == RecordingStatus.Pending);
        var recording = active.Items.Count(task => task.Status == RecordingStatus.Recording);
        builder.AppendLine($"任务: 录制中 {recording}，待录 {pending}，历史 {active.HistoryTotal}");
        return builder.ToString().TrimEnd();
    }
}
