using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

public sealed class RecordingBackgroundService : BackgroundService
{
    private readonly RecordingManager _manager;
    private readonly ConfigurationService _configurationService;
    private readonly RecordingTimerService _timerService;
    private readonly AutoRecService _autoRecService;
    private readonly WebSocketConnectionManager _connections;
    private readonly UpdateCheckState _updateCheckState;
    private readonly ILogger<RecordingBackgroundService> _logger;

    // 磁盘检查间隔：每 5 秒检查一次
    private int _diskCheckCounter = 0;
    private int _autoRecCounter = 0;
    private const int DiskCheckIntervalSeconds = 5;
    private const int AutoRecIntervalSeconds = 30;

    public RecordingBackgroundService(
        RecordingManager manager,
        ConfigurationService configurationService,
        RecordingTimerService timerService,
        AutoRecService autoRecService,
        WebSocketConnectionManager connections,
        UpdateCheckState updateCheckState,
        ILogger<RecordingBackgroundService> logger)
    {
        _manager = manager;
        _configurationService = configurationService;
        _timerService = timerService;
        _autoRecService = autoRecService;
        _connections = connections;
        _updateCheckState = updateCheckState;
        _logger = logger;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        var recordings = _manager.ShutdownAsync();
        await base.StopAsync(cancellationToken);
        try
        {
            await recordings.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("服务关闭超时，仍有 {Count} 个录制会话未完成收尾", _manager.ActiveCount);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("录制后台服务启动成功");

        await _manager.ReconcileInterruptedTasksAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                var config = _configurationService.GetAppConfig();

                _manager.StopSessionsDue(now);

                // 扫描定时规则，命中窗口则自动生成录制任务
                await _timerService.ScanAndGenerateAsync(now, stoppingToken);

                // EPG 自动录制：节目级匹配比定时窗口重，降低到 30 秒一次。
                if (++_autoRecCounter >= AutoRecIntervalSeconds)
                {
                    _autoRecCounter = 0;
                    // EPG 首次加载可能触发网络刷新，不能阻塞录制调度循环。
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _autoRecService.ScanAndSyncAsync(now, stoppingToken);
                        }
                        catch (OperationCanceledException)
                        {
                            // 应用停止
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "自动录制同步失败");
                        }
                    }, stoppingToken);
                }

                var tasks = _manager.GetAllTasks();
                _logger.LogDebug("录制调度循环开始，当前任务数: {TaskCount}", tasks.Count);

                // 推送系统状态（每 5 秒）
                if (++_diskCheckCounter >= DiskCheckIntervalSeconds)
                {
                    _diskCheckCounter = 0;
                    await PushSystemStatusAsync(config, stoppingToken);
                }

                var pending = tasks
                    .Where(t => t.Status == RecordingStatus.Pending)
                    .OrderBy(t => t.StartTime)
                    .ToList();

                foreach (var pendingTask in pending)
                {
                    var task = await _manager.PreparePendingRtspTaskAsync(pendingTask.Id, now, stoppingToken);
                    if (task is null || task.Status != RecordingStatus.Pending)
                    {
                        continue;
                    }
                    if (task.IsLive && task.EndTime <= now)
                    {
                        await _manager.FailMissedTaskAsync(task, stoppingToken);
                        continue;
                    }

                    if (RecordingManager.GetTimeWaitReason(task, now) is not null)
                    {
                        continue;
                    }

                    await _manager.TryStartTaskAsync(task, stoppingToken, config);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "录制调度异常: {ErrorMessage}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    private async Task PushSystemStatusAsync(AppConfig config, CancellationToken cancellationToken)
    {
        try
        {
            var disk = RecordingDiskStatus.Read(config.RecordPath);
            var update = _updateCheckState.Snapshot();
            var status = new SystemStatus
            {
                Version = AppVersion.Current,
                LatestVersion = update.LatestVersion,
                UpdateAvailable = update.UpdateAvailable,
                CurrentUser = Environment.UserName,
                SystemTime = DateTimeOffset.UtcNow,
                Disk = disk
            };
            await _connections.BroadcastSystemStatusAsync(status, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "推送系统状态失败");
        }
    }
}
