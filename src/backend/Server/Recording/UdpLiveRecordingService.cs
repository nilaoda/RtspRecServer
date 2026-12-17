using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
        Stream? output = null) => RecordCoreAsync(task, outputPath, onProgress, cancellationToken, output);

    internal Task<RecordingResult> ForwardAsync(RecordingTask task, Stream output, CancellationToken cancellationToken) =>
        RecordCoreAsync(task, string.Empty, null, cancellationToken, output);

    private async Task<RecordingResult> RecordCoreAsync(
        RecordingTask task, string outputPath, Action<RecordingProgress>? onProgress, CancellationToken cancellationToken, Stream? output)
    {
        var bytesWritten = 0L;
        using var analysis = onProgress is null
            ? null
            : new TsLiveAnalysisSession(task.TaskName, TsLiveAnalysisSession.StartupWarmupSeconds);

        RecordingResult Finish(bool success, string? error, long bytes, bool retryableSourceFailure = false)
        {
            return new RecordingResult
            {
                Success = success,
                RetryableSourceFailure = retryableSourceFailure && !cancellationToken.IsCancellationRequested,
                ErrorMessage = error,
                BytesWritten = bytes,
                OutputPath = outputPath,
                TsCheck = analysis?.Complete()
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

            async ValueTask WritePayloadAsync(ReadOnlyMemory<byte> payload)
            {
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

            while (!cancellationToken.IsCancellationRequested)
            {
                await using var subscription = _receiverHub.Subscribe(
                    groupAddress,
                    source.LocalAddress,
                    source.Port);
                using var rtpFec = fecPort is { } configuredFecPort
                    ? new RtpFecDecoder(configuredFecPort, task.Url)
                    : null;
                using var rtpReorder = source.IsRtp ? new RtpReorderBuffer(fec: rtpFec) : null;
                using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                using var stopReceiving = cancellationToken.UnsafeRegister(
                    static state => ((UdpSubscription)state!).StopReceiving(), subscription);
                await using var fecLease = CreateFecLease(rtpFec, fecPort, groupAddress, source, task.Url, cancellationToken);
                var fecWaitStarted = Stopwatch.GetTimestamp();
                var fecMissingLogged = false;
                uint? lastSsrc = null;
                IPAddress? lastSourceAddress = null;
                var idleTimedOut = false;
                var draining = false;
                long? invalidDataSince = null;

                async ValueTask WriteReorderedAsync(IReadOnlyList<BufferedRtpPacket> packets)
                {
                    try
                    {
                        foreach (var packet in packets)
                        {
                            await WritePayloadAsync(packet.Payload);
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

                async Task DrainFecAsync()
                {
                    while (rtpReorder is not null && fecLease is not null && fecLease.TryRead(out var fecDatagram))
                    {
                        using (fecDatagram)
                        {
                            if (rtpFec is not null && RtpFecPacket.IsFecPacket(fecDatagram.Payload.Span))
                            {
                                await WriteReorderedAsync(rtpReorder.ProcessFecPacket(
                                    fecDatagram.Payload.Span, fecDatagram.ReceivedTimestamp));
                            }
                        }
                    }
                }

                async Task FlushReorderedAsync()
                {
                    await DrainFecAsync();
                    if (rtpReorder is null)
                    {
                        return;
                    }

                    await WriteReorderedAsync(rtpReorder.Flush());
                    if (rtpReorder.MissingSequences > 0 || rtpReorder.OldPackets > 0)
                    {
                        Log.Information(
                            "RTP 重排统计: 跳过 {Missing} 个序列，丢弃 {Old} 个迟到或重复包: {Url}",
                            rtpReorder.MissingSequences, rtpReorder.OldPackets, task.Url);
                    }
                }

                while (true)
                {
                    if (!draining && cancellationToken.IsCancellationRequested)
                    {
                        subscription.StopReceiving();
                        draining = true;
                    }

                    await DrainFecAsync();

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
                        await DrainFecAsync();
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
                        var datagramSpan = datagram.Payload.Span;
                        if (rtpFec is not null && !fecMissingLogged && rtpFec.FecPacketsReceived == 0 &&
                            Stopwatch.GetElapsedTime(fecWaitStarted, datagram.ReceivedTimestamp) >= TimeSpan.FromSeconds(5))
                        {
                            fecMissingLogged = true;
                            if (fecLease is not null || fecPort == source.Port)
                            {
                                Log.Information(
                                    "RTP FEC 端口已加入但 5 秒内未收到有效 FEC 包，可能该源未启用 FEC: FEC 端口 {FecPort}: {Url}",
                                    fecPort, task.Url);
                            }
                        }

                        if (rtpFec is not null && RtpFecPacket.IsFecPacket(datagramSpan))
                        {
                            invalidDataSince = null;
                            if (rtpReorder is not null)
                            {
                                await WriteReorderedAsync(rtpReorder.ProcessFecPacket(datagramSpan, datagram.ReceivedTimestamp));
                            }
                            continue;
                        }

                        if (!TryResolveTsPayload(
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
                            else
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
                            if (ssrc.HasValue)
                            {
                                Log.Information(
                                    "RTP SSRC 变化（{Old} -> {New}），重置乱序缓冲: {Url}",
                                    lastSsrc.Value,
                                    ssrc.Value,
                                    task.Url);
                            }

                            // RTP 源也允许回退到裸 TS，先写完旧序列，避免后到数据超越窗口。
                            await FlushReorderedAsync();
                            rtpReorder?.Reset();
                        }
                        lastSsrc = ssrc;

                        var payload = datagram.Payload.Slice(dataOffset, dataLength);
                        if (rtpSequence.HasValue && rtpReorder is not null && !rtpReorder.TryReleaseInOrder(rtpSequence.Value))
                        {
                            await WriteReorderedAsync(rtpReorder.Push(rtpSequence.Value, datagram, payload));
                        }
                        else
                        {
                            await WritePayloadAsync(payload);
                        }
                    }
                }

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
                    await Task.Delay(retryDelay, cancellationToken);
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

    private FecLease? CreateFecLease(
        RtpFecDecoder? rtpFec,
        int? fecPort,
        IPAddress? groupAddress,
        DirectUdpSource source,
        string url,
        CancellationToken cancellationToken)
    {
        if (rtpFec is null || fecPort is not { } activeFecPort)
        {
            return null;
        }

        if (activeFecPort == source.Port)
        {
            Log.Information("RTP FEC 使用媒体端口混合模式: 端口 {Port}: {Url}", source.Port, url);
            return null;
        }

        try
        {
            var lease = FecLease.Start(
                _receiverHub, groupAddress!, source.LocalAddress, activeFecPort, cancellationToken);
            Log.Information(
                "RTP FEC 已启用独立端口接收: 组播组 {Group}，媒体端口 {Port}，FEC 端口 {FecPort}: {Url}",
                groupAddress, source.Port, activeFecPort, url);
            return lease;
        }
        catch (Exception ex)
        {
            Log.Information(
                "RTP FEC 端口 {FecPort} 不可用，跳过独立 FEC 端口并继续普通录制: {Error}: {Url}",
                activeFecPort, ex.Message, url);
            return null;
        }
    }

    private sealed class FecLease : IAsyncDisposable
    {
        private readonly UdpSubscription _subscription;
        private readonly Channel<UdpDatagram> _channel;
        private readonly CancellationTokenSource _cancellation;
        private readonly Task _pump;
        private int _disposed;

        private FecLease(
            UdpSubscription subscription,
            Channel<UdpDatagram> channel,
            CancellationTokenSource cancellation,
            Task pump)
        {
            _subscription = subscription;
            _channel = channel;
            _cancellation = cancellation;
            _pump = pump;
        }

        public static FecLease Start(
            UdpReceiveHub hub,
            IPAddress groupAddress,
            IPAddress? localAddress,
            int fecPort,
            CancellationToken cancellationToken)
        {
            UdpSubscription? subscription = null;
            CancellationTokenSource? cancellation = null;
            try
            {
                subscription = hub.Subscribe(groupAddress, localAddress, fecPort);
                var channel = Channel.CreateBounded<UdpDatagram>(new BoundedChannelOptions(4096)
                {
                    SingleReader = true,
                    SingleWriter = true,
                    AllowSynchronousContinuations = false
                });
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var pump = PumpAsync(subscription, channel.Writer, cancellation.Token);
                return new FecLease(subscription, channel, cancellation, pump);
            }
            catch
            {
                cancellation?.Dispose();
                if (subscription is not null)
                {
                    subscription.StopReceiving();
                    while (subscription.TryRead(out var pending))
                    {
                        pending.Dispose();
                    }
                }

                throw;
            }
        }

        public bool TryRead([NotNullWhen(true)] out UdpDatagram? datagram) =>
            _channel.Reader.TryRead(out datagram);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _cancellation.CancelAsync();
            try
            {
                await _pump;
            }
            catch (Exception)
            {
            }

            await _subscription.DisposeAsync();
            while (_channel.Reader.TryRead(out var pending))
            {
                pending.Dispose();
            }

            _cancellation.Dispose();
        }

        private static async Task PumpAsync(
            UdpSubscription source, ChannelWriter<UdpDatagram> target, CancellationToken cancellationToken)
        {
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var datagram = await source.ReadAsync(cancellationToken);
                    try
                    {
                        await target.WriteAsync(datagram, cancellationToken);
                    }
                    catch
                    {
                        datagram.Dispose();
                        throw;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ChannelClosedException)
            {
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "RTP FEC 接收通道已停止");
            }
            finally
            {
                target.TryComplete();
            }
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
