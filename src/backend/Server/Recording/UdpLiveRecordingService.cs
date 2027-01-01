using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Net;
using System.Threading.Channels;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;
using Serilog;

namespace RtspRecServer.Server.Recording;

internal sealed record DirectUdpSource(
    bool IsRtp,
    IPAddress GroupAddress,
    int Port,
    IPAddress? LocalAddress,
    int? FecPort = null);

internal static class DirectUdpSourceParser
{
    public static bool TryParse(string url, out DirectUdpSource? source, out string error)
    {
        source = null;
        error = string.Empty;

        var value = url?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = "直播地址为空";
            return false;
        }

        var separator = value.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0)
        {
            error = "直播地址必须使用 rtp:// 或 udp://";
            return false;
        }

        var scheme = value[..separator].ToLowerInvariant();
        var isRtp = scheme == "rtp";
        if (!isRtp && scheme != "udp")
        {
            error = "直播地址必须使用 rtp:// 或 udp://";
            return false;
        }

        var rest = value[(separator + 3)..];
        var queryIndex = rest.IndexOf('?');
        var query = queryIndex >= 0 ? rest[(queryIndex + 1)..] : string.Empty;
        if (queryIndex >= 0)
        {
            rest = rest[..queryIndex];
        }

        var fragmentIndex = query.IndexOf('#');
        if (fragmentIndex >= 0)
        {
            query = query[..fragmentIndex];
        }

        var atIndex = rest.LastIndexOf('@');
        if (atIndex >= 0)
        {
            rest = rest[(atIndex + 1)..];
        }

        rest = rest.TrimEnd('/');

        if (rest.StartsWith("[", StringComparison.Ordinal))
        {
            error = "暂不支持 IPv6 组播地址";
            return false;
        }

        var colonIndex = rest.LastIndexOf(':');
        if (colonIndex <= 0 || colonIndex == rest.Length - 1)
        {
            error = "直播地址缺少端口";
            return false;
        }

        var host = rest[..colonIndex].Trim();
        var portText = rest[(colonIndex + 1)..].Trim();
        if (!IPAddress.TryParse(host, out var groupAddress) ||
            groupAddress.AddressFamily != AddressFamily.InterNetwork)
        {
            error = "直播地址必须是 IPv4 地址";
            return false;
        }

        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            error = "直播端口无效";
            return false;
        }

        IPAddress? localAddress = null;
        int? fecPort = null;
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equalsIndex = part.IndexOf('=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = Uri.UnescapeDataString(part[..equalsIndex]).Trim();
            if (key.Equals("fec", StringComparison.OrdinalIgnoreCase))
            {
                // 无效或非 RTP 源的 fec 参数静默忽略，由服务记录是否成功启用。
                if (isRtp &&
                    int.TryParse(Uri.UnescapeDataString(part[(equalsIndex + 1)..]).Trim(),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var parsedFecPort) &&
                    parsedFecPort is >= 1 and <= 65535)
                {
                    fecPort = parsedFecPort;
                }
                continue;
            }

            if (!key.Equals("localaddr", StringComparison.OrdinalIgnoreCase) &&
                !key.Equals("localaddress", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var localValue = Uri.UnescapeDataString(part[(equalsIndex + 1)..]).Trim();
            if (!IPAddress.TryParse(localValue, out var parsed) ||
                parsed.AddressFamily != AddressFamily.InterNetwork)
            {
                error = "localaddr 必须是 IPv4 地址";
                return false;
            }

            localAddress = parsed.Equals(IPAddress.Any) ? null : parsed;
        }

        source = new DirectUdpSource(isRtp, groupAddress, port, localAddress, fecPort);
        return true;
    }
}

public sealed class UdpLiveRecordingService : IRecordingService
{
    private static readonly TimeSpan DefaultInvalidDataTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultRetryDelayBase = TimeSpan.FromSeconds(2);
    private readonly UdpReceiveHub _receiverHub;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _invalidDataTimeout;
    private readonly int _maxIdleRecoveries;
    private readonly TimeSpan _retryDelayBase;

    public UdpLiveRecordingService()
        : this(TimeSpan.FromSeconds(30), maxIdleRecoveries: 5)
    {
    }

    internal UdpLiveRecordingService(
        TimeSpan idleTimeout, int maxIdleRecoveries, TimeSpan? retryDelayBase = null,
        UdpReceiveHub? receiverHub = null, TimeSpan? invalidDataTimeout = null)
    {
        _receiverHub = receiverHub ?? new UdpReceiveHub();
        _idleTimeout = idleTimeout;
        _invalidDataTimeout = invalidDataTimeout ?? DefaultInvalidDataTimeout;
        _maxIdleRecoveries = maxIdleRecoveries;
        _retryDelayBase = retryDelayBase ?? DefaultRetryDelayBase;
    }

    public Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false) => RecordCoreAsync(task, outputPath, onProgress, cancellationToken, output,
            resolveVideoResolution);

    internal Task<RecordingResult> ForwardAsync(RecordingTask task, Stream output, CancellationToken cancellationToken) =>
        RecordCoreAsync(task, string.Empty, null, cancellationToken, output, resolveVideoResolution: false);

    // 每个共享录制源一个消费线程。BatchedTsStream 同步分发，文件写入由各任务独立处理。
    internal Task<RecordingResult> ForwardRecordingAsync(RecordingTask task, BatchedTsStream output,
        CancellationToken cancellationToken, UdpReceptionStats reception, UdpRecordingBudget budget) =>
        Task.Factory.StartNew(
            () => RecordCoreAsync(task, string.Empty, null, cancellationToken, output, false, reception, budget),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    private async Task<RecordingResult> RecordCoreAsync(
        RecordingTask task, string outputPath, Action<RecordingProgress>? onProgress, CancellationToken cancellationToken,
        Stream? output, bool resolveVideoResolution, UdpReceptionStats? reception = null,
        UdpRecordingBudget? budget = null)
    {
        var bytesWritten = 0L;
        using var analysis = onProgress is null && !resolveVideoResolution
            ? null
            : new TsLiveAnalysisSession(task.TaskName, TsLiveAnalysisSession.StartupWarmupSeconds,
                resolveVideoResolution: resolveVideoResolution);
        if (analysis is not null)
        {
            reception ??= new UdpReceptionStats();
            analysis.ReadUdpReception = () => reception.Snapshot();
        }

        RecordingResult Finish(bool success, string? error, long bytes, bool retryableSourceFailure = false)
        {
            return new RecordingResult
            {
                Success = success,
                RetryableSourceFailure = retryableSourceFailure && !cancellationToken.IsCancellationRequested,
                ErrorMessage = error,
                BytesWritten = bytes,
                OutputPath = outputPath,
                TsCheck = analysis?.Complete(),
                Resolution = analysis?.Resolution
            };
        }

        if (!DirectUdpSourceParser.TryParse(task.Url, out var source, out var parseError) || source is null)
        {
            return Finish(false, parseError, bytesWritten);
        }

        try
        {
            if (output is null)
            {
                EnsureOutputPath(outputPath);
            }

            var groupAddress = UdpEndpointReceiver.IsMulticast(source.GroupAddress) ? source.GroupAddress : null;
            var fecPort = source.IsRtp && groupAddress is not null ? source.FecPort : null;
            if (source.FecPort is { } ignoredFecPort && fecPort is null)
            {
                Log.Information("RTP FEC 需要组播 RTP 源，忽略 fec 参数 {FecPort}，继续普通录制: {Url}", ignoredFecPort, task.Url);
            }

            await using var ownedFile = output is null
                ? new FileStream(
                    outputPath,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.Asynchronous)
                : null;
            await using var buffered = ownedFile is null ? null : new BufferedStream(ownedFile, 128 * 1024);
            var sink = output ?? buffered!;

            var lastProgress = DateTime.UtcNow;
            var idleRecoveries = 0;

            async ValueTask WritePayloadAsync(ReadOnlyMemory<byte> payload, long receivedTimestamp)
            {
                if (reception is not null && !reception.CanWrite(receivedTimestamp)) return;
                // 当前 TS 数据块写完再响应停录，与结束时排空重排窗口一致。
                await sink.WriteAsync(payload, CancellationToken.None);
                bytesWritten += payload.Length;
                analysis?.Append(payload.Span);

                if (onProgress is not null && DateTime.UtcNow - lastProgress >= TimeSpan.FromSeconds(1))
                {
                    onProgress(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
                    lastProgress = DateTime.UtcNow;
                }
            }

            var mediaBytes = budget?.MediaBytes ?? UdpSubscription.DefaultMaxBytes;
            var fecBytes = budget?.FecBytes ?? UdpSubscription.DefaultMaxBytes;
            while (!cancellationToken.IsCancellationRequested)
            {
                await using var subscription = _receiverHub.Subscribe(
                    groupAddress,
                    source.LocalAddress,
                    source.Port, mediaBytes / 2048, reception, mediaBytes);
                await using var fecSubscription = SubscribeFec(fecPort, groupAddress, source, task.Url, fecBytes);
                var mixedFec = fecPort == source.Port;
                using var stopFec = fecSubscription is null ? default : cancellationToken.UnsafeRegister(
                    static state => ((UdpSubscription)state!).StopReceiving(), fecSubscription);
                using var rtpFec = fecPort is { } configuredFecPort && (mixedFec || fecSubscription is not null)
                    ? new RtpFecDecoder(configuredFecPort, task.Url)
                    : null;
                using var rtpReorder = source.IsRtp ? new RtpReorderBuffer(fec: rtpFec, stats: reception) : null;
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var stopReceiving = cancellationToken.UnsafeRegister(
                    static state => ((UdpSubscription)state!).StopReceiving(), subscription);
                var fecMissingLogged = false;
                uint? lastSsrc = null;
                IPAddress? lastSourceAddress = null;
                long sourceChanges = 0;
                long ssrcChanges = 0;
                long missingSequences = 0;
                long oldPackets = 0;
                var idleTimedOut = false;
                var draining = false;
                long? invalidDataSince = null;

                async ValueTask WriteReorderedAsync(IReadOnlyList<BufferedRtpPacket> packets)
                {
                    try
                    {
                        foreach (var packet in packets)
                        {
                            await WritePayloadAsync(packet.Payload, packet.Datagram.ReceivedTimestamp);
                        }
                    }
                    finally
                    {
                        foreach (var packet in packets)
                        {
                            packet.Dispose();
                        }
                    }
                }

                // 写盘阻塞时两个端口都会积压，按接收时间合并，避免较新的 FEC 包提前触发重排超时。
                async Task DrainFecAsync(long throughTimestamp)
                {
                    if (fecSubscription is null || rtpReorder is null || rtpFec is null)
                    {
                        return;
                    }

                    while (fecSubscription.HasPacketThrough(throughTimestamp) && fecSubscription.TryRead(out var fecDatagram))
                    {
                        using (fecDatagram)
                        {
                            if (rtpFec.ProcessPacket(fecDatagram.Payload.Span, rtpReorder.ReferenceSequence, rtpReorder.BaseSequence))
                            {
                                await WriteReorderedAsync(rtpReorder.ReleaseDue(fecDatagram.ReceivedTimestamp));
                            }
                        }
                    }
                }

                async Task FlushReorderedAsync(bool reset = false)
                {
                    if (rtpReorder is not null)
                    {
                        await WriteReorderedAsync(rtpReorder.Flush());
                        missingSequences += rtpReorder.MissingSequences;
                        oldPackets += rtpReorder.OldPackets;
                        if (reset)
                        {
                            rtpReorder.Reset();
                            return;
                        }
                    }

                    if (missingSequences > 0 || oldPackets > 0 || sourceChanges > 1 || ssrcChanges > 1)
                    {
                        Log.Information(
                            "UDP 接收统计: 来源变化 {Sources} 次，SSRC 变化 {SsrcChanges} 次，跳过 {Missing} 个序列，丢弃 {Old} 个迟到或重复包: {Url}",
                            sourceChanges, ssrcChanges, missingSequences, oldPackets, task.Url);
                    }
                }

                while (true)
                {
                    if (!draining && cancellationToken.IsCancellationRequested)
                    {
                        subscription.StopReceiving();
                        draining = true;
                    }

                    UdpDatagram datagram;
                    try
                    {
                        if (subscription.TryRead(out var queued))
                        {
                            datagram = queued;
                        }
                        else if (draining)
                        {
                            break;
                        }
                        else if (budget.HasValue)
                        {
                            var delay = rtpReorder?.GetReleaseDelay(Stopwatch.GetTimestamp());
                            var releaseFirst = delay < _idleTimeout;
                            if (subscription.WaitForData(releaseFirst ? delay!.Value : _idleTimeout)) continue;
                            if (cancellationToken.IsCancellationRequested) continue;
                            if (releaseFirst)
                            {
                                await DrainFecAsync(Stopwatch.GetTimestamp());
                                await WriteReorderedAsync(rtpReorder!.ReleaseDue(Stopwatch.GetTimestamp()));
                                continue;
                            }

                            idleTimedOut = true;
                            Log.Warning("UDP 直播流超过 {Seconds} 秒无数据: {Url}", _idleTimeout.TotalSeconds, task.Url);
                            break;
                        }
                        else
                        {
                            idleCts.CancelAfter(_idleTimeout);
                            try
                            {
                                var delay = rtpReorder?.GetReleaseDelay(Stopwatch.GetTimestamp());
                                if (delay is { } remaining)
                                {
                                    using var reorderDeadline = CancellationTokenSource.CreateLinkedTokenSource(idleCts.Token);
                                    // CancelAfter 会截断亚毫秒部分，确保定时触发时窗口已经到期。
                                    reorderDeadline.CancelAfter(Math.Max(1, (int)Math.Ceiling(remaining.TotalMilliseconds)));
                                    datagram = await subscription.ReadAsync(reorderDeadline.Token);
                                }
                                else
                                {
                                    datagram = await subscription.ReadAsync(idleCts.Token);
                                }
                            }
                            finally
                            {
                                idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!idleCts.IsCancellationRequested && rtpReorder is not null)
                    {
                        await DrainFecAsync(Stopwatch.GetTimestamp());
                        await WriteReorderedAsync(rtpReorder.ReleaseDue(Stopwatch.GetTimestamp()));
                        continue;
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        Log.Warning("UDP 直播流超过 {Seconds} 秒无数据: {Url}", _idleTimeout.TotalSeconds, task.Url);
                        idleTimedOut = true;
                        break;
                    }
                    catch (OperationCanceledException)
                    {
                        continue;
                    }
                    catch (ChannelClosedException) when (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (ChannelClosedException ex)
                    {
                        Log.Error(ex, "UDP 接收循环已停止: {Url}", task.Url);
                        await FlushReorderedAsync();
                        return Finish(false, ex.InnerException?.Message ?? "UDP 接收已停止", bytesWritten,
                            RetryableSourceException.IsTransientNetworkError(ex.InnerException));
                    }

                    using (datagram)
                    {
                        await DrainFecAsync(datagram.ReceivedTimestamp);
                        var datagramSpan = datagram.Payload.Span;
                        var isFec = mixedFec && rtpFec is not null && rtpReorder is not null &&
                            rtpFec.ProcessPacket(datagramSpan, rtpReorder.ReferenceSequence, rtpReorder.BaseSequence);
                        if (isFec || !TryResolveTsPayload(
                                datagramSpan,
                                source.IsRtp,
                                out var dataOffset,
                                out var dataLength,
                                out var rtpSequence,
                                out var ssrc))
                        {
                            invalidDataSince ??= datagram.ReceivedTimestamp;
                            if (!draining && Stopwatch.GetElapsedTime(invalidDataSince.Value, datagram.ReceivedTimestamp) >= _invalidDataTimeout)
                            {
                                Log.Warning("UDP 直播源未返回有效的 MPEG-TS 数据: {Url}", task.Url);
                                await FlushReorderedAsync();
                                return Finish(false, "直播源返回内容不是 MPEG-TS", bytesWritten);
                            }

                            if (rtpReorder is not null)
                            {
                                await WriteReorderedAsync(rtpReorder.ReleaseDue(datagram.ReceivedTimestamp));
                            }
                            continue;
                        }

                        invalidDataSince = null;

                        var sourceAddress = datagram.SourceAddress;
                        if (sourceAddress is not null && !sourceAddress.Equals(lastSourceAddress))
                        {
                            if (lastSourceAddress is null)
                            {
                                if (ssrc.HasValue)
                                {
                                    Log.Information(
                                        "UDP 直播接收: 来源 {Source}:{SourcePort}，RTP SSRC 0x{Ssrc:X8}，初始序列 {Sequence}: {Url}",
                                        sourceAddress,
                                        datagram.SourcePort,
                                        ssrc.Value,
                                        rtpSequence ?? 0,
                                        task.Url);
                                }
                                else
                                {
                                    Log.Information(
                                        "UDP 直播接收: 来源 {Source}:{SourcePort}: {Url}",
                                        sourceAddress,
                                        datagram.SourcePort,
                                        task.Url);
                                }
                            }
                            else if (++sourceChanges == 1)
                            {
                                Log.Warning(
                                    "UDP 直播数据来源变化: {OldSource} -> {NewSource}: {Url}",
                                    lastSourceAddress,
                                    sourceAddress,
                                    task.Url);
                            }

                            lastSourceAddress = sourceAddress;
                        }

                        if (lastSsrc.HasValue && ssrc != lastSsrc)
                        {
                            if (ssrc.HasValue && ++ssrcChanges == 1)
                            {
                                Log.Information(
                                    "RTP SSRC 变化（{Old} -> {New}），重置乱序缓冲: {Url}",
                                    lastSsrc.Value,
                                    ssrc.Value,
                                    task.Url);
                            }

                            // RTP 源也允许回退到裸 TS，先写完旧序列，避免后到数据超越窗口。
                            await FlushReorderedAsync(reset: true);
                        }
                        lastSsrc = ssrc;

                        if (!fecMissingLogged && rtpReorder?.IsFecProbeExpired(datagram.ReceivedTimestamp) == true)
                        {
                            fecMissingLogged = true;
                            Log.Information(
                                "RTP FEC 端口 {FecPort} 在收流 5 秒内未收到有效纠错包，新缺口使用普通重排窗口，继续监听: {Url}",
                                fecPort, task.Url);
                        }

                        var payload = datagram.Payload.Slice(dataOffset, dataLength);
                        if (rtpSequence.HasValue && rtpReorder is not null &&
                            !rtpReorder.TryReleaseInOrder(rtpSequence.Value, datagram))
                        {
                            await WriteReorderedAsync(rtpReorder.Push(rtpSequence.Value, datagram, payload));
                        }
                        else
                        {
                            await WritePayloadAsync(payload, datagram.ReceivedTimestamp);
                        }
                    }
                }

                await DrainFecAsync(Stopwatch.GetTimestamp());
                await FlushReorderedAsync();

                if (!idleTimedOut)
                {
                    break;
                }

                idleRecoveries++;
                if (idleRecoveries > _maxIdleRecoveries)
                {
                    onProgress?.Invoke(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
                    return Finish(false, "直播流无数据超时", bytesWritten, retryableSourceFailure: true);
                }

                var retryDelay = TimeSpan.FromSeconds(Math.Min(_retryDelayBase.TotalSeconds * idleRecoveries, 10));
                Log.Warning(
                    "UDP 直播流中断，{Delay} 秒后重新加入（第 {Attempt}/{Max} 次）: {Url}",
                    retryDelay.TotalSeconds,
                    idleRecoveries,
                    _maxIdleRecoveries,
                    task.Url);
                onProgress?.Invoke(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
                try
                {
                    if (budget.HasValue)
                    {
                        if (cancellationToken.WaitHandle.WaitOne(retryDelay)) break;
                    }
                    else
                    {
                        await Task.Delay(retryDelay, cancellationToken);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            await sink.FlushAsync(CancellationToken.None);
            onProgress?.Invoke(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
            return Finish(!cancellationToken.IsCancellationRequested, null, bytesWritten);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            onProgress?.Invoke(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
            return Finish(false, null, bytesWritten);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "UDP 直播录制失败: {Url}", task.Url);
            return Finish(false, ex.Message, bytesWritten);
        }
    }

    private UdpSubscription? SubscribeFec(int? fecPort, IPAddress? groupAddress, DirectUdpSource source, string url, int fecBytes)
    {
        if (groupAddress is null || fecPort is not { } activeFecPort)
        {
            return null;
        }

        if (activeFecPort == source.Port)
        {
            return null;
        }

        try
        {
            return _receiverHub.Subscribe(groupAddress, source.LocalAddress, activeFecPort, fecBytes / 2048,
                maxBufferedBytes: fecBytes);
        }
        catch (Exception ex)
        {
            Log.Information(
                "RTP FEC 端口 {FecPort} 不可用，跳过独立 FEC 端口并继续普通录制: {Error}: {Url}",
                activeFecPort, ex.Message, url);
            return null;
        }
    }

    private static bool TryResolveTsPayload(
        ReadOnlySpan<byte> datagram,
        bool isRtp,
        out int offset,
        out int length,
        out ushort? rtpSequence,
        out uint? ssrc)
    {
        offset = 0;
        length = datagram.Length;
        rtpSequence = null;
        ssrc = null;
        if (length == 0)
        {
            return false;
        }

        if (isRtp && datagram[0] != 0x47)
        {
            if (!RtpPayloadParser.TryGetRtpPayloadSegment(datagram, out offset, out length))
            {
                return false;
            }

            rtpSequence = (ushort)((datagram[2] << 8) | datagram[3]);
            ssrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(8, 4));
        }

        return length > 0 && MpegTsValidator.LooksLikeMpegTs(datagram.Slice(offset, length));
    }

    private static void EnsureOutputPath(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }
}
