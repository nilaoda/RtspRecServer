using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

public sealed class RecordingTaskStore : IDisposable
{
    private readonly ConcurrentDictionary<long, RecordingTask> _tasks = new();
    private readonly Dictionary<long, RecordingTask> _pending = new();
    private readonly HashSet<long> _recordingIds = new();
    private readonly object _fileLock = new();
    private readonly object _stateLock = new();
    private readonly string _tasksPath;
    private readonly ILogger<RecordingTaskStore> _logger;
    private long _idSeed;
    private bool _stateDirty;
    private bool _progressDirty;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private TimeSpan _lastSave;
    private TimeSpan _retryAfter;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _saveTask;

    public RecordingTaskStore(ILogger<RecordingTaskStore> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, "tasks.json"))
    {
    }

    internal RecordingTaskStore(ILogger<RecordingTaskStore> logger, string tasksPath)
    {
        _logger = logger;
        _tasksPath = tasksPath;
        LoadFromDisk();
        _saveTask = Task.Run(PeriodicSaveAsync);
    }

    public IReadOnlyCollection<RecordingTask> GetAll()
    {
        return _tasks.Values.ToArray();
    }

    internal RecordingTask[] GetPending()
    {
        lock (_stateLock)
        {
            return _pending.Values.ToArray();
        }
    }

    internal (RecordingTask[] Tasks, int HistoryTotal) GetActive()
    {
        lock (_stateLock)
        {
            // 录制进度会替换任务对象，按 ID 读取最新版本，也包含重启后尚未处理的录制任务。
            var tasks = new RecordingTask[_pending.Count + _recordingIds.Count];
            _pending.Values.CopyTo(tasks, 0);
            var index = _pending.Count;
            foreach (var id in _recordingIds)
            {
                tasks[index++] = _tasks[id];
            }
            return (tasks, _tasks.Count - tasks.Length);
        }
    }

    public RecordingTask? GetById(long id)
    {
        return _tasks.TryGetValue(id, out var task) ? task : null;
    }

    public RecordingTask Add(RecordingTask task)
    {
        lock (_stateLock)
        {
            var id = Interlocked.Increment(ref _idSeed);
            var created = task with { Id = id };
            SetTask(id, created);
            _stateDirty = true;
            return created;
        }
    }

    public RecordingTask? TryUpdate(long id, Func<RecordingTask, RecordingTask?> update)
    {
        lock (_stateLock)
        {
            if (!_tasks.TryGetValue(id, out var current))
            {
                return null;
            }

            var updated = update(current);
            if (updated is null)
            {
                return null;
            }

            SetTask(id, updated);
            _stateDirty = true;
            return updated;
        }
    }

    // 快照不能只保存失败记录而漏掉同一次状态转换生成的待重试任务。
    internal RecordingTask? FinishRecording(RecordingTask finished, RecordingTask? retry)
    {
        lock (_stateLock)
        {
            SetTask(finished.Id, finished);
            _stateDirty = true;
            return retry is null ? null : Add(retry);
        }
    }

    internal RecordingTask? UpdateProgress(long id, long bytesWritten, TsCheckSummary? tsCheck, out RecordingTask? previous)
    {
        lock (_stateLock)
        {
            if (!_tasks.TryGetValue(id, out previous) || previous.Status != RecordingStatus.Recording)
            {
                return null;
            }

            var updated = previous with { BytesWritten = bytesWritten, TsCheck = tsCheck ?? previous.TsCheck };
            _tasks[id] = updated;
            _progressDirty = true;
            return updated;
        }
    }

    // 初始化或持有 _stateLock 时调用，改期也要替换待录索引中的旧任务。
    private void SetTask(long id, RecordingTask task)
    {
        _tasks[id] = task;
        if (task.Status == RecordingStatus.Pending)
        {
            _pending[id] = task;
        }
        else
        {
            _pending.Remove(id);
        }

        if (task.Status == RecordingStatus.Recording)
        {
            _recordingIds.Add(id);
        }
        else
        {
            _recordingIds.Remove(id);
        }
    }

    public bool Remove(long id)
    {
        lock (_stateLock)
        {
            var removed = _tasks.TryRemove(id, out _);
            if (removed)
            {
                _pending.Remove(id);
                _recordingIds.Remove(id);
                _stateDirty = true;
            }

            return removed;
        }
    }

    private async Task PeriodicSaveAsync()
    {
        while (!_cts.Token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token);
                SaveIfNeeded(_uptime.Elapsed);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "定时保存任务失败");
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _saveTask.GetAwaiter().GetResult();
            SaveIfNeeded(_uptime.Elapsed, force: true);
        }
        finally
        {
            _cts.Dispose();
        }
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_tasksPath))
        {
            return;
        }

        try
        {
            using var file = File.OpenRead(_tasksPath);
            var tasks = JsonSerializer.Deserialize(file, RtspJsonContext.Default.ListRecordingTask);
            if (tasks is null)
            {
                return;
            }

            foreach (var task in tasks)
            {
                SetTask(task.Id, task);
                _idSeed = Math.Max(_idSeed, task.Id);
            }
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "无法加载任务文件 {TasksPath}", _tasksPath);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "任务文件 {TasksPath} 格式错误", _tasksPath);
        }
    }

    internal void SaveIfNeeded(TimeSpan elapsed, bool force = false)
    {
        lock (_fileLock)
        {
            List<RecordingTask> snapshot;
            lock (_stateLock)
            {
                if (!_stateDirty && !_progressDirty)
                {
                    return;
                }

                // 状态变更在下一轮保存；只有进度变化时，最多每五分钟写一次全量快照。
                if (!force && (elapsed < _retryAfter || (!_stateDirty && elapsed - _lastSave < TimeSpan.FromMinutes(5))))
                {
                    return;
                }

                // 取快照时清标记，写盘期间发生的修改留给下一轮。
                snapshot = _tasks.Values.ToList();
                _stateDirty = false;
                _progressDirty = false;
            }

            try
            {
                snapshot.Sort((left, right) => left.Id.CompareTo(right.Id));
                var tempPath = _tasksPath + ".tmp";
                using (var file = File.Create(tempPath))
                {
                    JsonSerializer.Serialize(file, snapshot, RtspJsonContext.Default.ListRecordingTask);
                }
                File.Move(tempPath, _tasksPath, true);
                _lastSave = elapsed;
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _stateDirty = true;
                }
                _retryAfter = elapsed + TimeSpan.FromSeconds(30);
                _logger.LogWarning(ex, "无法保存任务文件 {TasksPath}", _tasksPath);
            }
        }
    }
}
