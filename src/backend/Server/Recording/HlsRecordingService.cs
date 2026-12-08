using System.Buffers;
using System.Globalization;
using System.Net;
using Serilog;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

/// <summary>
/// 简单 HLS 录制：主播放列表选择码率最高的变体，按媒体序列下载 MPEG-TS 分片并原样拼接。
/// 分片边下载边写入，不在内存中保留完整分片。
/// 不支持加密、BYTERANGE、EXT-X-MAP/fMP4 和多音轨切换。
/// </summary>
public sealed class HlsRecordingService : IRecordingService
{
    private const int MaxAttempts = 3;
    private const int CopyBufferBytes = 64 * 1024;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);
    private static readonly HttpClient HttpClient = CreateHttpClient();

    public async Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null)
    {
        var bytesWritten = 0L;
        using var analysis = onProgress is null ? null : new TsLiveAnalysisSession(task.TaskName);
        Stream? sink = output;
        FileStream? ownedFile = null;
        var lastProgress = DateTimeOffset.MinValue;

        RecordingResult Finish(bool success, string? error)
        {
            return new RecordingResult
            {
                Success = success,
                ErrorMessage = error,
                BytesWritten = bytesWritten,
                OutputPath = outputPath,
                TsCheck = analysis?.Complete()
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

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (playlist.MediaSequence > nextSequence)
                {
                    Log.Warning("HLS 播放列表跳过了 {Count} 个分片: {Url}",
                        playlist.MediaSequence - nextSequence, task.Url);
                    nextSequence = playlist.MediaSequence;
                }

                foreach (var segment in playlist.Segments
                             .Where(segment => segment.Sequence >= nextSequence)
                             .OrderBy(segment => segment.Sequence))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var copy = await CopySegmentWithRetryAsync(
                        segment.Uri, sink!, analysis, validateTs: firstSegment, cancellationToken);
                    bytesWritten += copy.BytesWritten;
                    if (!copy.Success)
                    {
                        return Finish(false, copy.Error);
                    }

                    firstSegment = false;
                    nextSequence = segment.Sequence + 1;
                    ReportProgress();
                }

                if (playlist.EndList)
                {
                    await sink!.FlushAsync(CancellationToken.None);
                    ReportProgress(force: true);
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
            return Finish(false, ex.Message);
        }
        finally
        {
            if (ownedFile is not null)
            {
                await ownedFile.DisposeAsync();
            }
        }
    }

    private static async Task<SegmentCopyResult> CopySegmentWithRetryAsync(
        Uri uri,
        Stream sink,
        TsLiveAnalysisSession? analysis,
        bool validateTs,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            long written = 0;
            try
            {
                using var response = await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);

                // 只预读足够判断 TS 同步的头部，其余数据边读边写。
                var header = new byte[564];
                var headerLength = 0;
                while (headerLength < header.Length)
                {
                    var read = await source.ReadAsync(header.AsMemory(headerLength), cancellationToken);
                    if (read == 0)
                    {
                        break;
                    }
                    headerLength += read;
                }

                if (headerLength == 0)
                {
                    return new SegmentCopyResult(false, "HLS 分片为空", 0);
                }
                if (validateTs && !MpegTsValidator.LooksLikeMpegTs(header.AsSpan(0, headerLength)))
                {
                    return new SegmentCopyResult(false, "HLS 分片不是 MPEG-TS，暂不支持该 HLS 格式", 0);
                }

                await sink.WriteAsync(header.AsMemory(0, headerLength), CancellationToken.None);
                analysis?.Append(header.AsSpan(0, headerLength));
                written += headerLength;

                var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
                try
                {
                    while (true)
                    {
                        var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                        if (read == 0)
                        {
                            break;
                        }

                        await sink.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None);
                        analysis?.Append(buffer.AsSpan(0, read));
                        written += read;
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                return new SegmentCopyResult(true, null, written);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                // 已经写入部分分片时不能重试，否则会重复写入同一段数据。
                if (written > 0)
                {
                    return new SegmentCopyResult(false, $"HLS 分片下载中断: {ex.Message}", written);
                }

                if (attempt + 1 < MaxAttempts)
                {
                    await Task.Delay(RetryDelay, cancellationToken);
                }
            }
        }

        return new SegmentCopyResult(false, $"下载 HLS 分片失败: {lastError?.Message}", 0);
    }

    private static async Task<HlsPlaylist> LoadMediaPlaylistAsync(Uri uri, CancellationToken cancellationToken)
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

    private static async Task<HlsPlaylist> FetchMediaPlaylistWithRetryAsync(Uri uri, CancellationToken cancellationToken)
    {
        var (content, finalUri) = await FetchTextWithRetryAsync(uri, cancellationToken);
        return ParseMediaPlaylist(content, finalUri);
    }

    private static async Task<(string Content, Uri FinalUri)> FetchTextWithRetryAsync(
        Uri uri, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            try
            {
                using var response = await HttpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                response.EnsureSuccessStatusCode();
                var content = await response.Content.ReadAsStringAsync(cancellationToken);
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

        throw new InvalidOperationException($"获取 HLS 播放列表失败: {lastError?.Message}", lastError);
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
        double targetDuration = 6;
        var endList = false;
        double? pendingDuration = null;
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
                segments.Add(new HlsSegment(new Uri(baseUri, line), mediaSequence + segments.Count));
                pendingDuration = null;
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

    private sealed record SegmentCopyResult(bool Success, string? Error, long BytesWritten);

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

    private sealed record HlsSegment(Uri Uri, long Sequence);
}
