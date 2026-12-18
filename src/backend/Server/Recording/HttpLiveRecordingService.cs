using System.IO.Pipelines;
using Serilog;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

public sealed class HttpLiveRecordingService : IRecordingService
{
    private const int ReadBufferBytes = 64 * 1024;
    private const int PauseBufferBytes = 8 * 1024 * 1024;
    private const int MaxRetries = 3;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(30);
    private static readonly HttpClient HttpClient = CreateHttpClient();

    private readonly TimeSpan _retryDelay;

    public HttpLiveRecordingService()
        : this(TimeSpan.FromSeconds(2))
    {
    }

    internal HttpLiveRecordingService(TimeSpan retryDelay)
    {
        _retryDelay = retryDelay;
    }

    public Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false) => RecordCoreAsync(task, outputPath, onProgress, cancellationToken, output, resolveVideoResolution);

    internal Task<RecordingResult> ForwardAsync(RecordingTask task, Stream output, CancellationToken cancellationToken) =>
        RecordCoreAsync(task, string.Empty, null, cancellationToken, output, resolveVideoResolution: false);

    private async Task<RecordingResult> RecordCoreAsync(
        RecordingTask task, string outputPath, Action<RecordingProgress>? onProgress, CancellationToken cancellationToken, Stream? output,
        bool resolveVideoResolution)
    {
        var bytesWritten = 0L;
        // udpxy 等代理地址需要代理先完成加组，启动阶段丢包不计入错误统计。
        using var analysis = onProgress is null && !resolveVideoResolution
            ? null
            : new TsLiveAnalysisSession(task.TaskName, TsLiveAnalysisSession.StartupWarmupSeconds,
                resolveVideoResolution: resolveVideoResolution);
        Stream? sink = output;
        FileStream? ownedFile = null;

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

        void ReportProgress() =>
            onProgress?.Invoke(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });

        try
        {
            if (output is null)
            {
                EnsureOutputPath(outputPath);
            }

            AttemptResult lastAttempt = default;
            for (var attempt = 0; attempt <= MaxRetries; attempt++)
            {
                if (attempt > 0)
                {
                    Log.Warning("HTTP 直播源失败，{Delay} 秒后重试（{Attempt}/{MaxRetries}）: {Url} - {Error}",
                        _retryDelay.TotalSeconds, attempt, MaxRetries, task.Url, lastAttempt.Error);

                    try
                    {
                        await Task.Delay(_retryDelay, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        ReportProgress();
                        return Finish(false, null, bytesWritten);
                    }
                }

                var attemptResult = await AttemptAsync();
                if (attemptResult.Cancelled)
                {
                    ReportProgress();
                    return Finish(false, null, bytesWritten);
                }

                if (attemptResult.Fatal)
                {
                    ReportProgress();
                    return Finish(false, attemptResult.Error, bytesWritten, attemptResult.RetryableSourceFailure);
                }

                if (attemptResult.Success)
                {
                    return Finish(true, null, bytesWritten);
                }

                lastAttempt = attemptResult;
            }

            ReportProgress();
            return Finish(false, $"直播源重试 {MaxRetries} 次后仍失败: {lastAttempt.Error ?? "未知错误"}", bytesWritten,
                lastAttempt.RetryableSourceFailure);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            ReportProgress();
            return Finish(false, null, bytesWritten);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "HTTP 直播录制失败: {Url}", task.Url);
            return Finish(false, ex.Message, bytesWritten);
        }
        finally
        {
            if (ownedFile is not null)
            {
                await ownedFile.DisposeAsync();
            }
        }

        async Task<AttemptResult> AttemptAsync()
        {
            var requestingHeaders = true;
            Exception? writeError = null;
            try
            {
                using var response = await HttpClient.GetAsync(task.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                requestingHeaders = false;
                if (!response.IsSuccessStatusCode)
                {
                    return AttemptResult.Retry($"直播源返回 HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                        RetryableSourceException.IsTransientStatus((int)response.StatusCode));
                }

                var mediaType = response.Content.Headers.ContentType?.MediaType;
                if (mediaType is not null && mediaType.Equals("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    return AttemptResult.Fail($"直播源返回非视频内容 ({mediaType})");
                }

                if (sink is null)
                {
                    try
                    {
                        ownedFile = new FileStream(
                            outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 32 * 1024, FileOptions.Asynchronous);
                        sink = ownedFile;
                    }
                    catch (Exception ex)
                    {
                        return AttemptResult.Fail(ex.Message);
                    }
                }

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                var pipe = new Pipe(new PipeOptions(
                    pauseWriterThreshold: PauseBufferBytes,
                    resumeWriterThreshold: PauseBufferBytes / 2,
                    minimumSegmentSize: ReadBufferBytes,
                    useSynchronizationContext: false));
                using var stopReading = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var lastProgress = DateTime.UtcNow;

                async Task WriteOutputAsync()
                {
                    try
                    {
                        while (true)
                        {
                            var read = await pipe.Reader.ReadAsync();
                            foreach (var segment in read.Buffer)
                            {
                                // 停录时让已收到的数据完成写入和检测。
                                await sink!.WriteAsync(segment);
                                bytesWritten += segment.Length;
                                analysis?.Append(segment.Span);
                            }

                            pipe.Reader.AdvanceTo(read.Buffer.End);
                            if (onProgress is not null && DateTime.UtcNow - lastProgress >= TimeSpan.FromSeconds(1))
                            {
                                onProgress(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis?.GetSummary() });
                                lastProgress = DateTime.UtcNow;
                            }

                            if (read.IsCompleted)
                            {
                                break;
                            }
                        }
                    }
                    catch
                    {
                        stopReading.Cancel();
                        throw;
                    }
                    finally
                    {
                        await pipe.Reader.CompleteAsync();
                    }
                }

                var writing = WriteOutputAsync();
                AttemptResult readResult;
                try
                {
                    readResult = await ReadSourceAsync(source, pipe.Writer, task.Url, stopReading.Token);
                }
                catch (OperationCanceledException) when (stopReading.IsCancellationRequested)
                {
                    // 停录或写入端失败，先等待写入端退出，再汇报结果。
                    readResult = AttemptResult.Ok();
                }
                finally
                {
                    await pipe.Writer.CompleteAsync();
                    try
                    {
                        await writing;
                    }
                    catch (Exception ex)
                    {
                        writeError = ex;
                    }
                }

                if (writeError is not null)
                {
                    return AttemptResult.Fail(writeError.Message);
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return AttemptResult.Stopped();
                }

                try
                {
                    await sink!.FlushAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    return AttemptResult.Fail(ex.Message);
                }

                ReportProgress();

                return readResult;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return AttemptResult.Stopped();
            }
            catch (Exception ex)
            {
                if (writeError is not null)
                {
                    return AttemptResult.Fail(writeError.Message);
                }

                // 保留原有的源内重试；只有明确的网络故障才允许调度器重新录制。
                return AttemptResult.Retry(ex.Message, ex is RetryableSourceException ||
                    requestingHeaders && RetryableSourceException.IsTransientNetworkError(ex));
            }
        }
    }

    private static async Task<AttemptResult> ReadSourceAsync(
        Stream source, PipeWriter writer, string url, CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var firstChunk = true;
        var reportedBackpressure = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            var buffer = writer.GetMemory(4096);
            int read;
            idleCts.CancelAfter(IdleTimeout);
            try
            {
                read = await source.ReadAsync(buffer[..Math.Min(buffer.Length, ReadBufferBytes)], idleCts.Token);
            }
            catch (OperationCanceledException) when (idleCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.Warning("HTTP 直播流超过 {Seconds} 秒无数据: {Url}", IdleTimeout.TotalSeconds, url);
                return AttemptResult.Retry("直播流无数据超时", retryableSourceFailure: true);
            }
            catch (Exception ex) when (RetryableSourceException.IsTransientNetworkError(ex))
            {
                throw new RetryableSourceException(ex.Message, ex);
            }
            finally
            {
                // 缓冲满时的等待属于本机背压，不计入上游无数据超时。
                idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            if (read == 0)
            {
                // 空响应先在源内重试；已有数据时交给调度器决定是否另起一次录制。
                return firstChunk
                    ? AttemptResult.Retry("直播流已结束", retryableSourceFailure: true)
                    : AttemptResult.Fail("直播流已结束", retryableSourceFailure: true);
            }

            if (firstChunk && !MpegTsValidator.LooksLikeMpegTs(buffer.Span[..read]))
            {
                return AttemptResult.Fail("直播源返回内容不是 MPEG-TS");
            }

            firstChunk = false;
            writer.Advance(read);
            var flushing = writer.FlushAsync(cancellationToken);
            if (!reportedBackpressure && !flushing.IsCompleted)
            {
                reportedBackpressure = true;
                Log.Warning("HTTP 直播收流缓冲已满，等待写盘或 TS 检测: {Url}", url);
            }

            var flushed = await flushing;
            if (flushed.IsCompleted || flushed.IsCanceled)
            {
                break;
            }
        }

        return AttemptResult.Ok();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            // 持续直播响应停止时直接关闭，避免后台继续读取旧连接。
            MaxResponseDrainSize = 0,
            AllowAutoRedirect = true
        };

        return new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static void EnsureOutputPath(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    private readonly record struct AttemptResult(
        bool Success, bool Fatal, bool Cancelled, string? Error, bool RetryableSourceFailure = false)
    {
        public static AttemptResult Ok() => new(true, false, false, null);
        public static AttemptResult Retry(string error, bool retryableSourceFailure) => new(false, false, false, error, retryableSourceFailure);
        public static AttemptResult Fail(string error, bool retryableSourceFailure = false) => new(false, true, false, error, retryableSourceFailure);
        public static AttemptResult Stopped() => new(false, false, true, null);
    }
}
