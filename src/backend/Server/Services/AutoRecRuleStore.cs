using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

/// <summary>自动录制规则持久化存储（autorec.json），与定时规则相同的原子落盘策略。</summary>
public sealed class AutoRecRuleStore : IDisposable
{
    private readonly ConcurrentDictionary<long, AutoRecRule> _rules = new();
    private readonly object _fileLock = new();
    private readonly object _stateLock = new();
    private readonly string _rulesPath;
    private readonly ILogger<AutoRecRuleStore> _logger;
    private long _idSeed;
    private bool _isDirty;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _saveTask;

    public AutoRecRuleStore(ILogger<AutoRecRuleStore> logger)
        : this(logger, Path.Combine(AppContext.BaseDirectory, "autorec.json"))
    {
    }

    internal AutoRecRuleStore(ILogger<AutoRecRuleStore> logger, string rulesPath)
    {
        _logger = logger;
        _rulesPath = rulesPath;
        LoadFromDisk();
        _saveTask = Task.Run(PeriodicSaveAsync);
    }

    public IReadOnlyCollection<AutoRecRule> GetAll() => _rules.Values.ToArray();

    public AutoRecRule? GetById(long id) => _rules.TryGetValue(id, out var rule) ? rule : null;

    public AutoRecRule Add(AutoRecRule rule)
    {
        lock (_stateLock)
        {
            var id = Interlocked.Increment(ref _idSeed);
            var created = rule with { Id = id };
            _rules[created.Id] = created;
            _isDirty = true;
            return created;
        }
    }

    public AutoRecRule? TryUpdate(long id, Func<AutoRecRule, AutoRecRule?> update)
    {
        lock (_stateLock)
        {
            if (!_rules.TryGetValue(id, out var current))
            {
                return null;
            }

            var updated = update(current);
            if (updated is null)
            {
                return null;
            }

            _rules[id] = updated;
            _isDirty = true;
            return updated;
        }
    }

    public bool Remove(long id)
    {
        lock (_stateLock)
        {
            var removed = _rules.TryRemove(id, out _);
            if (removed)
            {
                _isDirty = true;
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
                await Task.Delay(TimeSpan.FromMinutes(1), _cts.Token);
                if (_isDirty)
                {
                    PersistSnapshot();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "自动录制规则定时保存失败");
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            if (_isDirty)
            {
                PersistSnapshot();
            }
            _saveTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略关闭时的异常
        }
        _cts.Dispose();
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_rulesPath))
        {
            return;
        }

        lock (_fileLock)
        {
            try
            {
                var json = File.ReadAllText(_rulesPath);
                var rules = JsonSerializer.Deserialize(json, RtspJsonContext.Default.ListAutoRecRule) ?? [];
                foreach (var rule in rules)
                {
                    _rules[rule.Id] = rule;
                }

                if (rules.Count > 0)
                {
                    _idSeed = rules.Max(rule => rule.Id);
                }
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "无法加载自动录制规则文件 {RulesPath}", _rulesPath);
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "自动录制规则文件 {RulesPath} 格式错误", _rulesPath);
            }
        }
    }

    private void PersistSnapshot()
    {
        lock (_fileLock)
        {
            _isDirty = false;
            try
            {
                var snapshot = _rules.Values.OrderBy(rule => rule.Id).ToList();
                var json = JsonSerializer.Serialize(snapshot, RtspJsonContext.Default.ListAutoRecRule);
                var tempPath = _rulesPath + ".tmp";
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, _rulesPath, true);
            }
            catch (IOException ex)
            {
                _isDirty = true;
                _logger.LogWarning(ex, "无法保存自动录制规则文件 {RulesPath}", _rulesPath);
            }
            catch (UnauthorizedAccessException ex)
            {
                _isDirty = true;
                _logger.LogWarning(ex, "没有权限保存自动录制规则文件 {RulesPath}", _rulesPath);
            }
        }
    }
}
