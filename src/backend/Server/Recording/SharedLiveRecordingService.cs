using System.Threading.Channels;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

internal readonly record struct UdpRecordingBudget(int MediaBytes, int FecBytes, int WriterBlocks)
{
    public static UdpRecordingBudget Calculate(AppConfig config, long availableBytes)
    {
        const int mib = 1024 * 1024;
        // 最多各用可用内存的 1/8 规划接收与写入，按并发上限均分，仅积压时按需持有。
        var writers = RecordingManager.GetWriterLimit(config);
        var sources = Math.Max(1, Math.Min(config.MaxRecordingTasks, writers));
        var pool = (availableBytes > 0 ? availableBytes : 256L * mib) / 8;
        var receive = Math.Min(pool / sources, 96 * mib);
        var fec = Math.Max(65536, (int)(receive / 9));
        var media = Math.Max(65536, (int)receive - fec);
        var blocks = Math.Min(pool / writers, 96 * mib) / BatchedTsStream.BlockSize;
        return new(media, fec, Math.Max(1, (int)blocks));
    }
}

internal sealed class SharedLiveRecordingService(
    HttpLiveRecordingService http,
    UdpLiveRecordingService udp,
    ILogger<SharedLiveRecordingService> logger,
    ConfigurationService? configuration = null)
{
    // 按块的最大尺寸控制每个任务的缓冲上限。队列只在实际积压时持有数据。
    private const int HttpQueueCapacity = 50 * 1024 * 1024 / BatchedTsStream.BlockSize;
    private readonly object _sync = new();
    private readonly Dictionary<LiveRecordingSourceKey, SourceSession> _sources = [];

    public async Task<RecordingResult> RecordAsync(
        RecordingTask task,
        LiveRecordingSourceKey key,
        string outputPath,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false)
    {
        long bytesWritten = 0;
        // 直播源（直连组播或 udpxy 代理）都需要先加组，启动阶段丢包不计入错误统计。
        using var analysis = new TsLiveAnalysisSession(
            task.TaskName,
            TsLiveAnalysisSession.StartupWarmupSeconds,
            resolveVideoResolution: resolveVideoResolution);

        RecordingResult Finish(string? error, bool retryableSourceFailure = false) => new()
        {
            Success = error is null && !cancellationToken.IsCancellationRequested,
            RetryableSourceFailure = retryableSourceFailure && !cancellationToken.IsCancellationRequested,
            ErrorMessage = error,
            BytesWritten = bytesWritten,
            OutputPath = outputPath,
            TsCheck = analysis.Complete(),
            Resolution = analysis.Resolution
        };

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (output is null && Path.GetDirectoryName(outputPath) is { Length: > 0 } directory)
            {
                Directory.CreateDirectory(directory);
            }

            await using var file = output is null
                ? new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous)
                : null;
            await using var buffer = file is null ? null : new BufferedStream(file, 128 * 1024);
            var sink = output ?? buffer!;
            await using var subscription = Subscribe(key, task);
            analysis.ReadUdpReception = subscription.ReadReception;
            using var stop = cancellationToken.UnsafeRegister(static state => ((Subscription)state!).Stop(), subscription);
            var lastProgress = DateTime.UtcNow;

            // 停录时先关闭这个订阅，再写完它已经收到的块。其他订阅继续收流。
            await foreach (var data in subscription.Queue.Reader.ReadAllAsync())
            {
                await sink.WriteAsync(data, CancellationToken.None);
                bytesWritten += data.Length;
                analysis.Append(data.Span);
                var now = DateTime.UtcNow;
                if (now - lastProgress >= TimeSpan.FromSeconds(1))
                {
                    onProgress(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis.GetSummary() });
                    lastProgress = now;
                }
            }

            await sink.FlushAsync(CancellationToken.None);
            onProgress(new RecordingProgress { BytesWritten = bytesWritten, TsCheck = analysis.GetSummary() });
            return Finish(subscription.ErrorMessage, subscription.RetryableSourceFailure);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Finish(null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "直播任务 {TaskId} 写入录像失败", task.Id);
            return Finish(ex.Message);
        }
    }

    private Subscription Subscribe(LiveRecordingSourceKey key, RecordingTask task)
    {
        var budget = key.UdpSource is null ? default : UdpRecordingBudget.Calculate(
            configuration?.GetAppConfig() ?? new AppConfig(), GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        // 共享源可能早于当前并发配置启动，新任务按当前额度创建自己的写盘队列。
        var writerBlocks = key.UdpSource is null ? HttpQueueCapacity : budget.WriterBlocks;
        lock (_sync)
        {
            _sources.TryGetValue(key, out var previous);
            if (previous?.TrySubscribe(task.Id, writerBlocks) is { } existing)
            {
                return existing;
            }

            var source = new SourceSession(key.UdpSource is null ? null : new UdpReceptionStats(), budget);
            var subscription = source.TrySubscribe(task.Id, writerBlocks)!;
            _sources[key] = source;
            _ = Task.Run(() => ReceiveAsync(key, task, source, previous?.Completion.Task ?? Task.CompletedTask));
            return subscription;
        }
    }

    // 预热只建立上游和 RTP/FEC 历史。预约到点才创建写入订阅，沿用正常的调度和文件创建流程。
    internal void SyncWarmups(Dictionary<LiveRecordingSourceKey, RecordingTask> upcoming,
        HashSet<LiveRecordingSourceKey> active, AppConfig config)
    {
        lock (_sync)
        {
            foreach (var (key, source) in _sources)
            {
                if (!upcoming.ContainsKey(key) && !active.Contains(key)) source.CancelWarmup();
            }

            var delayMs = 0;
            foreach (var (key, task) in upcoming)
            {
                if (_sources.ContainsKey(key)) continue;
                var budget = UdpRecordingBudget.Calculate(config, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
                var source = new SourceSession(new UdpReceptionStats(warming: true), budget);
                _sources.Add(key, source);
                // 临近开录时缩短错峰时间，避免预约到点仍在等待加组。
                var remainingMs = Math.Max(0, (task.StartTime - DateTimeOffset.UtcNow).TotalMilliseconds - 250);
                var delay = TimeSpan.FromMilliseconds(Math.Min(delayMs, remainingMs));
                var ready = source.WaitForWarmupAsync(delay);
                _ = Task.Run(() => ReceiveAsync(key, task, source, ready));
                delayMs += 150;
            }
        }
    }

    internal Task StopWarmupsAsync()
    {
        lock (_sync)
        {
            return Task.WhenAll(_sources.Values.Where(source => source.CancelWarmup())
                .Select(source => source.Completion.Task));
        }
    }

    public Dictionary<long, int> GetSharedTaskCounts()
    {
        var counts = new Dictionary<long, int>();
        lock (_sync)
        {
            foreach (var source in _sources.Values)
            {
                source.AddSharedTaskCounts(counts);
            }
        }
        return counts;
    }

    private async Task ReceiveAsync(LiveRecordingSourceKey key, RecordingTask task, SourceSession source, Task ready)
    {
        string? error = null;
        var retryableSourceFailure = false;
        try
        {
            // 等待上一批订阅关闭，或等待预热错峰时间。
            await ready;
            var token = source.Cancellation.Token;
            token.ThrowIfCancellationRequested();
            var result = key.HttpUrl is { } url
                ? await http.ForwardAsync(task with { Url = url }, source.Output, token)
                : await udp.ForwardRecordingAsync(task, source.Output, token, source.Reception!, source.Budget);
            error = result.ErrorMessage ?? (token.IsCancellationRequested ? null : "直播源已停止");
            retryableSourceFailure = result.RetryableSourceFailure;
        }
        catch (OperationCanceledException) when (source.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "共享直播源收流失败，频道 {ChannelId}", task.ChannelId);
            error = ex.Message;
        }
        finally
        {
            source.Complete(error, retryableSourceFailure);
            lock (_sync)
            {
                if (_sources.GetValueOrDefault(key) == source)
                {
                    _sources.Remove(key);
                }
            }

            try
            {
                await source.StopCompletion;
            }
            finally
            {
                source.Output.Dispose();
                source.Cancellation.Dispose();
                source.Completion.TrySetResult();
            }
        }
    }

    private sealed class SourceSession
    {
        private readonly List<Subscription> _subscriptions = [];
        private bool _closed;
        private TaskCompletionSource? _warmup;

        public SourceSession(UdpReceptionStats? reception, UdpRecordingBudget budget)
        {
            Budget = budget;
            Reception = reception;
            Output = new BatchedTsStream(Publish, alignPackets: true);
        }

        public UdpRecordingBudget Budget { get; }
        public UdpReceptionStats? Reception { get; }

        public BatchedTsStream Output { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StopCompletion { get; private set; } = Task.CompletedTask;

        public Task WaitForWarmupAsync(TimeSpan delay)
        {
            // 临时任务提前订阅同一个源时，立即结束错峰等待。
            _warmup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return Task.WhenAny(_warmup.Task, Task.Delay(delay, Cancellation.Token));
        }

        public bool CancelWarmup()
        {
            lock (Output.SyncRoot)
            {
                if (_warmup is null) return false;
                RequestStop();
                return true;
            }
        }

        public Subscription? TrySubscribe(long taskId, int writerBlocks)
        {
            lock (Output.SyncRoot)
            {
                if (_closed)
                {
                    return null;
                }

                // 先给已有任务发送待发的完整 TS 包，新任务从之后的数据开始写。
                Output.Flush();
                if (_closed)
                {
                    return null;
                }

                var subscription = new Subscription(this, taskId, writerBlocks);
                _subscriptions.Add(subscription);
                _warmup?.TrySetResult();
                _warmup = null;
                return subscription;
            }
        }

        public void AddSharedTaskCounts(Dictionary<long, int> counts)
        {
            lock (Output.SyncRoot)
            {
                if (_closed || _subscriptions.Count < 2)
                {
                    return;
                }

                foreach (var subscription in _subscriptions)
                {
                    counts[subscription.TaskId] = _subscriptions.Count;
                }
            }
        }

        public Task Unsubscribe(Subscription subscription)
        {
            lock (Output.SyncRoot)
            {
                if (_subscriptions.Contains(subscription))
                {
                    Output.Flush();
                    if (_subscriptions.Count == 1 && _subscriptions[0] == subscription)
                    {
                        // 最后一个任务等上游收尾，接收 UDP 队列、RTP 重排窗口和 HTTP 读缓冲中已有的数据。
                        RequestStop();
                    }
                    else if (_subscriptions.Remove(subscription))
                    {
                        subscription.Complete(null);
                    }
                }

                // 写入失败或队列满也必须等最后一路收流关闭，以便调度器释放名额。
                return _closed ? Completion.Task : Task.CompletedTask;
            }
        }

        public void Complete(string? error, bool retryableSourceFailure)
        {
            lock (Output.SyncRoot)
            {
                _closed = true;
                Output.Flush();
                foreach (var subscription in _subscriptions)
                {
                    subscription.Complete(error, retryableSourceFailure);
                }
                _subscriptions.Clear();
            }
        }

        // BatchedTsStream 调用本方法时持有 Output.SyncRoot。
        private void Publish(ReadOnlyMemory<byte> data)
        {
            for (var i = _subscriptions.Count - 1; i >= 0; i--)
            {
                var subscription = _subscriptions[i];
                if (!subscription.Queue.Writer.TryWrite(data))
                {
                    _subscriptions.RemoveAt(i);
                    subscription.Complete("录像写入缓冲已满，保存已接收的数据后停止");
                }
            }

            StopIfUnused();
        }

        private void StopIfUnused()
        {
            if (_warmup is null && _subscriptions.Count == 0)
            {
                RequestStop();
            }
        }

        private void RequestStop()
        {
            if (!_closed)
            {
                _closed = true;
                StopCompletion = Cancellation.CancelAsync();
            }
        }
    }

    private sealed class Subscription(SourceSession source, long taskId, int writerBlocks) : IAsyncDisposable
    {
        // 共享源的累计值只取当前任务订阅期间的增量，排空写入队列时不继续累加。
        private readonly UdpReceptionStats.Window? _window = source.Reception?.Subscribe();
        private UdpReceptionSummary? _finalReception;

        public UdpReceptionSummary? ReadReception()
        {
            var current = source.Reception?.Snapshot(_window);
            return Volatile.Read(ref _finalReception) ?? current;
        }

        public long TaskId { get; } = taskId;
        public Channel<ReadOnlyMemory<byte>> Queue { get; } = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(writerBlocks)
            { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public string? ErrorMessage { get; private set; }
        public bool RetryableSourceFailure { get; private set; }

        public void Complete(string? error, bool retryableSourceFailure = false)
        {
            Volatile.Write(ref _finalReception, source.Reception?.Snapshot(_window, unsubscribe: true));
            ErrorMessage = error;
            RetryableSourceFailure = retryableSourceFailure;
            Queue.Writer.TryComplete();
        }

        public void Stop() => _ = source.Unsubscribe(this);

        public ValueTask DisposeAsync() => new(source.Unsubscribe(this));
    }
}
