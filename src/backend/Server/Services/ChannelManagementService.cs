using RtspRecServer.Shared;

namespace RtspRecServer.Server.Services;

/// <summary>
/// 频道写操作的统一入口：串行化频道配置与诊断/播放状态变更，避免地址更新后仍沿用旧地址的检测或播放状态。
/// </summary>
internal sealed class ChannelManagementService(
    ConfigurationService configuration,
    ChannelProbeService probe,
    ChannelRecordingSimulation simulation,
    ChannelPlaybackService playback)
{
    private readonly object _syncRoot = new();

    public object SyncRoot => _syncRoot;

    public ChannelConfig Add(ChannelConfig channel)
    {
        lock (_syncRoot)
        {
            return configuration.AddChannel(channel);
        }
    }

    public ChannelImportResult Import(IReadOnlyList<ChannelImportItem>? items)
    {
        lock (_syncRoot)
        {
            return configuration.AddChannels(items);
        }
    }

    public ChannelConfig? Update(int id, ChannelConfig channel)
    {
        lock (_syncRoot)
        {
            var existing = configuration.GetChannels().FirstOrDefault(item => item.Id == id);
            var updated = configuration.UpdateChannel(id, channel);
            if (updated is null)
            {
                return null;
            }

            if (existing is null)
            {
                probe.InvalidateChannel(id);
                InvalidateRuntimeState([id]);
            }
            else if (existing.Url != updated.Url)
            {
                probe.HandleUrlChange(id, existing.Url, updated.Url);
                InvalidateRuntimeState([id]);
            }
            return updated;
        }
    }

    public bool Delete(int id)
    {
        lock (_syncRoot)
        {
            if (!configuration.DeleteChannel(id))
            {
                return false;
            }

            probe.InvalidateChannel(id);
            InvalidateRuntimeState([id]);
            return true;
        }
    }

    public ChannelBulkResult DeleteMany(IReadOnlyCollection<int>? ids)
    {
        lock (_syncRoot)
        {
            var result = configuration.DeleteChannels(ids);
            if (result.SucceededIds.Length > 0)
            {
                probe.InvalidateChannels(result.SucceededIds);
                InvalidateRuntimeState(result.SucceededIds);
            }
            return result;
        }
    }

    public ChannelBulkEditResult BulkEdit(IReadOnlyList<ChannelBulkEditItem>? items)
    {
        lock (_syncRoot)
        {
            var before = configuration.GetChannels().ToDictionary(channel => channel.Id);
            var result = configuration.BulkUpdateChannels(items);
            if (result.SucceededIds.Length > 0)
            {
                var after = configuration.GetChannels().ToDictionary(channel => channel.Id);
                var urlChanges = result.SucceededIds
                    .Where(id =>
                        before.TryGetValue(id, out var oldChannel)
                        && after.TryGetValue(id, out var updatedChannel)
                        && oldChannel.Url != updatedChannel.Url)
                    .Select(id => (Id: id, OldUrl: before[id].Url, NewUrl: after[id].Url))
                    .ToArray();
                if (urlChanges.Length > 0)
                {
                    probe.HandleUrlChanges(urlChanges.Select(change =>
                        (change.Id, (string?)change.OldUrl, (string?)change.NewUrl)));
                    InvalidateRuntimeState(urlChanges.Select(change => change.Id));
                }
            }
            return result;
        }
    }

    private void InvalidateRuntimeState(IEnumerable<int> channelIds)
    {
        var ids = channelIds.ToArray();
        simulation.InvalidateChannels(ids);
        playback.InvalidateChannels(ids);
    }
}
