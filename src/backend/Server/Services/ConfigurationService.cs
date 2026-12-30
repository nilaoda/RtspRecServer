using System.Globalization;
using System.Text.Json;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

public sealed class ConfigurationService
{
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly string _basePath;
    private readonly string _appConfigPath;
    private readonly string _channelsPath;
    private readonly AppConfig _bootConfig;

    public ConfigurationService()
        : this(AppContext.BaseDirectory)
    {
    }

    internal ConfigurationService(string basePath)
    {
        _basePath = basePath;
        _appConfigPath = Path.Combine(_basePath, "recsettings.json");
        _channelsPath = Path.Combine(_basePath, "channels.json");
        // 启动时生效的配置快照，用于提示哪些修改需要重启服务
        _bootConfig = GetAppConfig();
    }

    internal string BasePath => _basePath;

    public AppConfig GetAppConfig() => GetAppConfig(createIfMissing: true);

    internal AppConfig GetAppConfig(bool createIfMissing, bool ensurePlaybackKey = false)
    {
        _lock.EnterUpgradeableReadLock();
        try
        {
            if (!File.Exists(_appConfigPath))
            {
                if (!createIfMissing)
                {
                    return new AppConfig();
                }

                _lock.EnterWriteLock();
                try
                {
                    WriteJson(_appConfigPath, new AppConfig());
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
            }

            var json = File.ReadAllText(_appConfigPath);
            var config = DeserializeAppConfig(json);
            if (ensurePlaybackKey && config.UseAuth && string.IsNullOrEmpty(config.PlaybackSigningKey))
            {
                _lock.EnterWriteLock();
                try
                {
                    config = config with { PlaybackSigningKey = NewSigningKey() };
                    WriteJson(_appConfigPath, config);
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
            }
            return config;
        }
        finally
        {
            _lock.ExitUpgradeableReadLock();
        }
    }

    internal AppConfig EnsureMcpSigningKey()
    {
        _lock.EnterWriteLock();
        try
        {
            var current = LoadAppConfigForWrite();
            if (!string.IsNullOrEmpty(current.McpSigningKey))
            {
                return current;
            }

            var updated = current with { McpSigningKey = NewSigningKey() };
            WriteJson(_appConfigPath, updated);
            return updated;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    internal void RotateMcpSigningKey()
    {
        _lock.EnterWriteLock();
        try
        {
            var current = LoadAppConfigForWrite();
            WriteJson(_appConfigPath, current with { McpSigningKey = NewSigningKey() });
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private AppConfig LoadAppConfigForWrite() =>
        File.Exists(_appConfigPath)
            ? DeserializeAppConfig(File.ReadAllText(_appConfigPath))
            : new AppConfig();

    private static string NewSigningKey() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public AppConfig UpdateAppConfig(AppConfigUpdateRequest request)
    {
        _lock.EnterWriteLock();
        try
        {
            var current = LoadAppConfigForWrite();

            var siteName = request.SiteName is null ? current.SiteName : request.SiteName.Trim();
            if (siteName.Length > 40)
            {
                throw new InvalidOperationException("网站名称不能超过 40 个字符");
            }
            if (string.IsNullOrWhiteSpace(siteName))
            {
                siteName = "RTSP Hub";
            }

            var timeZone = request.TimeZone is null ? current.TimeZone : request.TimeZone.Trim();
            if (string.IsNullOrWhiteSpace(timeZone))
            {
                timeZone = "Asia/Shanghai";
            }
            if (!TryFindTimeZone(timeZone, out _))
            {
                throw new InvalidOperationException("时区无效，请填写 IANA 时区，例如 Asia/Shanghai");
            }

            var huaweiTimeOffsetHours = request.HuaweiTimeOffsetHours ?? current.HuaweiTimeOffsetHours;
            if (huaweiTimeOffsetHours is < -14 or > 14)
            {
                throw new InvalidOperationException("华为平台时区偏移必须在 -14 到 +14 小时之间");
            }

            var zteTimeOffsetHours = request.ZteTimeOffsetHours ?? current.ZteTimeOffsetHours;
            if (zteTimeOffsetHours is < -14 or > 14)
            {
                throw new InvalidOperationException("中兴平台时区偏移必须在 -14 到 +14 小时之间");
            }

            var port = request.Port ?? current.Port;
            if (port is < 1 or > 65535)
            {
                throw new InvalidOperationException("端口必须在 1-65535 之间");
            }

            var recordPath = request.RecordPath is null ? current.RecordPath : request.RecordPath.Trim();
            if (string.IsNullOrWhiteSpace(recordPath))
            {
                throw new InvalidOperationException("录制目录不能为空");
            }

            var host = request.Host is null ? current.Host : NormalizeHosts(request.Host);
            if (host.Length == 0)
            {
                throw new InvalidOperationException("监听地址不能为空");
            }

            var https = current.Https ?? new HttpsConfig();
            if (request.Https is { } httpsUpdate)
            {
                https = new HttpsConfig
                {
                    Enabled = httpsUpdate.Enabled ?? https.Enabled,
                    Port = httpsUpdate.Port ?? https.Port
                };
            }
            if (https.Port is < 1 or > 65535)
            {
                throw new InvalidOperationException("HTTPS 端口必须在 1-65535 之间");
            }
            if (https.Enabled && https.Port == port)
            {
                throw new InvalidOperationException("HTTPS 端口不能与监听端口相同");
            }

            var username = request.Username is null ? current.Username : request.Username.Trim();
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new InvalidOperationException("用户名不能为空");
            }

            // 密码为空表示保持原密码（前端不回显明文密码）
            var password = string.IsNullOrEmpty(request.Password) ? current.Password : request.Password;

            var maxRecordingTasks = request.MaxRecordingTasks ?? current.MaxRecordingTasks;
            if (maxRecordingTasks < 1)
            {
                throw new InvalidOperationException("最大并发收流数必须大于 0");
            }

            var maxRecordingWriters = request.MaxRecordingWriters ?? current.MaxRecordingWriters;
            if (maxRecordingWriters < 0)
            {
                throw new InvalidOperationException("最大同时写盘任务数不能小于 0");
            }

            var maxAutoRetries = request.MaxAutoRetries ?? current.MaxAutoRetries;
            if (maxAutoRetries is < 0 or > 5)
            {
                throw new InvalidOperationException("最大自动重试次数必须在 0-5 之间");
            }

            var hlsPlaybackConcurrency = request.HlsPlaybackConcurrency ?? current.HlsPlaybackConcurrency;
            if (hlsPlaybackConcurrency is < 1 or > 8)
            {
                throw new InvalidOperationException("HLS 回放分片并发数必须在 1-8 之间");
            }

            var taskErrorLogMaxEntries = request.TaskErrorLogMaxEntries ?? current.TaskErrorLogMaxEntries;
            if (taskErrorLogMaxEntries is < 100 or > 50_000)
            {
                throw new InvalidOperationException("实时错误日志上限必须在 100-50000 条之间");
            }

            var transport = string.IsNullOrWhiteSpace(request.RecordingTransport)
                ? current.RecordingTransport
                : request.RecordingTransport.Trim();
            if (transport is not ("MP2T/TCP" or "MP2T/RTP/TCP"))
            {
                throw new InvalidOperationException("不支持的封装方式");
            }

            var epg = current.Epg;
            if (request.Epg is { } epgUpdate)
            {
                var url = epgUpdate.Url is null ? epg.Url : epgUpdate.Url.Trim();
                if (string.IsNullOrWhiteSpace(url))
                {
                    throw new InvalidOperationException("节目表地址不能为空");
                }

                var updateTime = epgUpdate.UpdateTime is null ? epg.UpdateTime : epgUpdate.UpdateTime.Trim();
                if (!IsValidClock(updateTime))
                {
                    throw new InvalidOperationException("节目表更新时间格式必须为 HH:mm");
                }

                var refreshIntervalHours = epgUpdate.RefreshIntervalHours ?? epg.RefreshIntervalHours;
                if (refreshIntervalHours is < 1 or > 24)
                {
                    throw new InvalidOperationException("节目表自动刷新间隔必须在 1-24 小时之间");
                }

                var cacheHours = epgUpdate.CacheDurationHours ?? epg.CacheDurationHours;
                if (cacheHours is < 1 or > 24 * 30)
                {
                    throw new InvalidOperationException("节目表缓存时长必须在 1-720 小时之间");
                }

                epg = new EpgConfig
                {
                    Url = url,
                    UpdateTime = updateTime,
                    RefreshIntervalHours = refreshIntervalHours,
                    CacheDurationHours = cacheHours
                };
            }

            var updated = current with
            {
                SiteName = siteName,
                TimeZone = timeZone,
                HuaweiTimeOffsetHours = huaweiTimeOffsetHours,
                ZteTimeOffsetHours = zteTimeOffsetHours,
                Port = port,
                RecordPath = recordPath,
                Host = host,
                Https = https,
                UseAuth = request.UseAuth ?? current.UseAuth,
                Username = username,
                Password = password,
                PlaybackSigningKey = username != current.Username || password != current.Password ||
                    (request.UseAuth ?? current.UseAuth) != current.UseAuth ? null : current.PlaybackSigningKey,
                McpSigningKey = username != current.Username || password != current.Password ||
                    (request.UseAuth ?? current.UseAuth) != current.UseAuth ? null : current.McpSigningKey,
                MaxRecordingTasks = maxRecordingTasks,
                MaxRecordingWriters = maxRecordingWriters,
                MaxAutoRetries = maxAutoRetries,
                HlsPlaybackConcurrency = hlsPlaybackConcurrency,
                RecordingTransport = transport,
                AllowRtspPlaybackExtension = request.AllowRtspPlaybackExtension ?? current.AllowRtspPlaybackExtension,
                PreferRtspLiveRecording = request.PreferRtspLiveRecording ?? current.PreferRtspLiveRecording,
                WriteRecordingLog = request.WriteRecordingLog ?? current.WriteRecordingLog,
                TaskErrorLogMaxEntries = taskErrorLogMaxEntries,
                Epg = epg
            };
            WriteJson(_appConfigPath, updated);
            return updated;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public AppConfigView GetAppConfigView()
    {
        return ToView(GetAppConfig());
    }

    private AppConfigView ToView(AppConfig config)
    {
        return new AppConfigView
        {
            SiteName = config.SiteName,
            TimeZone = config.TimeZone,
            HuaweiTimeOffsetHours = config.HuaweiTimeOffsetHours,
            ZteTimeOffsetHours = config.ZteTimeOffsetHours,
            Port = config.Port,
            RecordPath = config.RecordPath,
            Host = config.Host,
            Https = config.Https ?? new HttpsConfig(),
            UseAuth = config.UseAuth,
            Username = config.Username,
            HasPassword = !string.IsNullOrEmpty(config.Password),
            HasMcpSigningKey = !string.IsNullOrEmpty(config.McpSigningKey),
            MaxRecordingTasks = config.MaxRecordingTasks,
            MaxRecordingWriters = config.MaxRecordingWriters,
            MaxAutoRetries = config.MaxAutoRetries,
            HlsPlaybackConcurrency = config.HlsPlaybackConcurrency,
            RecordingTransport = config.RecordingTransport,
            AllowRtspPlaybackExtension = config.AllowRtspPlaybackExtension,
            PreferRtspLiveRecording = config.PreferRtspLiveRecording,
            WriteRecordingLog = config.WriteRecordingLog,
            TaskErrorLogMaxEntries = config.TaskErrorLogMaxEntries,
            Epg = config.Epg,
            RestartRequiredFields = GetRestartRequiredFields(config)
        };
    }

    private string[] GetRestartRequiredFields(AppConfig config)
    {
        var fields = new List<string>(3);
        if (config.Port != _bootConfig.Port)
        {
            fields.Add("port");
        }
        if (!HostsEqual(config.Host, _bootConfig.Host))
        {
            fields.Add("host");
        }
        var https = config.Https ?? new HttpsConfig();
        var bootHttps = _bootConfig.Https ?? new HttpsConfig();
        if (https.Enabled != bootHttps.Enabled || https.Port != bootHttps.Port)
        {
            fields.Add("https");
        }
        return fields.ToArray();
    }

    private static string[] NormalizeHosts(IEnumerable<string> hosts) =>
        ListenAddressResolver.NormalizeHosts(hosts);

    private static string? NormalizeGroup(string? group)
    {
        var trimmed = group?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private static bool HostsEqual(string[] left, string[] right)
    {
        if (left.Length != right.Length)
        {
            return false;
        }
        return left
            .Select(host => host.Trim())
            .OrderBy(host => host, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(
                right.Select(host => host.Trim()).OrderBy(host => host, StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsValidClock(string value)
    {
        return TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    public TimeZoneInfo GetTimeZone() => ResolveTimeZone(GetAppConfig().TimeZone);

    public TimeZoneInfo GetPlaybackTimeZone(string sourceUrl) =>
        PlaybackPlatformResolver.ResolveTimeZone(sourceUrl, GetAppConfig());

    /// <summary>解析配置的业务时区；无效或缺少 tzdata 时回退到 Asia/Shanghai/UTC+8。</summary>
    public static TimeZoneInfo ResolveTimeZone(string? id)
    {
        if (TryFindTimeZone(id, out var timeZone))
        {
            return timeZone;
        }

        return TryFindTimeZone("Asia/Shanghai", out var fallback)
            ? fallback
            : TimeZoneInfo.CreateCustomTimeZone("UTC+08:00", TimeSpan.FromHours(8), "UTC+08:00", "UTC+08:00");
    }

    private static bool TryFindTimeZone(string? id, out TimeZoneInfo timeZone)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try
            {
                timeZone = TimeZoneInfo.FindSystemTimeZoneById(id);
                return true;
            }
            catch
            {
                // 无效时区按默认值处理
            }

            // 精简容器可能没有 tzdata，Asia/Shanghai 使用固定 UTC+8 兜底。
            if (string.Equals(id, "Asia/Shanghai", StringComparison.OrdinalIgnoreCase))
            {
                timeZone = TimeZoneInfo.CreateCustomTimeZone(
                    "UTC+08:00", TimeSpan.FromHours(8), "UTC+08:00", "UTC+08:00");
                return true;
            }
        }

        timeZone = TimeZoneInfo.Utc;
        return false;
    }

    public List<ChannelConfig> GetChannels() => GetChannels(createIfMissing: true);

    internal List<ChannelConfig> GetChannels(bool createIfMissing)
    {
        _lock.EnterUpgradeableReadLock();
        try
        {
            if (!File.Exists(_channelsPath))
            {
                if (!createIfMissing)
                {
                    return [];
                }

                _lock.EnterWriteLock();
                try
                {
                    WriteJson(_channelsPath, new List<ChannelConfig>());
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
            }

            var json = File.ReadAllText(_channelsPath);
            return JsonSerializer.Deserialize(json, RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>();
        }
        finally
        {
            _lock.ExitUpgradeableReadLock();
        }
    }

    public ChannelConfig AddChannel(ChannelConfig channel)
    {
        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();

            var nextId = channels.Count == 0 ? 0 : channels.Max(c => c.Id) + 1;
            var created = channel with { Id = nextId, Group = NormalizeGroup(channel.Group) };
            channels.Add(created);
            WriteJson(_channelsPath, channels);
            return created;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public ChannelImportResult AddChannels(IReadOnlyList<ChannelImportItem>? items)
    {
        if (items is null || items.Count == 0)
        {
            throw new InvalidOperationException("没有可导入的频道");
        }

        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();

            var nextId = channels.Count == 0 ? 0 : channels.Max(c => c.Id) + 1;
            var created = new List<ChannelConfig>(items.Count);
            foreach (var item in items)
            {
                if (item is null)
                {
                    throw new InvalidOperationException("频道名称和地址不能为空");
                }

                var name = item.Name?.Trim() ?? string.Empty;
                var url = item.Url?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    throw new InvalidOperationException("频道名称和地址不能为空");
                }

                var channel = new ChannelConfig
                {
                    Id = nextId++,
                    Name = name,
                    Url = url,
                    Group = NormalizeGroup(item.Group)
                };
                channels.Add(channel);
                created.Add(channel);
            }

            WriteJson(_channelsPath, channels);
            return new ChannelImportResult
            {
                AddedCount = created.Count,
                Channels = created
            };
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public ChannelBulkEditResult BulkUpdateChannels(IReadOnlyList<ChannelBulkEditItem>? items)
    {
        if (items is null || items.Count == 0)
        {
            throw new InvalidOperationException("没有可更新的频道");
        }

        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();

            var indexById = new Dictionary<int, int>();
            for (var index = 0; index < channels.Count; index++)
            {
                indexById[channels[index].Id] = index;
            }

            var succeededIds = new List<int>();
            var failures = new List<ChannelBulkEditFailure>();
            var seenIds = new HashSet<int>();
            var changed = false;

            foreach (var item in items)
            {
                if (item is null)
                {
                    failures.Add(new ChannelBulkEditFailure { Id = 0, Message = "更新项不能为空" });
                    continue;
                }

                if (!indexById.TryGetValue(item.Id, out var channelIndex))
                {
                    failures.Add(new ChannelBulkEditFailure { Id = item.Id, Message = "频道不存在" });
                    continue;
                }

                if (!seenIds.Add(item.Id))
                {
                    failures.Add(new ChannelBulkEditFailure { Id = item.Id, Message = "频道 ID 重复" });
                    continue;
                }

                var current = channels[channelIndex];
                var hasFields = item.Name is not null
                    || item.Url is not null
                    || item.Group is not null
                    || item.ClearGroup;
                if (!hasFields)
                {
                    failures.Add(new ChannelBulkEditFailure { Id = item.Id, Message = "没有要更新的字段" });
                    continue;
                }

                var name = current.Name;
                var url = current.Url;
                var group = current.Group;
                string? error = null;

                if (item.Name is not null)
                {
                    var trimmed = item.Name.Trim();
                    if (trimmed.Length == 0)
                    {
                        error = "频道名称不能为空";
                    }
                    else
                    {
                        name = trimmed;
                    }
                }

                if (error is null && item.Url is not null)
                {
                    var trimmed = item.Url.Trim();
                    if (trimmed.Length == 0)
                    {
                        error = "频道地址不能为空";
                    }
                    else
                    {
                        url = trimmed;
                    }
                }

                if (error is not null)
                {
                    failures.Add(new ChannelBulkEditFailure { Id = item.Id, Message = error });
                    continue;
                }

                if (item.ClearGroup)
                {
                    group = null;
                }
                else if (item.Group is not null)
                {
                    group = NormalizeGroup(item.Group);
                }

                if (name != current.Name || url != current.Url || group != current.Group)
                {
                    channels[channelIndex] = current with { Name = name, Url = url, Group = group };
                    changed = true;
                }

                succeededIds.Add(item.Id);
            }

            if (changed)
            {
                WriteJson(_channelsPath, channels);
            }

            return new ChannelBulkEditResult
            {
                Succeeded = succeededIds.Count,
                Failed = failures.Count,
                SucceededIds = succeededIds.ToArray(),
                FailedItems = failures.ToArray()
            };
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public ChannelConfig? UpdateChannel(int id, ChannelConfig channel)
    {
        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();

            var index = channels.FindIndex(c => c.Id == id);
            if (index < 0)
            {
                return null;
            }

            var updated = channel with { Id = id, Group = NormalizeGroup(channel.Group) };
            channels[index] = updated;
            WriteJson(_channelsPath, channels);
            return updated;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public bool DeleteChannel(int id)
    {
        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();

            var removed = channels.RemoveAll(c => c.Id == id) > 0;
            if (removed)
            {
                WriteJson(_channelsPath, channels);
            }

            return removed;
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    public ChannelBulkResult DeleteChannels(IReadOnlyCollection<int>? ids)
    {
        var requestedIds = (ids ?? [])
            .Where(id => id >= 0)
            .Distinct()
            .ToArray();
        if (requestedIds.Length == 0)
        {
            return new ChannelBulkResult();
        }

        _lock.EnterWriteLock();
        try
        {
            var channels = File.Exists(_channelsPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(_channelsPath), RtspJsonContext.Default.ListChannelConfig) ?? new List<ChannelConfig>()
                : new List<ChannelConfig>();
            var existingIds = channels.Select(channel => channel.Id).ToHashSet();
            var succeededIds = requestedIds.Where(existingIds.Contains).ToArray();
            var failedIds = requestedIds.Where(id => !existingIds.Contains(id)).ToArray();

            if (succeededIds.Length > 0)
            {
                var succeededSet = succeededIds.ToHashSet();
                channels.RemoveAll(channel => succeededSet.Contains(channel.Id));
                WriteJson(_channelsPath, channels);
            }

            return new ChannelBulkResult
            {
                Succeeded = succeededIds.Length,
                Failed = failedIds.Length,
                SucceededIds = succeededIds,
                FailedIds = failedIds
            };
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    private static AppConfig DeserializeAppConfig(string json)
    {
        var config = JsonSerializer.Deserialize(json, RtspJsonContext.Default.AppConfig) ?? new AppConfig();
        // 源生成器会把缺失的布尔字段写成 false；旧配置应默认开启录制日志。
        if (!json.Contains("\"writeRecordingLog\"", StringComparison.OrdinalIgnoreCase))
        {
            config = config with { WriteRecordingLog = true };
        }

        // 兼容旧配置缺失或为空的字段，避免运行期拿到 null/0
        if (config.Port is < 1 or > 65535)
        {
            config = config with { Port = 8080 };
        }
        if (string.IsNullOrWhiteSpace(config.RecordPath))
        {
            config = config with { RecordPath = "./records" };
        }
        if (string.IsNullOrWhiteSpace(config.SiteName))
        {
            config = config with { SiteName = "RTSP Hub" };
        }
        if (!TryFindTimeZone(config.TimeZone, out _))
        {
            config = config with { TimeZone = "Asia/Shanghai" };
        }
        // Missing numeric fields deserialize as zero; restore platform defaults for legacy configs.
        if (!json.Contains("\"huaweiTimeOffsetHours\"", StringComparison.OrdinalIgnoreCase) ||
            config.HuaweiTimeOffsetHours is < -14 or > 14)
        {
            config = config with { HuaweiTimeOffsetHours = 8 };
        }
        if (!json.Contains("\"zteTimeOffsetHours\"", StringComparison.OrdinalIgnoreCase) ||
            config.ZteTimeOffsetHours is < -14 or > 14)
        {
            config = config with { ZteTimeOffsetHours = 0 };
        }
        var hosts = NormalizeHosts(config.Host ?? []);
        if (hosts.Length == 0)
        {
            hosts = ["0.0.0.0"];
        }
        if (config.Host is null || !hosts.SequenceEqual(config.Host, StringComparer.OrdinalIgnoreCase))
        {
            config = config with { Host = hosts };
        }
        if (string.IsNullOrWhiteSpace(config.Username))
        {
            config = config with { Username = "admin" };
        }
        if (string.IsNullOrEmpty(config.Password))
        {
            config = config with { Password = "admin" };
        }
        if (config.MaxRecordingTasks < 1)
        {
            config = config with { MaxRecordingTasks = 5 };
        }
        if (config.MaxRecordingWriters < 0)
        {
            config = config with { MaxRecordingWriters = 0 };
        }
        if (config.MaxAutoRetries is < 0 or > 5)
        {
            config = config with { MaxAutoRetries = 0 };
        }
        if (config.HlsPlaybackConcurrency is < 1 or > 8)
        {
            config = config with { HlsPlaybackConcurrency = 2 };
        }
        if (config.TaskErrorLogMaxEntries is < 100 or > 50_000)
        {
            config = config with { TaskErrorLogMaxEntries = 10_000 };
        }
        if (string.IsNullOrWhiteSpace(config.RecordingTransport))
        {
            config = config with { RecordingTransport = "MP2T/TCP" };
        }

        var defaults = new EpgConfig();
        var epg = config.Epg ?? defaults;
        var epgUrl = string.IsNullOrWhiteSpace(epg.Url) ? defaults.Url : epg.Url;
        var updateTime = IsValidClock(epg.UpdateTime) ? epg.UpdateTime : defaults.UpdateTime;
        var refreshIntervalHours = epg.RefreshIntervalHours is < 1 or > 24
            ? defaults.RefreshIntervalHours
            : epg.RefreshIntervalHours;
        var cacheHours = epg.CacheDurationHours is < 1 or > 720 ? defaults.CacheDurationHours : epg.CacheDurationHours;
        if (epg.Url != epgUrl || epg.UpdateTime != updateTime
            || epg.RefreshIntervalHours != refreshIntervalHours || epg.CacheDurationHours != cacheHours)
        {
            config = config with
            {
                Epg = new EpgConfig
                {
                    Url = epgUrl,
                    UpdateTime = updateTime,
                    RefreshIntervalHours = refreshIntervalHours,
                    CacheDurationHours = cacheHours
                }
            };
        }

        return config;
    }

    private static void WriteJson<T>(string path, T value)
    {
        var typeInfo = RtspJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"JsonTypeInfo not found for {typeof(T).Name}");
        var json = JsonSerializer.Serialize(value, typeInfo);
        var tempPath = path + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, path, true);
    }
}
