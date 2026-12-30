using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Net;
using System.Runtime.ExceptionServices;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

/// <summary>
/// 简单 HLS 录制：主播放列表选择码率最高的变体，按媒体序列下载 MPEG-TS 分片。
/// 仅在确认相邻分片片头重复旧 PAT/PMT 时规范其连续计数器；分片余下部分边读边写。
/// 不支持加密、BYTERANGE、EXT-X-MAP/fMP4 和多音轨切换。
/// </summary>
public sealed class HlsRecordingService : IRecordingService
{
    internal const string PsiLogSource = "RtspRecServer.HlsPsi";

    private const int MaxAttempts = 3;
    private const int CopyBufferBytes = 64 * 1024;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan PreambleDecisionTimeout = TimeSpan.FromSeconds(2);
    private static readonly HttpClient HttpClient = CreateHttpClient();
    private readonly ConfigurationService? _configurationService;
    private readonly Serilog.ILogger? _psiLogRoot;
    private readonly TimeSpan _responseBodyTimeout;

    public HlsRecordingService(ConfigurationService? configurationService = null)
        : this(configurationService, null)
    {
    }

    internal HlsRecordingService(
        ConfigurationService? configurationService, Serilog.ILogger? psiLogRoot, TimeSpan? responseBodyTimeout = null)
    {
        _configurationService = configurationService;
        _psiLogRoot = psiLogRoot;
        _responseBodyTimeout = responseBodyTimeout ?? RequestTimeout;
    }

    public async Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false)
    {
        var bytesWritten = 0L;
        var pcrClock = new TsPcrClock();
        using var analysis = onProgress is null && !resolveVideoResolution
            ? null
            : new TsLiveAnalysisSession(task.TaskName, TsLiveAnalysisSession.StartupWarmupSeconds,
                resolveVideoResolution: resolveVideoResolution);
        Stream? sink = output;
        FileStream? ownedFile = null;
        var lastProgress = DateTimeOffset.MinValue;
        var liveSamples = task.IsLive ? new Queue<(long Timestamp, long Bytes)>() : null;
        double? liveRateKbps = task.IsLive ? 0 : null;

        RecordingResult Finish(bool success, string? error, bool retryableSourceFailure = false)
        {
            return new RecordingResult
            {
                Success = success,
                RetryableSourceFailure = retryableSourceFailure && !cancellationToken.IsCancellationRequested,
                ErrorMessage = error,
                BytesWritten = bytesWritten,
                OutputPath = outputPath,
                PcrElapsedSeconds = pcrClock.ElapsedSeconds,
                TsCheck = analysis?.Complete(),
                Resolution = analysis?.Resolution
            };
        }

        void ReportProgress(bool force = false)
        {
            if (onProgress is null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (!force && now - lastProgress < TimeSpan.FromSeconds(1))
            {
                return;
            }

            lastProgress = now;
            onProgress(new RecordingProgress
            {
                BytesWritten = bytesWritten,
                PcrElapsedSeconds = pcrClock.ElapsedSeconds,
                CurrentBitrateKbps = liveRateKbps,
                TsCheck = analysis?.GetSummary()
            });
        }

        try
        {
            if (output is null)
            {
                EnsureOutputPath(outputPath);
            }

            var playlist = await LoadMediaPlaylistAsync(new Uri(task.Url), cancellationToken);
            if (sink is null)
            {
                ownedFile = new FileStream(
                    outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
                sink = ownedFile;
            }

            var nextSequence = playlist.MediaSequence;
            var firstSegment = true;
            long? lastCopiedSequence = null;
            long? lastCopiedDiscontinuitySequence = null;
            var psiNormalizer = new HlsPsiPrefixNormalizer();
            var config = task.IsLive ? null : _configurationService?.GetAppConfig();
            var concurrency = task.IsLive ? 1 : config?.HlsPlaybackConcurrency ?? 2;
            await using var prefetcher = new SegmentPrefetcher(config, concurrency, _responseBodyTimeout, cancellationToken);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (playlist.MediaSequence > nextSequence)
                {
                    Log.Warning("HLS 播放列表跳过了 {Count} 个分片: {Url}",
                        playlist.MediaSequence - nextSequence, task.Url);
                    nextSequence = playlist.MediaSequence;
                }

                var segments = playlist.Segments
                    .Where(segment => segment.Sequence >= nextSequence)
                    .OrderBy(segment => segment.Sequence)
                    .ToArray();
                for (var index = 0; index < segments.Length; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var segment = segments[index];
                    for (var ahead = index + 1; ahead < Math.Min(segments.Length, index + concurrency); ahead++)
                    {
                        prefetcher.Start(segments[ahead]);
                    }
                    var prefetchedSource = prefetcher.Take(segment.Sequence);
                    var canRepairBoundary = lastCopiedSequence is { } previousSequence &&
                                            segment.Sequence == previousSequence + 1 &&
                                            !segment.DiscontinuityBefore &&
                                            lastCopiedDiscontinuitySequence is { } previousDiscontinuitySequence &&
                                            segment.DiscontinuitySequence == previousDiscontinuitySequence;
                    if (lastCopiedSequence is { } previous &&
                        (segment.Sequence != previous + 1 || segment.DiscontinuityBefore ||
                         (lastCopiedDiscontinuitySequence is { } oldSequence &&
                          segment.DiscontinuitySequence is { } newSequence && oldSequence != newSequence)))
                    {
                        pcrClock.Discontinuity();
                    }
                    var copy = await CopySegmentWithRetryAsync(
                        segment.Uri, sink!, analysis, psiNormalizer, segment.Sequence,
                        canRepairBoundary, validateTs: firstSegment, prefetchedSource,
                        data =>
                        {
                            bytesWritten += data.Length;
                            pcrClock.Append(data.Span);
                            ReportProgress();
                        }, cancellationToken);
                    if (!copy.Success)
                    {
                        return Finish(false, copy.Error, copy.RetryableSourceFailure);
                    }

                    firstSegment = false;
                    lastCopiedSequence = segment.Sequence;
                    lastCopiedDiscontinuitySequence = segment.DiscontinuitySequence;
                    nextSequence = segment.Sequence + 1;
                    ReportProgress();
                }

                // 首批可能包含开播前积压的分片，只用作基线。按最近四个完整批次
                // 的实际耗时统计写入速率，包含空轮询、等待下一片和下载的时间。
                if (liveSamples is not null && segments.Length > 0)
                {
                    var now = Stopwatch.GetTimestamp();
                    if (liveSamples.TryPeek(out var oldest))
                    {
                        var elapsed = Stopwatch.GetElapsedTime(oldest.Timestamp, now);
                        liveRateKbps = (bytesWritten - oldest.Bytes) * 8.0 / elapsed.TotalMilliseconds;
                        if (!playlist.EndList) ReportProgress(force: true);
                    }
                    if (liveSamples.Count == 4) liveSamples.Dequeue();
                    liveSamples.Enqueue((now, bytesWritten));
                }

                if (playlist.EndList)
                {
                    await sink!.FlushAsync(CancellationToken.None);
                    ReportProgress(force: true);
                    // 不改变 flush 或最终进度回调期间收到取消时的既有结果。
                    if (task.IsLookback && bytesWritten == 0 && !cancellationToken.IsCancellationRequested)
                    {
                        Log.Warning("HLS 回看播放列表已结束，未录到任何媒体数据: {Url}", task.Url);
                        return Finish(false, "HLS 回看播放列表已结束，未录到任何媒体数据");
                    }
                    return Finish(true, null);
                }

                await Task.Delay(playlist.PollInterval, cancellationToken);
                playlist = await FetchMediaPlaylistWithRetryAsync(playlist.Uri, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReportProgress(force: true);
            return Finish(false, null);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "HLS 录制失败: {Url}", task.Url);
            return Finish(false, ex.Message, ex is RetryableSourceException);
        }
        finally
        {
            if (ownedFile is not null)
            {
                await ownedFile.DisposeAsync();
            }
        }
    }

    private async Task<SegmentCopyResult> CopySegmentWithRetryAsync(
        Uri uri,
        Stream sink,
        TsLiveAnalysisSession? analysis,
        HlsPsiPrefixNormalizer psiNormalizer,
        long sequence,
        bool allowBoundaryRepair,
        bool validateTs,
        PrefetchedSegment? prefetchedSource,
        Action<ReadOnlyMemory<byte>> onBytesWritten,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            long written = 0;
            long sourceBytes = 0;
            var repairerStarted = false;
            var writeAttempted = false;

            async ValueTask WriteAsync(ReadOnlyMemory<byte> data)
            {
                if (data.IsEmpty)
                {
                    return;
                }

                // 任意 sink 抛错前也可能写入部分数据，开始写入后不能安全重试。
                writeAttempted = true;
                var startPosition = TryGetPosition(sink);
                try
                {
                    await sink.WriteAsync(data, CancellationToken.None);
                }
                catch
                {
                    var endPosition = TryGetPosition(sink);
                    if (startPosition is { } start && endPosition is { } end && end > start && end - start <= data.Length)
                    {
                        var partialLength = (int)(end - start);
                        written += partialLength;
                        analysis?.Append(data.Span[..partialLength]);
                        onBytesWritten(data[..partialLength]);
                    }
                    throw;
                }
                written += data.Length;
                analysis?.Append(data.Span);
                onBytesWritten(data);
            }

            try
            {
                await using var prefetch = prefetchedSource;
                using var response = prefetch is null
                    ? await GetSegmentResponseAsync(uri, cancellationToken)
                    : null;
                await using var source = response is null ? null : await response.Content.ReadAsStreamAsync(cancellationToken);
                // 仅网络读取计时，等待预取缓冲腾出空间不算上游超时。
                ValueTask<int> ReadAsync(Memory<byte> buffer) => prefetch is null
                    ? ReadSegmentBodyAsync(source!, buffer, _responseBodyTimeout, cancellationToken)
                    : prefetch.ReadAsync(buffer, cancellationToken);

                psiNormalizer.BeginSegment(sequence, allowBoundaryRepair);
                repairerStarted = true;

                var canRepair = psiNormalizer.CanNormalizePrefix;
                var preamble = new byte[HlsPsiPrefixNormalizer.InitialPreamblePacketCount * HlsPsiPrefixNormalizer.PacketSize];
                var preambleLength = 0;
                var sourceEnded = false;
                Task<int>? pendingRead = null;
                var deadline = canRepair ? Task.Delay(PreambleDecisionTimeout, cancellationToken) : null;

                bool CanWritePreamble() => preambleLength > 0 &&
                    (!validateTs || MpegTsValidator.LooksLikeMpegTs(preamble.AsSpan(0, Math.Min(564, preambleLength))));

                // 只对疑似旧表副本等待主链，超时后保留同一个在途读取并原样写出前导。
                try
                {
                    while (preambleLength < preamble.Length)
                    {
                        var remaining = canRepair && preambleLength < 2 * HlsPsiPrefixNormalizer.PacketSize
                            ? 2 * HlsPsiPrefixNormalizer.PacketSize - preambleLength
                            : preamble.Length - preambleLength;
                        pendingRead = ReadAsync(preamble.AsMemory(preambleLength, remaining)).AsTask();
                        if (deadline is not null && await Task.WhenAny(pendingRead, deadline) == deadline)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            canRepair = false;
                            if (preambleLength == 0)
                            {
                                var firstRead = await pendingRead;
                                pendingRead = null;
                                sourceEnded = firstRead == 0;
                                preambleLength += firstRead;
                            }
                            break;
                        }

                        var read = await pendingRead;
                        pendingRead = null;
                        if (read == 0)
                        {
                            sourceEnded = true;
                            break;
                        }
                        preambleLength += read;
                        if (canRepair && preambleLength >= 2 * HlsPsiPrefixNormalizer.PacketSize &&
                            preamble.Length < HlsPsiPrefixNormalizer.PreambleBufferBytes)
                        {
                            if (!psiNormalizer.MayMatchPrefix(preamble.AsSpan(0, preambleLength)))
                            {
                                canRepair = false;
                                break;
                            }

                            // 只有确需观察主链的旧表副本才分配较大的判定缓冲。
                            Array.Resize(ref preamble, HlsPsiPrefixNormalizer.PreambleBufferBytes);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    Exception? readError = null;
                    if (pendingRead is not null)
                    {
                        try
                        {
                            preambleLength += await pendingRead;
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                        }
                        catch (Exception ex)
                        {
                            readError = ex;
                        }
                    }
                    if (CanWritePreamble())
                    {
                        await WriteAsync(preamble.AsMemory(0, preambleLength));
                    }
                    if (readError is not null)
                    {
                        throw new IOException("HLS 分片读取中断", readError);
                    }
                    throw;
                }
                catch
                {
                    if (CanWritePreamble())
                    {
                        await WriteAsync(preamble.AsMemory(0, preambleLength));
                    }
                    throw;
                }

                if (preambleLength == 0)
                {
                    psiNormalizer.AbortSegment();
                    repairerStarted = false;
                    return new SegmentCopyResult(false, "HLS 分片为空", 0);
                }
                var validationLength = Math.Min(564, preambleLength);
                if (validateTs && !MpegTsValidator.LooksLikeMpegTs(preamble.AsSpan(0, validationLength)))
                {
                    psiNormalizer.AbortSegment();
                    repairerStarted = false;
                    return new SegmentCopyResult(false, "HLS 分片不是 MPEG-TS，暂不支持该 HLS 格式", 0);
                }

                var transformed = psiNormalizer.ProcessPreamble(preamble.AsSpan(0, preambleLength), canRepair);
                await WriteAsync(transformed.Bytes);
                sourceBytes += preambleLength;

                if (transformed.Changes.Count > 0)
                {
                    var psiLog = (_psiLogRoot ?? Log.Logger).ForContext(Constants.SourceContextPropertyName, PsiLogSource);
                    if (psiLog.IsEnabled(LogEventLevel.Debug))
                    {
                        foreach (var change in transformed.Changes)
                        {
                            psiLog.Debug(
                                "HLS 分片片头重复 PSI 的 CC 已规范: 序号={Sequence}, PID=0x{Pid:X4}, 原值={ActualCc}, 修正={PreviousCc}",
                                sequence, change.Pid, change.ActualCc, change.PreviousCc);
                        }
                    }
                }

                if (pendingRead is not null)
                {
                    var read = await pendingRead;
                    if (read == 0)
                    {
                        sourceEnded = true;
                    }
                    else
                    {
                        var data = preamble.AsMemory(preambleLength, read);
                        psiNormalizer.ProcessRemainder(data.Span);
                        await WriteAsync(data);
                        sourceBytes += read;
                    }
                }

                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
                try
                {
                    while (!sourceEnded)
                    {
                        var read = await ReadAsync(buffer.AsMemory());
                        if (read == 0)
                        {
                            break;
                        }

                        psiNormalizer.ProcessRemainder(buffer.AsSpan(0, read));
                        await WriteAsync(buffer.AsMemory(0, read));
                        sourceBytes += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                psiNormalizer.CompleteSegment(sourceBytes);
                repairerStarted = false;
                return new SegmentCopyResult(true, null, written);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (repairerStarted)
                {
                    psiNormalizer.AbortSegment();
                }
                throw;
            }
            catch (Exception ex)
            {
                if (repairerStarted)
                {
                    psiNormalizer.AbortSegment();
                }
                lastError = ex;
                prefetchedSource = null;
                if (writeAttempted)
                {
                    return new SegmentCopyResult(false, $"HLS 分片下载中断: {ex.Message}", written,
                        ex is RetryableSourceException);
                }

                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
            }
        }

        return new SegmentCopyResult(false, $"下载 HLS 分片失败: {lastError?.Message}", 0,
            lastError is RetryableSourceException);
    }

    private static long? TryGetPosition(Stream stream)
    {
        try
        {
            return stream.CanSeek ? stream.Position : null;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task<HlsPlaylist> LoadMediaPlaylistAsync(Uri uri, CancellationToken cancellationToken)
    {
        var (content, finalUri) = await FetchTextWithRetryAsync(uri, cancellationToken);
        if (IsMasterPlaylist(content))
        {
            var variants = ParseVariants(content, finalUri);
            var variant = SelectVariant(variants)
                ?? throw new InvalidOperationException("HLS 主播放列表没有可用变体");
            (content, finalUri) = await FetchTextWithRetryAsync(variant.Uri, cancellationToken);
            if (IsMasterPlaylist(content))
            {
                throw new InvalidOperationException("HLS 主播放列表嵌套层级过多");
            }
        }

        return ParseMediaPlaylist(content, finalUri);
    }

    private async Task<HlsPlaylist> FetchMediaPlaylistWithRetryAsync(Uri uri, CancellationToken cancellationToken)
    {
        var (content, finalUri) = await FetchTextWithRetryAsync(uri, cancellationToken);
        return ParseMediaPlaylist(content, finalUri);
    }

    private async Task<(string Content, Uri FinalUri)> FetchTextWithRetryAsync(
        Uri uri, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                using var response = await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                var content = await ReadPlaylistBodyAsync(response.Content, cancellationToken);
                return (content, response.RequestMessage?.RequestUri ?? uri);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
            }
        }

        var message = $"获取 HLS 播放列表失败: {lastError?.Message}";
        if (RetryableSourceException.IsTransientNetworkError(lastError))
        {
            throw new RetryableSourceException(message, lastError);
        }
        throw new InvalidOperationException(message, lastError);
    }

    private async Task<string> ReadPlaylistBodyAsync(HttpContent content, CancellationToken cancellationToken)
    {
        // ResponseHeadersRead 仅在收到响应头之前使用 HttpClient.Timeout。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_responseBodyTimeout);
        try
        {
            return await content.ReadAsStringAsync(timeout.Token);
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("HLS 播放列表响应体读取超时", ex);
        }
    }

    private static async Task<HttpResponseMessage> GetSegmentResponseAsync(Uri uri, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        try
        {
            response = await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            return response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            response?.Dispose();
            if (RetryableSourceException.IsTransientNetworkError(ex))
            {
                throw new RetryableSourceException(ex.Message, ex);
            }
            throw;
        }
    }

    private static async ValueTask<int> ReadSegmentBodyAsync(
        Stream source, Memory<byte> buffer, TimeSpan readTimeout, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var read = source.ReadAsync(buffer, timeout.Token);
            if (!read.IsCompleted)
            {
                // 只给等网络数据的读取计时，读完成即释放计时器，不覆盖下游处理。
                timeout.CancelAfter(readTimeout);
            }
            return await read;
        }
        catch (OperationCanceledException ex) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RetryableSourceException("HLS 分片响应体读取超时", ex);
        }
        catch (Exception ex) when (RetryableSourceException.IsTransientNetworkError(ex))
        {
            throw new RetryableSourceException(ex.Message, ex);
        }
    }

    private static bool IsMasterPlaylist(string content) =>
        content.Contains("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<HlsVariant> ParseVariants(string content, Uri baseUri)
    {
        var variants = new List<HlsVariant>();
        var expectVariant = false;
        var pendingBandwidth = 0L;
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase))
            {
                pendingBandwidth = ParseBandwidth(line);
                expectVariant = true;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (expectVariant)
            {
                variants.Add(new HlsVariant(new Uri(baseUri, line), pendingBandwidth));
                expectVariant = false;
                pendingBandwidth = 0;
            }
        }

        return variants;
    }

    private static HlsVariant? SelectVariant(IReadOnlyList<HlsVariant> variants)
    {
        if (variants.Count == 0)
        {
            return null;
        }

        // 码率缺失/解析失败或全部相等时保持首个变体；只有严格更高才替换。
        var selected = variants[0];
        for (var i = 1; i < variants.Count; i++)
        {
            if (variants[i].Bandwidth > selected.Bandwidth)
            {
                selected = variants[i];
            }
        }

        return selected;
    }

    private static long ParseBandwidth(string line)
    {
        const string marker = "BANDWIDTH=";
        var index = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return 0;
        }

        var value = line[(index + marker.Length)..];
        var comma = value.IndexOf(',');
        if (comma >= 0)
        {
            value = value[..comma];
        }

        return long.TryParse(value.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bandwidth)
            ? bandwidth
            : 0;
    }

    private static HlsPlaylist ParseMediaPlaylist(string content, Uri baseUri)
    {
        if (!content.TrimStart('\uFEFF', ' ', '\r', '\n', '\t')
                .StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("HLS 播放列表格式不正确");
        }

        long mediaSequence = 0;
        long? discontinuitySequence = 0;
        var seenDiscontinuitySequence = false;
        var invalidDiscontinuitySequence = false;
        double targetDuration = 6;
        var endList = false;
        double? pendingDuration = null;
        var discontinuityBeforeNextSegment = false;
        var segments = new List<HlsSegment>();

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(line[(line.IndexOf(':') + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out mediaSequence);
                continue;
            }

            if (line.StartsWith("#EXT-X-DISCONTINUITY-SEQUENCE:", StringComparison.OrdinalIgnoreCase))
            {
                if (seenDiscontinuitySequence || segments.Count > 0 || pendingDuration is not null || discontinuityBeforeNextSegment ||
                    !long.TryParse(line[(line.IndexOf(':') + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
                    value < 0)
                {
                    invalidDiscontinuitySequence = true;
                    discontinuitySequence = null;
                }
                else
                {
                    discontinuitySequence = value;
                }
                seenDiscontinuitySequence = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.OrdinalIgnoreCase))
            {
                double.TryParse(line[(line.IndexOf(':') + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out targetDuration);
                continue;
            }

            if (line.Equals("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase))
            {
                endList = true;
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.OrdinalIgnoreCase))
            {
                if (!line.Contains("METHOD=NONE", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("HLS 加密流暂不支持");
                }
                continue;
            }

            if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("HLS EXT-X-MAP/fMP4 暂不支持");
            }

            if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("HLS BYTERANGE 暂不支持");
            }

            if (line.Equals("#EXT-X-DISCONTINUITY", StringComparison.OrdinalIgnoreCase))
            {
                discontinuityBeforeNextSegment = true;
                discontinuitySequence = discontinuitySequence is { } current && current < long.MaxValue
                    ? current + 1
                    : null;
                continue;
            }

            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line[(line.IndexOf(':') + 1)..];
                var comma = value.IndexOf(',');
                if (comma >= 0)
                {
                    value = value[..comma];
                }
                double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration);
                pendingDuration = duration;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            if (pendingDuration is not null)
            {
                segments.Add(new HlsSegment(
                    new Uri(baseUri, line), mediaSequence + segments.Count,
                    discontinuityBeforeNextSegment, discontinuitySequence));
                discontinuityBeforeNextSegment = false;
                pendingDuration = null;
            }
        }

        if (invalidDiscontinuitySequence)
        {
            for (var i = 0; i < segments.Count; i++)
            {
                segments[i] = segments[i] with { DiscontinuitySequence = null };
            }
        }

        return new HlsPlaylist(
            baseUri,
            mediaSequence,
            targetDuration > 0 ? targetDuration : 6,
            endList,
            segments);
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.All
        };
        var client = new HttpClient(handler)
        {
            Timeout = RequestTimeout
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RtspRecServer/1.0");
        return client;
    }

    private static void EnsureOutputPath(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private sealed class SegmentPrefetcher(
        AppConfig? config, int concurrency, TimeSpan responseBodyTimeout, CancellationToken cancellationToken) : IAsyncDisposable
    {
        private readonly Dictionary<long, PrefetchedSegment> _pending = new();
        private PipeOptions? _options;

        private static PipeOptions CreateOptions(AppConfig? config, int concurrency)
        {
            // HLS 回放独占收流名额。按配置的峰值并发分摊约 1/6 的可用内存，保留原先每片 64 MiB 的预取深度。
            // 阈值只控制背压，实际内存按已下载且尚未写出的数据量分配。
            var tasks = config?.MaxRecordingTasks ?? 1;
            if (config is { MaxRecordingWriters: > 0 })
            {
                tasks = Math.Min(tasks, config.MaxRecordingWriters);
            }

            var budget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 6 / tasks / concurrency;
            var pauseBytes = Math.Clamp(budget, 1024 * 1024, 64 * 1024 * 1024);
            return new PipeOptions(
                pauseWriterThreshold: pauseBytes,
                resumeWriterThreshold: pauseBytes / 2,
                minimumSegmentSize: CopyBufferBytes,
                useSynchronizationContext: false);
        }

        public void Start(HlsSegment segment)
        {
            if (_pending.ContainsKey(segment.Sequence)) return;

            _options ??= CreateOptions(config, concurrency);
            _pending.Add(segment.Sequence, new PrefetchedSegment(segment.Uri, _options, responseBodyTimeout, cancellationToken));
        }

        public PrefetchedSegment? Take(long sequence) =>
            _pending.Remove(sequence, out var source) ? source : null;

        public async ValueTask DisposeAsync()
        {
            foreach (var source in _pending.Values) await source.DisposeAsync();
            _pending.Clear();
        }
    }

    private sealed class PrefetchedSegment : IAsyncDisposable
    {
        private readonly Pipe _pipe;
        private readonly CancellationTokenSource _stop;
        private readonly Stream _reader;
        private readonly Task _download;
        private ExceptionDispatchInfo? _readError;

        public PrefetchedSegment(Uri uri, PipeOptions options, TimeSpan responseBodyTimeout, CancellationToken cancellationToken)
        {
            _pipe = new Pipe(options);
            _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _reader = _pipe.Reader.AsStream();
            _download = DownloadAsync(uri, responseBodyTimeout, _stop.Token);
        }

        private async Task DownloadAsync(Uri uri, TimeSpan responseBodyTimeout, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await GetSegmentResponseAsync(uri, cancellationToken);
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                while (true)
                {
                    var buffer = _pipe.Writer.GetMemory(4096);
                    var read = await ReadSegmentBodyAsync(input, buffer[..Math.Min(buffer.Length, CopyBufferBytes)],
                        responseBodyTimeout, cancellationToken);
                    if (read == 0) break;

                    _pipe.Writer.Advance(read);
                    var flush = await _pipe.Writer.FlushAsync(cancellationToken);
                    if (flush.IsCompleted || flush.IsCanceled) break;
                }
            }
            catch (Exception ex)
            {
                // 先让消费端取完已收到的数据，再报告中断，避免丢失有效前缀或重试时重复写入。
                _readError = ExceptionDispatchInfo.Capture(ex);
            }
            finally
            {
                await _pipe.Writer.CompleteAsync();
            }
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var read = await _reader.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                _readError?.Throw();
            }
            return read;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _download;
            await _reader.DisposeAsync();
            _stop.Dispose();
        }
    }

    private sealed record SegmentCopyResult(bool Success, string? Error, long BytesWritten, bool RetryableSourceFailure = false);

    private sealed record HlsVariant(Uri Uri, long Bandwidth);

    private sealed record HlsPlaylist(
        Uri Uri,
        long MediaSequence,
        double TargetDuration,
        bool EndList,
        IReadOnlyList<HlsSegment> Segments)
    {
        public TimeSpan PollInterval =>
            TimeSpan.FromSeconds(Math.Clamp(TargetDuration / 2, 1, 10));
    }

    private sealed record HlsSegment(Uri Uri, long Sequence, bool DiscontinuityBefore, long? DiscontinuitySequence);
}
