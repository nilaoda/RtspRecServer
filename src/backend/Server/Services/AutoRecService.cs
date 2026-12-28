using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Services.Epg;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

/// <summary>
/// 按 EPG 节目关键词自动创建/更新录制任务。
/// 任务以 规则 + EPG 节目 + 录制源 为唯一身份；用户手动改过时间的任务不再跟随。
/// </summary>
public sealed class AutoRecService
{
    private const int MaxSuppressedPrograms = 500;
    private readonly AutoRecRuleStore _ruleStore;
    private readonly ConfigurationService _configurationService;
    private readonly IEpgService _epgService;
    private readonly RecordingManager _recordingManager;
    private readonly ILogger<AutoRecService> _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public AutoRecService(
        AutoRecRuleStore ruleStore,
        ConfigurationService configurationService,
        IEpgService epgService,
        RecordingManager recordingManager,
        ILogger<AutoRecService> logger)
    {
        _ruleStore = ruleStore;
        _configurationService = configurationService;
        _epgService = epgService;
        _recordingManager = recordingManager;
        _logger = logger;
    }

    public List<AutoRecRule> GetAll() => _ruleStore.GetAll().OrderBy(rule => rule.Id).ToList();

    public AutoRecRule Create(AutoRecRuleUpsertRequest request)
    {
        var rule = ValidateAndBuild(request);
        var created = _ruleStore.Add(rule);
        _logger.LogInformation("自动录制规则创建成功，ID: {RuleId}, 名称: {Name}", created.Id, created.Name);
        return created;
    }

    public AutoRecRule? Update(long id, AutoRecRuleUpsertRequest request)
    {
        var validated = ValidateAndBuild(request);
        var updated = _ruleStore.TryUpdate(id, current => validated with
        {
            Id = current.Id,
            SuppressedProgramKeys = current.SuppressedProgramKeys,
            LastSyncAt = null,
            CreatedAt = current.CreatedAt
        });

        if (updated is not null)
        {
            // 旧配置生成的任务先清理，下一轮扫描按新关键词/绑定重新生成。
            _recordingManager.RemovePendingAutoRecTasksByRule(id);
            _logger.LogInformation("自动录制规则更新成功，ID: {RuleId}, 名称: {Name}", updated.Id, updated.Name);
        }
        return updated;
    }

    public bool Delete(long id)
    {
        var removed = _ruleStore.Remove(id);
        if (removed)
        {
            _recordingManager.RemovePendingAutoRecTasksByRule(id);
            _logger.LogInformation("自动录制规则删除成功，ID: {RuleId}", id);
        }
        return removed;
    }

    /// <summary>用户删除自动任务后记录抑制项，避免扫描再次创建同一节目/源。</summary>
    public void SuppressTask(RecordingTask task)
    {
        if (task.AutoRecRuleId is not { } ruleId || string.IsNullOrWhiteSpace(task.AutoRecProgramId))
        {
            return;
        }

        var key = ProgramKey(task.AutoRecProgramId, task.ChannelId);
        _ruleStore.TryUpdate(ruleId, rule =>
        {
            if (rule.SuppressedProgramKeys.Contains(key, StringComparer.Ordinal))
            {
                return rule;
            }

            var keys = rule.SuppressedProgramKeys
                .Append(key)
                .TakeLast(MaxSuppressedPrograms)
                .ToArray();
            return rule with { SuppressedProgramKeys = keys };
        });
    }

    /// <summary>由后台服务定期调用：匹配 EPG 并同步自动录制任务。</summary>
    public async Task ScanAndSyncAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await _syncLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        try
        {
            var rules = GetAll();
            if (rules.Count == 0)
            {
                return;
            }

            var epgChannels = await _epgService.GetAllChannelProgramsAsync();
            if (epgChannels.Count == 0)
            {
                return;
            }

            // XMLTV 可能为同一频道 ID 声明多个别名，保留首个频道即可，避免重复键导致整轮同步失败。
            var epgById = new Dictionary<string, EpgChannelWithPrograms>(StringComparer.Ordinal);
            foreach (var item in epgChannels)
            {
                epgById.TryAdd(item.Channel.Id, item);
            }
            var configuredChannels = _configurationService.GetChannels();
            var channelById = configuredChannels.ToDictionary(channel => channel.Id);
            foreach (var rule in rules.Where(rule => !rule.Enabled))
            {
                _recordingManager.RemovePendingAutoRecTasksByRule(rule.Id);
            }

            var tasks = _recordingManager.GetAllTasks();
            // 同一轮按规则 ID 依次匹配，后续规则也要看到本轮新建、改期和移除的任务。
            var activeTasks = tasks.Where(task => task.Status is RecordingStatus.Pending or RecordingStatus.Recording)
                .ToDictionary(task => task.Id);
            foreach (var rule in rules.Where(rule => rule.Enabled))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await SyncRuleAsync(rule, now, epgById, channelById, tasks, activeTasks, cancellationToken);
                    _ruleStore.TryUpdate(rule.Id, current => current with { LastSyncAt = now });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "自动录制规则 {RuleId} 同步失败", rule.Id);
                }
            }
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task SyncRuleAsync(
        AutoRecRule rule,
        DateTimeOffset now,
        IReadOnlyDictionary<string, EpgChannelWithPrograms> epgById,
        IReadOnlyDictionary<int, ChannelConfig> channelById,
        IReadOnlyCollection<RecordingTask> tasks,
        Dictionary<long, RecordingTask> activeTasks,
        CancellationToken cancellationToken)
    {
        var desiredKeys = new HashSet<string>(StringComparer.Ordinal);
        var existingByKey = tasks
            .Where(task => task.AutoRecRuleId == rule.Id && !string.IsNullOrWhiteSpace(task.AutoRecProgramId))
            .GroupBy(task => ProgramKey(task.AutoRecProgramId!, task.ChannelId), StringComparer.Ordinal)
            // 同一节目可能保留多次失败记录，改期和清理要作用于仍在等待或录制的那次。
            .ToDictionary(group => group.Key, group => group.FirstOrDefault(task => activeTasks.ContainsKey(task.Id)) ?? group.First(), StringComparer.Ordinal);
        var suppressed = rule.SuppressedProgramKeys.ToHashSet(StringComparer.Ordinal);

        foreach (var binding in rule.Bindings)
        {
            if (!epgById.TryGetValue(binding.EpgChannelId, out var epg))
            {
                continue;
            }

            var sourceChannels = binding.ChannelIds
                .Select(id => channelById.GetValueOrDefault(id))
                .Where(channel => channel is not null)
                .Cast<ChannelConfig>()
                .ToArray();
            if (sourceChannels.Length == 0)
            {
                continue;
            }

            foreach (var program in epg.Programs)
            {
                if (!Matches(program, rule.Keywords))
                {
                    continue;
                }

                var programStart = ToOffset(program.StartTime);
                var programEnd = ToOffset(program.EndTime);
                if (programEnd <= now || programStart > now.AddDays(rule.LookAheadDays))
                {
                    continue;
                }

                foreach (var channel in sourceChannels)
                {
                    var key = ProgramKey(program.Id, channel.Id);
                    desiredKeys.Add(key);
                    if (suppressed.Contains(key))
                    {
                        continue;
                    }

                    var isLive = LiveSourceClassifier.IsLive(channel.Url);
                    var plannedStart = programStart.AddMinutes(-rule.PreOffsetMinutes);
                    var plannedEnd = programEnd.AddMinutes(rule.PostOffsetMinutes);
                    if (plannedEnd <= now)
                    {
                        continue;
                    }

                    existingByKey.TryGetValue(key, out var existing);
                    var start = isLive && plannedStart < now ? now : plannedStart;
                    // 已经到点但仍在排队的直播任务不要每轮把开始时间继续往后推。
                    if (isLive && existing is { Status: RecordingStatus.Pending } && existing.StartTime <= now)
                    {
                        start = existing.StartTime;
                    }

                    if (start >= plannedEnd)
                    {
                        continue;
                    }

                    if (existing is not null)
                    {
                        if (existing.AutoRecOverride)
                        {
                            continue;
                        }

                        if (existing.Status == RecordingStatus.Recording)
                        {
                            // 已开始录制后不能移动开始时间，但节目结束时间变化时仍跟随。
                            if (existing.IsLive &&
                                plannedEnd > now &&
                                Math.Abs((existing.EndTime - plannedEnd).TotalSeconds) >= 1)
                            {
                                try
                                {
                                    var updated = await _recordingManager.UpdateAutoRecTaskEndTimeAsync(existing.Id, plannedEnd, cancellationToken);
                                    if (updated is not null)
                                    {
                                        activeTasks[existing.Id] = updated;
                                    }
                                }
                                catch (InvalidOperationException ex)
                                {
                                    _logger.LogDebug(ex, "自动录制任务 {TaskId} 结束时间更新失败：{Message}", existing.Id, ex.Message);
                                }
                            }
                            continue;
                        }

                        if (existing.Status != RecordingStatus.Pending)
                        {
                            continue;
                        }

                        if (Math.Abs((existing.StartTime - start).TotalSeconds) >= 1 ||
                            Math.Abs((existing.EndTime - plannedEnd).TotalSeconds) >= 1)
                        {
                            try
                            {
                                var updated = await _recordingManager.UpdateAutoRecTaskTimeAsync(existing.Id, start, plannedEnd, cancellationToken);
                                if (updated is not null)
                                {
                                    activeTasks[existing.Id] = updated;
                                }
                            }
                            catch (InvalidOperationException ex)
                            {
                                _logger.LogWarning("自动录制规则 {RuleId} 的任务 {TaskId} 未能改期，保留原时段：{Message}",
                                    rule.Id, existing.Id, ex.Message);
                            }
                        }
                        continue;
                    }

                    // 同频道已有任务完整覆盖目标时段时，不再创建重复任务。
                    if (activeTasks.Values.Any(task =>
                            task.ChannelId == channel.Id &&
                            task.StartTime <= start &&
                            task.EndTime >= plannedEnd))
                    {
                        continue;
                    }

                    try
                    {
                        var created = await _recordingManager.CreateAutoRecTaskAsync(new RecordingTaskCreateRequest
                        {
                            ChannelId = channel.Id,
                            StartTime = start,
                            EndTime = plannedEnd,
                            TaskName = program.Title.Trim()
                        }, new AutoRecTaskContext(rule.Id, program.Id, programStart, programEnd), cancellationToken);
                        activeTasks[created.Id] = created;
                        existingByKey[key] = created;
                        _logger.LogInformation(
                            "自动录制规则 {RuleId} 命中节目 {ProgramId}，任务 {TaskId}，源 {ChannelName}，时间 {Start} ~ {End}",
                            rule.Id, program.Id, created.Id, channel.Name, start, plannedEnd);
                    }
                    catch (InvalidOperationException ex)
                    {
                        _logger.LogDebug(ex, "自动录制规则 {RuleId} 创建任务被跳过：{Message}", rule.Id, ex.Message);
                    }
                }
            }
        }

        foreach (var existing in existingByKey.Values)
        {
            if (existing.Status != RecordingStatus.Pending || existing.AutoRecOverride)
            {
                continue;
            }

            var key = ProgramKey(existing.AutoRecProgramId!, existing.ChannelId);
            if (!desiredKeys.Contains(key) && _recordingManager.DeleteTask(existing.Id))
            {
                activeTasks.Remove(existing.Id);
            }
        }
    }

    private static bool Matches(EpgProgram program, IReadOnlyList<string> keywords)
    {
        if (keywords.Count == 0)
        {
            return false;
        }

        var text = $"{program.Title} {program.SubTitle}";
        return keywords.Any(keyword => text.Contains(keyword, StringComparison.OrdinalIgnoreCase));
    }

    private static DateTimeOffset ToOffset(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => new DateTimeOffset(value),
        DateTimeKind.Local => new DateTimeOffset(value),
        _ => new DateTimeOffset(value, TimeZoneInfo.Local.GetUtcOffset(value))
    };

    private static string ProgramKey(string programId, int channelId) => $"{programId}|{channelId}";

    private AutoRecRule ValidateAndBuild(AutoRecRuleUpsertRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("请填写规则名称");
        }

        var keywords = (request.Keywords ?? [])
            .Select(keyword => keyword?.Trim())
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray();
        if (keywords.Length == 0)
        {
            throw new InvalidOperationException("请至少填写一个关键词");
        }

        if (request.PreOffsetMinutes is < 0 or > 1440 ||
            request.PostOffsetMinutes is < 0 or > 1440)
        {
            throw new InvalidOperationException("录制余量需在 0 ~ 1440 分钟之间");
        }

        var configuredChannels = _configurationService.GetChannels();
        var configuredIds = configuredChannels.Select(channel => channel.Id).ToHashSet();
        var bindings = (request.Bindings ?? [])
            .Select(binding =>
            {
                var epgChannelId = binding.EpgChannelId?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(epgChannelId))
                {
                    throw new InvalidOperationException("请选择 EPG 频道");
                }

                var channelIds = (binding.ChannelIds ?? [])
                    .Where(id => id >= 0)
                    .Distinct()
                    .ToArray();
                if (channelIds.Length == 0)
                {
                    throw new InvalidOperationException("每个 EPG 频道至少绑定一个录制源");
                }

                var missing = channelIds.Where(id => !configuredIds.Contains(id)).ToArray();
                if (missing.Length > 0)
                {
                    throw new InvalidOperationException("绑定的录制源不存在或已被删除");
                }

                return new AutoRecBinding
                {
                    EpgChannelId = epgChannelId,
                    EpgChannelName = binding.EpgChannelName?.Trim() ?? string.Empty,
                    ChannelIds = channelIds
                };
            })
            .ToArray();

        if (bindings.Length == 0)
        {
            throw new InvalidOperationException("请至少绑定一个 EPG 频道");
        }

        if (bindings.Select(binding => binding.EpgChannelId).Distinct(StringComparer.Ordinal).Count() != bindings.Length)
        {
            throw new InvalidOperationException("同一个 EPG 频道只能绑定一次");
        }

        return new AutoRecRule
        {
            Name = name,
            Keywords = keywords,
            Bindings = bindings,
            PreOffsetMinutes = request.PreOffsetMinutes,
            PostOffsetMinutes = request.PostOffsetMinutes,
            Enabled = request.Enabled
        };
    }
}
