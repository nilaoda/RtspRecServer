using System.Net;
using System.Net.Sockets;
using System.Text;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;
using RtspRecServer.Tests.TestSupport;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace RtspRecServer.Tests.Recording;

public class HlsRecordingServiceTests
{
    private static readonly TimeSpan ShortResponseBodyTimeout = TimeSpan.FromSeconds(1);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)] // Cancellation during the final progress callback keeps the old result.
    public async Task RecordAsync_EmptyEndListUsesLookbackFlag(bool isLookback, bool cancelOnFinalProgress)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var serverStop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new MemoryStream();
        var serverTask = ServeAsync(listener, serverStop.Token,
            ("/media.m3u8", "application/vnd.apple.mpegurl", Utf8("#EXTM3U\n#EXT-X-ENDLIST\n")));
        long reportedBytes = -1;

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsHls = true, IsLookback = isLookback },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP",
                onProgress: progress =>
                {
                    reportedBytes = progress.BytesWritten;
                    if (cancelOnFinalProgress) cancellation.Cancel();
                },
                cancellationToken: cancellation.Token, output: output);

            await serverTask;
            Assert.Equal(!isLookback || cancelOnFinalProgress, result.Success);
            Assert.Equal(isLookback && !cancelOnFinalProgress ? "HLS 回看播放列表已结束，未录到任何媒体数据" : null,
                result.ErrorMessage);
            Assert.Equal(0, result.BytesWritten);
            Assert.Equal(0, reportedBytes);
            Assert.Empty(output.ToArray());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task RecordAsync_LiveRateIncludesPlaylistWaitAndExcludesInitialBacklog()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false).Bytes;
        var second = fixture.NextSegment(stalePrefix: false).Bytes;
        var samples = new List<RecordingProgress>();

        var (result, _) = await RecordSegmentsAsync([first, second],
            refreshedDiscontinuitySequence: 5, onProgress: samples.Add);

        Assert.True(result.Success);
        Assert.Equal(0d, samples[0].CurrentBitrateKbps);
        // The fixture waits one second before fetching the second playlist.
        Assert.InRange(samples[^1].CurrentBitrateKbps!.Value, double.Epsilon, second.Length * 8.0 / 990);
    }

    [Fact]
    public async Task RecordAsync_RetriesAndReportsStalledPlaylistBody()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var requests = 0;
        var server = ServeStalledResponsesAsync();

        try
        {
            var recorder = new HlsRecordingService(null, null, ShortResponseBodyTimeout);
            var result = await recorder.RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsHls = true, IsLookback = true },
                string.Empty, null, "MP2T/TCP", _ => { }, deadline.Token, Stream.Null).WaitAsync(deadline.Token);

            Assert.False(result.Success);
            Assert.True(result.RetryableSourceFailure);
            Assert.Contains("HLS 播放列表响应体读取超时", result.ErrorMessage);
            Assert.Equal(0, result.BytesWritten);
            Assert.Equal(3, Volatile.Read(ref requests));
        }
        finally
        {
            deadline.Cancel();
            await server;
        }

        async Task ServeStalledResponsesAsync()
        {
            var clients = new List<TcpClient>();
            var prefix = Utf8("#EXTM3U\n");
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    var client = await listener.AcceptTcpClientAsync(deadline.Token);
                    clients.Add(client);
                    var stream = client.GetStream();
                    var request = await ReadRequestHeadersAsync(stream, deadline.Token);
                    Assert.StartsWith("GET /media.m3u8 ", request);
                    Interlocked.Increment(ref requests);
                    await WriteResponseHeadersAsync(stream, "application/vnd.apple.mpegurl", prefix.Length + 1, deadline.Token);
                    await stream.WriteAsync(prefix, deadline.Token);
                }

                // Keep the connections open so the client sees a stall, not a truncated response.
                await Task.Delay(Timeout.InfiniteTimeSpan, deadline.Token);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
            }
            finally
            {
                foreach (var client in clients)
                {
                    client.Dispose();
                }
            }
        }
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    [InlineData(false, 32768)]
    public async Task RecordAsync_PrefetchesConcurrentlyAndWritesInOrder(bool failFirstPrefetch, int secondPackets)
    {
        var directory = Directory.CreateTempSubdirectory("hls-concurrent-");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateTsPayload(4, 0x11);
        var second = CreateTsPayload(secondPackets, 0x22);
        var playlist = Utf8("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:1\n#EXTINF:6,\nfirst.ts\n#EXTINF:6,\nsecond.ts\n#EXT-X-ENDLIST\n");
        var requests = new List<Task>();
        var secondRequests = 0;
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < (failFirstPrefetch ? 4 : 3); i++)
            {
                var client = await listener.AcceptTcpClientAsync(deadline.Token);
                requests.Add(Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var request = await ReadRequestHeadersAsync(stream, deadline.Token);
                        var path = request.Split(' ')[1];
                        var body = path == "/media.m3u8" ? playlist : path == "/first.ts" ? first : second;
                        if (path == "/first.ts")
                        {
                            firstStarted.TrySetResult();
                            await secondReady.Task.WaitAsync(deadline.Token);
                        }
                        else if (path == "/second.ts")
                        {
                            var requestNumber = Interlocked.Increment(ref secondRequests);
                            await firstStarted.Task.WaitAsync(deadline.Token);
                            if (failFirstPrefetch && requestNumber == 1)
                            {
                                await stream.WriteAsync("HTTP/1.1 503 Unavailable\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), deadline.Token);
                                secondReady.TrySetResult();
                                return;
                            }
                        }
                        await WriteResponseHeadersAsync(stream, "application/octet-stream", body.Length, deadline.Token);
                        // 只等第二片开始传输，避免在小内存环境中与预取背压互相等待。
                        const int prefix = 1024 * 1024;
                        if (path == "/second.ts" && body.Length > prefix)
                        {
                            await stream.WriteAsync(body.AsMemory(0, prefix), deadline.Token);
                            secondReady.TrySetResult();
                            await stream.WriteAsync(body.AsMemory(prefix), deadline.Token);
                        }
                        else
                        {
                            await stream.WriteAsync(body, deadline.Token);
                            if (path == "/second.ts") secondReady.TrySetResult();
                        }
                    }
                }, deadline.Token));
            }
            await Task.WhenAll(requests);
        }, deadline.Token);
        try
        {
            var config = new RtspRecServer.Server.Services.ConfigurationService(directory.FullName);
            using var output = new MemoryStream();
            var result = await new HlsRecordingService(config).RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsHls = true },
                Path.Combine(directory.FullName, "output.ts"), null, "MP2T/TCP", _ => { }, deadline.Token, output);
            await server;
            AssertRecordedBytes(result, output.ToArray(), first, second);
            Assert.Equal(failFirstPrefetch ? 2 : 1, secondRequests);
            Assert.Empty(Directory.GetFiles(directory.FullName, ".hls-prefetch-*.tmp"));
        }
        finally
        {
            deadline.Cancel();
            listener.Stop();
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordAsync_StreamsPrefetchAndCleansUpWhenInterrupted(bool cancelByCaller)
    {
        var directory = Directory.CreateTempSubdirectory("hls-prefetch-stop-");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = CreateTsPayload(4, 0x11);
        var second = CreateTsPayload(4, 0x22);
        var playlist = Utf8("#EXTM3U\n#EXTINF:6,\nfirst.ts\n#EXTINF:6,\nsecond.ts\n#EXT-X-ENDLIST\n");
        var server = Task.Run(async () =>
        {
            var requests = new List<Task>();
            for (var i = 0; i < 3; i++)
            {
                var client = await listener.AcceptTcpClientAsync(deadline.Token);
                requests.Add(Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var path = (await ReadRequestHeadersAsync(stream, deadline.Token)).Split(' ')[1];
                        if (path == "/first.ts") await secondSent.Task.WaitAsync(deadline.Token);
                        var body = path == "/media.m3u8" ? playlist : path == "/first.ts" ? first : second;
                        await WriteResponseHeadersAsync(stream, "application/octet-stream", path == "/second.ts" ? second.Length * 2 : body.Length, deadline.Token);
                        await stream.WriteAsync(body, deadline.Token);
                        if (path == "/second.ts")
                        {
                            secondSent.TrySetResult();
                            await release.Task.WaitAsync(deadline.Token);
                        }
                    }
                }, deadline.Token));
            }
            await Task.WhenAll(requests);
        }, deadline.Token);
        try
        {
            var config = new RtspRecServer.Server.Services.ConfigurationService(directory.FullName);
            using var output = new ObservingOutputStream(first.Length + 188);
            var recorder = new HlsRecordingService(config, psiLogRoot: null,
                responseBodyTimeout: cancelByCaller ? null : ShortResponseBodyTimeout);
            var recording = recorder.RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsHls = true },
                Path.Combine(directory.FullName, "output.ts"), null, "MP2T/TCP", _ => { }, stop.Token, output);
            if (cancelByCaller)
            {
                await output.ThresholdReached.WaitAsync(deadline.Token);
                stop.Cancel();
            }

            var result = await recording.WaitAsync(deadline.Token);
            release.TrySetResult();
            await server;
            Assert.False(result.Success);
            Assert.Equal(!cancelByCaller, result.RetryableSourceFailure);
            Assert.Equal(output.Length, result.BytesWritten);
            if (cancelByCaller)
            {
                Assert.Null(result.ErrorMessage);
            }
            else
            {
                Assert.False(stop.IsCancellationRequested);
                Assert.Contains("HLS 分片响应体读取超时", result.ErrorMessage);
                Assert.Equal(first.Concat(second).ToArray(), output.ToArray());
            }
            Assert.Empty(Directory.GetFiles(directory.FullName, ".hls-prefetch-*.tmp"));
        }
        finally
        {
            release.TrySetResult();
            deadline.Cancel();
            listener.Stop();
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RecordAsync_WarmupUsesMediaTimeForHlsErrors()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(PatPid, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(VideoPid, (0x1B, VideoPid)))
        };
        for (var step = 0; step < 28; step++)
        {
            var packet = TsPacketBuilder.WithPcr(step * 22_500L * 300);
            packet[1] = (byte)(VideoPid >> 8);
            packet[2] = (byte)(VideoPid & 0xFF);
            packets.Add(packet);
            if (step is 4 or 24)
            {
                var damaged = CreatePayloadPacket(0x0200, 0);
                damaged[1] |= 0x80;
                packets.Add(damaged);
            }
        }

        var segment = packets.SelectMany(packet => packet).ToArray();
        var (result, output) = await RecordSegmentsAsync([segment]);

        AssertRecordedBytes(result, output, segment);
        Assert.NotNull(result.TsCheck);
        Assert.Equal(1, result.TsCheck.StartupAnomalies);
        Assert.Equal(1, result.TsCheck.ErrorCount);
        Assert.Equal("error", result.TsCheck.Verdict);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordAsync_ReportsHlsMediaDuration(bool isLookback)
    {
        const long second = 27_000_000;
        var first = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(0), TsPacketBuilder.WithPcr(60 * second), TsPacketBuilder.WithPcr(120 * second));
        var secondSegment = TsPacketBuilder.Concatenate(
            TsPacketBuilder.WithPcr(10 * second), TsPacketBuilder.WithPcr(27 * second));
        RecordingProgress? latest = null;

        var (result, output) = await RecordSegmentsAsync([first, secondSegment],
            discontinuityBeforeSecond: true, isLookback: isLookback, onProgress: progress => latest = progress);

        AssertRecordedBytes(result, output, first, secondSegment);
        Assert.Equal(137d, result.PcrElapsedSeconds);
        Assert.NotNull(latest);
        Assert.Equal(137d, latest.PcrElapsedSeconds);
    }

    [Fact]
    public async Task RecordAsync_FollowsMasterPlaylistAndConcatenatesSegments()
    {
        var segment1 = CreateTsPayload(2, 0x11);
        var segment2 = CreateTsPayload(2, 0x22);
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-hls-{Guid.NewGuid():N}.ts");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = ServeAsync(listener, cancellation.Token,
            ("/master.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000\nmedia.m3u8\n")),
            ("/media.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:42\n#EXTINF:6,\nseg1.ts\n#EXTINF:6,\nseg2.ts\n#EXT-X-ENDLIST\n")),
            ("/seg1.ts", "video/mp2t", segment1),
            ("/seg2.ts", "video/mp2t", segment2));

        try
        {
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/master.m3u8",
                IsLive = true
            };
            long reportedBytes = 0;

            var result = await new HlsRecordingService().RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: progress => reportedBytes = progress.BytesWritten,
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(segment1.Length + segment2.Length, result.BytesWritten);
            Assert.Equal(result.BytesWritten, reportedBytes);
            var expected = segment1.Concat(segment2).ToArray();
            Assert.Equal(expected, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            listener.Stop();
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
    }

    [Theory]
    [InlineData(600, true)]
    [InlineData(1200, false)] // Untagged private streams still require continuous ES counters.
    [InlineData(1398, true)]
    [InlineData(2046, true)] // PAT at #2046 and PMT at #2047: both fit in 2048 packets.
    public async Task RecordAsync_RepairsOnlyConfirmedOldPsiCopies(int resumePacketIndex, bool ac3Registration)
    {
        var fixture = new PsiStreamFixture(ac3Registration);
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true, resumePacketIndex: resumePacketIndex);
        AssertConfirmedFixtureBoundary(first.Bytes, second.Bytes, resumePacketIndex);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes);
        Assert.NotNull(result.TsCheck);
        Assert.Equal(0, AnalyzeOutput(output).TotalErrorCount);
        Assert.Equal(0, result.TsCheck.ContinuityErrors);
        if (ac3Registration)
        {
            Assert.Contains(result.TsCheck.AudioTracks,
                track => track.Pid == AudioPid && track.Label.Contains("AC-3", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_PsiLoggingDoesNotChangeOutput(bool enablePsiDebug)
    {
        var sink = new PsiLogSink();
        var loggerConfiguration = new LoggerConfiguration().MinimumLevel.Information();
        if (enablePsiDebug)
        {
            loggerConfiguration.MinimumLevel.Override(HlsRecordingService.PsiLogSource, LogEventLevel.Debug);
        }
        using var logger = loggerConfiguration.WriteTo.Sink(sink).CreateLogger();
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes], psiLogRoot: logger);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes);
        if (!enablePsiDebug)
        {
            Assert.Empty(sink.Events);
            return;
        }

        Assert.Collection(sink.Events,
            item => AssertRepairEvent(item, PatPid, 0),
            item => AssertRepairEvent(item, PmtPid, 1));

        void AssertRepairEvent(LogEvent item, int pid, int prefixIndex)
        {
            Assert.Equal(LogEventLevel.Debug, item.Level);
            Assert.Equal("RtspRecServer.HlsPsi", Property<string>(Constants.SourceContextPropertyName));
            Assert.Equal(43L, Property<long>("Sequence"));
            Assert.Equal(pid, Property<int>("Pid"));
            Assert.Equal(PacketCounter(second.Bytes, prefixIndex), Property<int>("ActualCc"));
            Assert.Equal(PacketCounter(second.RepairedBytes, prefixIndex), Property<int>("PreviousCc"));

            T Property<T>(string name) => Assert.IsType<T>(Assert.IsType<ScalarValue>(item.Properties[name]).Value);
        }
    }

    [Theory]
    [InlineData(PatPid, 0)]
    [InlineData(PmtPid, 1)]
    public async Task RecordAsync_RepairsWhenOnlyOnePsiPrefixNeedsCorrection(int unchangedPid, int unchangedIndex)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        AssertConfirmedFixtureBoundary(first.Bytes, second.Bytes, 1200);

        // Keep one table identical to the previous segment's last packet while the
        // other remains an older source copy that still needs a confirmed repair.
        var previousIndex = FindLastPacket(first.Bytes, unchangedPid);
        var previousPacket = first.Bytes.AsSpan(previousIndex * PacketSize, PacketSize).ToArray();
        ReplacePacket(second.Bytes, unchangedIndex, previousPacket);
        Assert.Equal(previousPacket, second.Bytes.AsSpan(unchangedIndex * PacketSize, PacketSize).ToArray());
        Assert.Equal(previousPacket, second.RepairedBytes.AsSpan(unchangedIndex * PacketSize, PacketSize).ToArray());
        Assert.NotEqual(PacketCounter(second.Bytes, 1 - unchangedIndex),
            PacketCounter(second.RepairedBytes, 1 - unchangedIndex));

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes);
        Assert.NotNull(result.TsCheck);
        Assert.Equal(0, AnalyzeOutput(output).TotalErrorCount);
    }

    [Fact]
    public async Task RecordAsync_RepairsAcrossMultipleAdjacentSegments()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        var third = fixture.NextSegment(stalePrefix: true, resumePacketIndex: 1398);
        AssertConfirmedFixtureBoundary(first.Bytes, second.Bytes, 1200);
        AssertConfirmedFixtureBoundary(second.Bytes, third.Bytes, 1398);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes, third.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes, third.RepairedBytes);
        Assert.NotNull(result.TsCheck);
        Assert.Equal(0, AnalyzeOutput(output).TotalErrorCount);
    }

    [Fact]
    public async Task RecordAsync_DoesNotTreatRepairedOutputAsPreviousSourcePsiHistory()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        var third = fixture.NextSegment(stalePrefix: true);
        AssertConfirmedFixtureBoundary(first.Bytes, second.Bytes, 1200);

        // The second segment's repair creates a PAT CC that was never present in its
        // source. The third segment replays that generated packet, not a source sample.
        var generatedPat = second.RepairedBytes.AsSpan(0, PacketSize).ToArray();
        Assert.DoesNotContain(Enumerable.Range(0, second.Bytes.Length / PacketSize), index =>
            second.Bytes.AsSpan(index * PacketSize, PacketSize).SequenceEqual(generatedPat));
        ReplacePacket(third.Bytes, 0, generatedPat);
        AssertConfirmedFixtureBoundary(second.Bytes, third.Bytes, 1200, requirePatOriginalSample: false);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes, third.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes, third.Bytes);
        Assert.NotNull(result.TsCheck);
        Assert.True(AnalyzeOutput(output).TotalErrorCount > 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordAsync_LeavesContinuousHlsBoundaryUnchanged(bool ac3Registration)
    {
        var fixture = new PsiStreamFixture(ac3Registration);
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: false);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.Bytes);
        Assert.NotNull(result.TsCheck);
        Assert.Equal(0, AnalyzeOutput(output).TotalErrorCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordAsync_RequiresContinuityForPrivateEsWithOrWithoutAc3Registration(bool ac3Registration)
    {
        var fixture = new PsiStreamFixture(ac3Registration);
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        ShiftFirstPayloadCounter(second.Bytes, AudioPid, 2);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.Bytes);
        Assert.NotNull(result.TsCheck);
        var analysis = AnalyzeOutput(output);
        Assert.True(analysis.TotalErrorCount > 0);
        Assert.True(analysis.Pids[AudioPid].ErrorCount > 0);
        Assert.Contains(analysis.Events, item => item.Pid == AudioPid && item.Severity == TsCheckSeverity.Error);
    }

    [Fact]
    public async Task RecordAsync_LeavesFirstSegmentUnchangedEvenIfItStartsWithOldCopies()
    {
        var fixture = new PsiStreamFixture();
        _ = fixture.NextSegment(stalePrefix: false); // Not sent: the recorder cannot know this history.
        var firstRecorded = fixture.NextSegment(stalePrefix: true);

        var (result, output) = await RecordSegmentsAsync([firstRecorded.Bytes]);

        AssertRecordedBytes(result, output, firstRecorded.Bytes);
        Assert.NotNull(result.TsCheck);
        Assert.True(AnalyzeOutput(output).TotalErrorCount > 0);
    }

    [Fact]
    public async Task RecordAsync_LeavesUnconfirmedShortCounterRestartUnchanged()
    {
        // A boundary restart alone is not evidence of a stale-copy/main-chain pattern.
        var first = CreatePsiAvSegment(patCc: 0, pmtCc: 0, videoCc: 0, audioCc: 0);
        var second = CreatePsiAvSegment(patCc: 0, pmtCc: 0, videoCc: 1, audioCc: 1);

        var (result, output) = await RecordSegmentsAsync([first, second]);

        AssertRecordedBytes(result, output, first, second);
    }

    [Fact]
    public async Task RecordAsync_DoesNotRepairForwardPsiCcSkipsAtBoundary()
    {
        var first = CreatePsiAvSegment(patCc: 0, pmtCc: 0, videoCc: 0, audioCc: 0);
        var second = CreatePsiAvSegment(patCc: 2, pmtCc: 2, videoCc: 1, audioCc: 1);

        var (result, output) = await RecordSegmentsAsync([first, second]);

        AssertRecordedBytes(result, output, first, second);
        Assert.NotNull(result.TsCheck);
        var analysis = AnalyzeOutput(output);
        Assert.True(analysis.TotalErrorCount > 0);
        Assert.Contains(analysis.Pids.Values, pid => pid.ContinuityErrors > 0);
    }

    [Fact]
    public async Task RecordAsync_LeavesAmbiguousShortBoundaryUnchanged()
    {
        var first = CreatePsiAvSegment(patCc: 0, pmtCc: 0, videoCc: 0, audioCc: 0);
        var second = CreatePsiAvSegment(patCc: 0, pmtCc: 1, videoCc: 1, audioCc: 1);

        var (result, output) = await RecordSegmentsAsync([first, second]);

        AssertRecordedBytes(result, output, first, second);
    }

    [Theory]
    [InlineData("not-seen-before")]
    [InlineData("packet-padding-changed")]
    [InlineData("pat-changed")]
    [InlineData("pmt-changed")]
    [InlineData("pat-crc")]
    [InlineData("pmt-crc")]
    [InlineData("video-gap")]
    [InlineData("private-es-gap")]
    [InlineData("missing-previous-audio")]
    [InlineData("missing-current-audio")]
    [InlineData("sparse-current-audio")]
    [InlineData("missing-previous-private-es")]
    [InlineData("missing-current-private-es")]
    [InlineData("past-2048-packets")]
    public async Task RecordAsync_LeavesUnconfirmedOrDamagedBoundariesUnchanged(string scenario)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false,
            includeAudio: scenario != "missing-previous-audio",
            includePrivateEs: scenario != "missing-previous-private-es");
        var second = fixture.NextSegment(stalePrefix: true,
            resumePacketIndex: scenario == "past-2048-packets" ? 2048 : 1200,
            includeAudio: scenario != "missing-current-audio",
            includePrivateEs: scenario != "missing-current-private-es",
            audioStartPacket: scenario == "sparse-current-audio" ? 2200 : 0);

        switch (scenario)
        {
            case "not-seen-before":
                SetPacketCounter(second.Bytes, 0, 0);
                SetPacketCounter(second.Bytes, 1, 0);
                break;
            case "packet-padding-changed":
                second.Bytes[PacketSize - 1] ^= 1; // PSI section/CRC is unchanged; whole packet differs.
                break;
            case "pat-changed":
                ReplacePacket(second.Bytes, 0, CreatePsiPacket(PatPid,
                    PacketCounter(second.Bytes, 0), BuildPatSection(PmtPid, transportStreamId: 2)));
                break;
            case "pmt-changed":
                ReplacePacket(second.Bytes, 1, CreatePsiPacket(PmtPid,
                    PacketCounter(second.Bytes, 1), BuildFixturePmtSection(ac3Registration: false)));
                break;
            case "pat-crc":
                second.Bytes[5 + fixture.PatSection.Length - 1] ^= 1;
                break;
            case "pmt-crc":
                second.Bytes[PacketSize + 5 + fixture.PmtSection.Length - 1] ^= 1;
                break;
            case "video-gap":
                ShiftFirstPayloadCounter(second.Bytes, VideoPid, 2);
                break;
            case "private-es-gap":
                ShiftFirstPayloadCounter(second.Bytes, PrivatePid, 2);
                break;
        }

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.Bytes);
        Assert.NotNull(result.TsCheck);
        var analysis = AnalyzeOutput(output);
        Assert.True(analysis.TotalErrorCount > 0);
        if (scenario is "pat-crc" or "pmt-crc")
        {
            Assert.Contains(analysis.Events, item => item.Type == TsCheckEventType.PsiCrcError);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_LeavesExplicitDiscontinuityOrSequenceGapUnchanged(bool sequenceGap)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes],
            discontinuityBeforeSecond: !sequenceGap, sequenceGap: sequenceGap);

        AssertRecordedBytes(result, output, first.Bytes, second.Bytes);
        Assert.NotNull(result.TsCheck);
        Assert.True(AnalyzeOutput(output).TotalErrorCount > 0);
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public async Task RecordAsync_ComparesDiscontinuitySequenceAcrossSlidingPlaylists(
        int refreshedDiscontinuitySequence, bool mayRepair)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        AssertConfirmedFixtureBoundary(first.Bytes, second.Bytes, 1200);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes],
            refreshedDiscontinuitySequence: refreshedDiscontinuitySequence);

        AssertRecordedBytes(result, output, first.Bytes, mayRepair ? second.RepairedBytes : second.Bytes);
        Assert.NotNull(result.TsCheck);
        if (mayRepair)
        {
            Assert.Equal(0, AnalyzeOutput(output).TotalErrorCount);
        }
        else
        {
            Assert.True(AnalyzeOutput(output).TotalErrorCount > 0);
        }
    }

    [Fact]
    public async Task RecordAsync_DoesNotUseTableHistoryFromBeforeThePreviousSegment()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var middle = fixture.NextSegment(stalePrefix: true);
        var last = fixture.NextSegment(stalePrefix: true);
        ReplacePidWithNullPackets(middle.Bytes, PmtPid);

        var (result, output) = await RecordSegmentsAsync([first.Bytes, middle.Bytes, last.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, middle.Bytes, last.Bytes);
        Assert.NotNull(result.TsCheck);
        Assert.True(AnalyzeOutput(output).TotalErrorCount > 0);
    }

    [Theory]
    [InlineData("psi-gap")]
    [InlineData("psi-conflict")]
    [InlineData("audio-conflict")]
    public async Task RecordAsync_RepairDoesNotHideLaterRealAnomalies(string scenario)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        if (scenario == "audio-conflict")
        {
            var packetIndex = FindPacket(second.Bytes, AudioPid, startPacket: 2200);
            var counter = (PacketCounter(second.Bytes, packetIndex) + 15) & 0x0F;
            SetPacketCounter(second.Bytes, packetIndex, counter);
            SetPacketCounter(second.RepairedBytes, packetIndex, counter);
        }
        else
        {
            // #2203 is a null packet, beyond the repair lookahead and after the last main-chain PAT.
            var section = scenario == "psi-conflict"
                ? BuildPatSection(PmtPid, transportStreamId: 2)
                : fixture.PatSection;
            var counter = scenario == "psi-conflict" ? second.LastPatCc : (second.LastPatCc + 2) & 0x0F;
            var packet = CreatePsiPacket(PatPid, counter, section);
            ReplacePacket(second.Bytes, 2203, packet);
            ReplacePacket(second.RepairedBytes, 2203, packet);
        }

        var (result, output) = await RecordSegmentsAsync([first.Bytes, second.Bytes]);

        AssertRecordedBytes(result, output, first.Bytes, second.RepairedBytes);
        Assert.NotNull(result.TsCheck);
        var analysis = AnalyzeOutput(output);
        Assert.True(analysis.TotalErrorCount > 0);
        var affectedPid = scenario == "audio-conflict" ? AudioPid : PatPid;
        var eventType = scenario == "psi-gap" ? TsCheckEventType.ContinuityGap : TsCheckEventType.ConflictingDuplicate;
        Assert.True(analysis.Pids[affectedPid].ErrorCount > 0);
        Assert.Contains(analysis.Events, item => item.Pid == affectedPid && item.Type == eventType &&
                                                 item.Severity == TsCheckSeverity.Error);
        if (scenario == "psi-conflict")
        {
            // ConflictingDuplicate is an error but is not counted in ContinuityErrors.
            Assert.Equal(0, result.TsCheck.ContinuityErrors);
        }
    }

    [Fact]
    public async Task RecordAsync_DoesNotWriteInvalidFirstSegmentPrefixWhenCancelled()
    {
        const int prefixLength = 2 * PacketSize;
        var invalidSegment = Enumerable.Repeat((byte)0x22, 128 * PacketSize).ToArray();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverStop = new CancellationTokenSource();
        using var output = new MemoryStream();
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new RequestCounter();
        var serverTask = ServePartialPreambleAsync(listener, null, invalidSegment, prefixLength,
            truncateBody: false, prefixSent, releaseBody, requests, serverStop.Token);

        try
        {
            var recordTask = new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            // The prefix is shorter than the validation window, so recording must still be waiting.
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            Assert.False(recordTask.IsCompleted);
            cancellation.Cancel();
            var result = await recordTask.WaitAsync(TimeSpan.FromSeconds(8));

            Assert.False(result.Success);
            Assert.Null(result.ErrorMessage);
            Assert.Empty(output.ToArray());
            Assert.Equal(0, result.BytesWritten);
        }
        finally
        {
            cancellation.Cancel();
            releaseBody.TrySetResult(true);
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RecordAsync_PreservesValidPrefixAndDoesNotRetryAfterReadFailure(bool candidateBoundary, bool upstreamTimeout)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var partial = candidateBoundary ? fixture.NextSegment(stalePrefix: true) : first;
        var previous = candidateBoundary ? first.Bytes : null;
        if (candidateBoundary)
        {
            AssertConfirmedFixtureBoundary(first.Bytes, partial.Bytes, 1200);
        }
        const int prefixLength = 4 * PacketSize;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverStop = new CancellationTokenSource();
        using var output = new MemoryStream();
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new RequestCounter();
        var serverTask = ServePartialPreambleAsync(listener, previous, partial.Bytes, prefixLength,
            truncateBody: !upstreamTimeout, prefixSent, releaseBody, requests, serverStop.Token);

        try
        {
            var recorder = new HlsRecordingService(null, null, upstreamTimeout ? ShortResponseBodyTimeout : null);
            var recordTask = recorder.RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            if (!upstreamTimeout)
            {
                // Close before the candidate-prefix decision timeout, after the bytes reach loopback.
                await Task.Delay(TimeSpan.FromMilliseconds(800));
                releaseBody.TrySetResult(true);
            }
            var result = await recordTask.WaitAsync(TimeSpan.FromSeconds(10));

            var expected = (previous ?? []).Concat(partial.Bytes.Take(prefixLength)).ToArray();
            Assert.True(result.RetryableSourceFailure);
            Assert.False(result.Success);
            if (upstreamTimeout)
            {
                Assert.False(cancellation.IsCancellationRequested);
                Assert.Contains("HLS 分片响应体读取超时", result.ErrorMessage);
            }
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(1, Volatile.Read(ref requests.SegmentRequests));
        }
        finally
        {
            cancellation.Cancel();
            releaseBody.TrySetResult(true);
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_SlowOutputDoesNotConsumeNetworkReadBudget()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var segment = CreateTsPayload(4, 0x11);
        using var output = new ObservingOutputStream(segment.Length, ShortResponseBodyTimeout + TimeSpan.FromMilliseconds(500));
        var playlist = Utf8("#EXTM3U\n#EXTINF:6,\nseg.ts\n#EXT-X-ENDLIST\n");
        var server = ServeAsync(listener, deadline.Token,
            ("/media.m3u8", "application/vnd.apple.mpegurl", playlist), ("/seg.ts", "video/mp2t", segment));

        var recorder = new HlsRecordingService(null, null, ShortResponseBodyTimeout);
        var result = await recorder.RecordAsync(
            new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsHls = true, IsLive = true },
            string.Empty, null, "MP2T/TCP", _ => { }, deadline.Token, output).WaitAsync(deadline.Token);

        await server;
        AssertRecordedBytes(result, output.ToArray(), segment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_StreamsThreePacketsBeforeNonCandidateSegmentCompletes(bool hasPreviousSegment)
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var partial = hasPreviousSegment ? fixture.NextSegment(stalePrefix: false) : first;
        var previous = hasPreviousSegment ? first.Bytes : null;
        const int prefixLength = 3 * PacketSize;
        if (previous is not null)
        {
            Assert.Equal((PacketCounter(previous, FindLastPacket(previous, PatPid)) + 1) & 0x0F,
                PacketCounter(partial.Bytes, 0));
            Assert.Equal((PacketCounter(previous, FindLastPacket(previous, PmtPid)) + 1) & 0x0F,
                PacketCounter(partial.Bytes, 1));
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverStop = new CancellationTokenSource();
        using var output = new ObservingOutputStream((previous?.Length ?? 0) + prefixLength);
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new RequestCounter();
        var serverTask = ServePartialPreambleAsync(listener, previous, partial.Bytes, prefixLength,
            truncateBody: false, prefixSent, releaseBody, requests, serverStop.Token);

        try
        {
            var recordTask = new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            await output.ThresholdReached.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(recordTask.IsCompleted);
            Assert.Equal((previous ?? []).Concat(partial.Bytes.Take(prefixLength)).ToArray(), output.ToArray());

            releaseBody.TrySetResult(true);
            var result = await recordTask.WaitAsync(TimeSpan.FromSeconds(8));
            AssertRecordedBytes(result, output.ToArray(), previous ?? [], partial.Bytes);
            Assert.Equal(1, Volatile.Read(ref requests.SegmentRequests));
        }
        finally
        {
            cancellation.Cancel();
            releaseBody.TrySetResult(true);
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_StreamsThreePacketsWhenBothPsiPrefixesMatchPreviousLastPackets()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        foreach (var (pid, prefixIndex) in new[] { (PatPid, 0), (PmtPid, 1) })
        {
            var previousIndex = FindLastPacket(first.Bytes, pid);
            var previousPacket = first.Bytes.AsSpan(previousIndex * PacketSize, PacketSize).ToArray();
            ReplacePacket(second.Bytes, prefixIndex, previousPacket);
            Assert.Equal(previousPacket, second.Bytes.AsSpan(prefixIndex * PacketSize, PacketSize).ToArray());
            Assert.Equal(PacketCounter(first.Bytes, previousIndex), PacketCounter(second.Bytes, prefixIndex));
        }
        Assert.Equal(second.RepairedBytes, second.Bytes);

        const int prefixLength = 3 * PacketSize;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var serverStop = new CancellationTokenSource();
        using var output = new ObservingOutputStream(first.Bytes.Length + prefixLength);
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new RequestCounter();
        var serverTask = ServePartialPreambleAsync(listener, first.Bytes, second.Bytes, prefixLength,
            truncateBody: false, prefixSent, releaseBody, requests, serverStop.Token);

        try
        {
            var recordTask = new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            // The body is still blocked: the prefix must be written before the two-second candidate timeout.
            await output.ThresholdReached.WaitAsync(TimeSpan.FromMilliseconds(1200));
            Assert.False(releaseBody.Task.IsCompleted);
            Assert.False(recordTask.IsCompleted);
            Assert.Equal(first.Bytes.Concat(second.Bytes.Take(prefixLength)).ToArray(), output.ToArray());

            releaseBody.TrySetResult(true);
            var result = await recordTask.WaitAsync(TimeSpan.FromSeconds(8));
            AssertRecordedBytes(result, output.ToArray(), first.Bytes, second.Bytes);
            Assert.Equal(1, Volatile.Read(ref requests.SegmentRequests));
        }
        finally
        {
            cancellation.Cancel();
            releaseBody.TrySetResult(true);
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_FlushesUnconfirmedPrefixWhenSegmentBodyStalls()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        const int prefixLength = 4 * PacketSize;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new ObservingOutputStream(first.Bytes.Length + prefixLength);
        var serverTask = ServeStalledSegmentAsync(listener, first.Bytes, second.Bytes,
            prefixLength, prefixSent, releaseBody, cancellation.Token);

        try
        {
            var recordTask = new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            // Keep the HTTP response blocked longer than the intended two-second bound.
            await Task.Delay(TimeSpan.FromMilliseconds(2300), cancellation.Token);
            await output.ThresholdReached.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(recordTask.IsCompleted);
            Assert.Equal(first.Bytes.Concat(second.Bytes.Take(prefixLength)).ToArray(), output.ToArray());

            releaseBody.TrySetResult(true);
            var result = await recordTask;
            await serverTask;
            AssertRecordedBytes(result, output.ToArray(), first.Bytes, second.Bytes);
            Assert.True(AnalyzeOutput(output.ToArray()).TotalErrorCount > 0);
        }
        finally
        {
            releaseBody.TrySetResult(true);
            cancellation.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_PreservesReceivedPrefixWhenCancelledBeforePreambleIsFull()
    {
        var fixture = new PsiStreamFixture();
        var first = fixture.NextSegment(stalePrefix: false);
        var second = fixture.NextSegment(stalePrefix: true);
        const int prefixLength = 4 * PacketSize;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var prefixSent = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBody = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = new MemoryStream();
        var serverTask = ServeStalledSegmentAsync(listener, first.Bytes, second.Bytes,
            prefixLength, prefixSent, releaseBody, cancellation.Token);
        long reportedBytes = -1;

        try
        {
            var recordTask = new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP",
                onProgress: progress => reportedBytes = progress.BytesWritten,
                cancellationToken: cancellation.Token, output: output);

            await prefixSent.Task.WaitAsync(TimeSpan.FromSeconds(8));
            // Loopback has delivered the small prefix well before the two-second decision timeout.
            await Task.Delay(TimeSpan.FromMilliseconds(800));
            Assert.False(recordTask.IsCompleted);
            Assert.Equal(first.Bytes.Length, output.Length); // The second preamble has not yet been flushed.
            cancellation.Cancel();
            var result = await recordTask;

            var expected = first.Bytes.Concat(second.Bytes.Take(prefixLength)).ToArray();
            Assert.False(result.Success);
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(expected.Length, reportedBytes);
        }
        finally
        {
            releaseBody.TrySetResult(true);
            cancellation.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_DoesNotRetryAfterOutputStreamWritesPartThenThrows()
    {
        var segment = new PsiStreamFixture().NextSegment(stalePrefix: false).Bytes;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverStop = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var output = new PartiallyFailingOutputStream();
        var requests = new RequestCounter();
        var serverTask = ServeUntilStoppedAsync(listener, segment, requests, serverStop.Token);

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP", onProgress: _ => { },
                cancellationToken: cancellation.Token, output: output);

            Assert.False(result.Success);
            Assert.Equal(1, Volatile.Read(ref requests.SegmentRequests));
            Assert.False(result.RetryableSourceFailure);
            Assert.Equal(segment.AsSpan(0, PacketSize).ToArray(), output.ToArray());
        }
        finally
        {
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_CountsSuccessfullyWrittenBytesWhenCancelledMidSegment()
    {
        var segment = new PsiStreamFixture().NextSegment(stalePrefix: false).Bytes;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverStop = new CancellationTokenSource();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var output = new CancellingOutputStream(cancellation);
        var requests = new RequestCounter();
        var serverTask = ServeUntilStoppedAsync(listener, segment, requests, serverStop.Token);
        long reportedBytes = -1;

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty, targetDuration: null, recordingTransport: "MP2T/TCP",
                onProgress: progress => reportedBytes = progress.BytesWritten,
                cancellationToken: cancellation.Token, output: output);

            Assert.False(result.Success);
            Assert.True(output.Length > 0);
            Assert.True(output.Length < segment.Length);
            Assert.Equal(output.Length, result.BytesWritten);
            Assert.Equal(output.Length, reportedBytes);
            Assert.Equal(segment.AsSpan(0, (int)output.Length).ToArray(), output.ToArray());
            Assert.Equal(1, Volatile.Read(ref requests.SegmentRequests));
        }
        finally
        {
            serverStop.Cancel();
            listener.Stop();
            await serverTask;
        }
    }

    [Fact]
    public async Task RecordAsync_SelectsHighestBandwidthVariant()
    {
        var segment = CreateTsPayload(2, 0x44);
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-hls-{Guid.NewGuid():N}.ts");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = ServeAsync(listener, cancellation.Token,
            ("/master.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\nlow.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=9000\nhigh.m3u8\n")),
            ("/high.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nhigh.ts\n#EXT-X-ENDLIST\n")),
            ("/high.ts", "video/mp2t", segment));

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/master.m3u8", IsLive = true },
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(segment, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            listener.Stop();
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
    }

    [Fact]
    public async Task RecordAsync_FallsBackToFirstVariantWhenBandwidthMissing()
    {
        var segment = CreateTsPayload(2, 0x55);
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-hls-{Guid.NewGuid():N}.ts");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = ServeAsync(listener, cancellation.Token,
            ("/master.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-STREAM-INF:PROGRAM-ID=1\nfirst.m3u8\n#EXT-X-STREAM-INF:PROGRAM-ID=1\nsecond.m3u8\n")),
            ("/first.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nfirst.ts\n#EXT-X-ENDLIST\n")),
            ("/first.ts", "video/mp2t", segment));

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/master.m3u8", IsLive = true },
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(segment, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            listener.Stop();
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_AcceptsDirectMediaPlaylist(bool isLookback)
    {
        var segment = CreateTsPayload(400, 0x33);
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-hls-{Guid.NewGuid():N}.ts");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = ServeAsync(listener, cancellation.Token,
            ("/live.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nseg.ts\n#EXT-X-ENDLIST\n")),
            ("/seg.ts", "video/mp2t", segment));

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/live.m3u8", IsLive = !isLookback, IsLookback = isLookback },
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(segment.Length, result.BytesWritten);
            Assert.Null(result.PcrElapsedSeconds);
            Assert.Equal(segment, await File.ReadAllBytesAsync(outputPath));
        }
        finally
        {
            listener.Stop();
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }
        }
    }

    [Fact]
    public async Task RecordAsync_RejectsEncryptedPlaylist()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var serverTask = ServeAsync(listener, cancellation.Token,
            ("/media.m3u8", "application/vnd.apple.mpegurl",
                Utf8("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n#EXT-X-TARGETDURATION:6\n#EXTINF:6,\nseg1.ts\n#EXT-X-ENDLIST\n")));

        try
        {
            var result = await new HlsRecordingService().RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = true },
                string.Empty,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.False(result.Success);
            Assert.Contains("加密", result.ErrorMessage);
        }
        finally
        {
            listener.Stop();
        }
    }

    private const int PacketSize = 188;
    private const int PatPid = 0x0000;
    private const int PmtPid = 0x1000;
    private const int VideoPid = 0x0101;
    private const int AudioPid = 0x0102;
    private const int PrivatePid = 0x0103;
    private const int NullPid = 0x1FFF;

    private static async Task<(RecordingResult Result, byte[] Output)> RecordSegmentsAsync(
        byte[][] segments,
        bool discontinuityBeforeSecond = false,
        bool sequenceGap = false,
        int? refreshedDiscontinuitySequence = null,
        bool isLookback = false,
        Action<RecordingProgress>? onProgress = null,
        Serilog.ILogger? psiLogRoot = null)
    {
        if ((sequenceGap || refreshedDiscontinuitySequence.HasValue) && segments.Length != 2)
        {
            throw new ArgumentException("The sliding-playlist fixture requires exactly two segments.", nameof(segments));
        }
        if (sequenceGap && refreshedDiscontinuitySequence.HasValue)
        {
            throw new ArgumentException("Use separate fixtures for a media-sequence gap and a discontinuity-sequence change.");
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var responses = new List<(string Path, string ContentType, byte[] Body)>();
        const string playlistType = "application/vnd.apple.mpegurl";
        if (sequenceGap)
        {
            // A live reload skips sequence 43; EXTINF entries in one playlist are always contiguous.
            responses.Add(("/media.m3u8", playlistType, Utf8(
                "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:42\n#EXTINF:1,\nseg0.ts\n")));
            responses.Add(("/media.m3u8", playlistType, Utf8(
                "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:44\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n")));
        }
        else if (refreshedDiscontinuitySequence is { } discontinuitySequence)
        {
            // Both media sequence numbers are adjacent; the discontinuity tag itself
            // has slid out of the window and only the sequence change reveals it.
            responses.Add(("/media.m3u8", playlistType, Utf8(
                "#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:100\n" +
                "#EXT-X-DISCONTINUITY-SEQUENCE:5\n#EXTINF:1,\nseg0.ts\n")));
            responses.Add(("/media.m3u8", playlistType, Utf8(
                $"#EXTM3U\n#EXT-X-TARGETDURATION:1\n#EXT-X-MEDIA-SEQUENCE:101\n" +
                $"#EXT-X-DISCONTINUITY-SEQUENCE:{discontinuitySequence}\n#EXTINF:1,\nseg1.ts\n#EXT-X-ENDLIST\n")));
        }
        else
        {
            var playlist = new StringBuilder(
                "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:42\n");
            for (var index = 0; index < segments.Length; index++)
            {
                if (index == 1 && discontinuityBeforeSecond)
                {
                    playlist.Append("#EXT-X-DISCONTINUITY\n");
                }
                playlist.Append($"#EXTINF:6,\nseg{index}.ts\n");
            }
            playlist.Append("#EXT-X-ENDLIST\n");
            responses.Add(("/media.m3u8", playlistType, Utf8(playlist.ToString())));
        }

        for (var index = 0; index < segments.Length; index++)
        {
            responses.Add(($"/seg{index}.ts", "video/mp2t", segments[index]));
        }
        var serverTask = ServeAsync(listener, cancellation.Token, responses.ToArray());

        try
        {
            using var output = new MemoryStream();
            var recorder = psiLogRoot is null
                ? new HlsRecordingService()
                : new HlsRecordingService(configurationService: null, psiLogRoot);
            var result = await recorder.RecordAsync(
                new RecordingTask { Url = $"http://127.0.0.1:{port}/media.m3u8", IsLive = !isLookback, IsLookback = isLookback },
                string.Empty,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: onProgress ?? (_ => { }),
                cancellationToken: cancellation.Token,
                output: output);
            await serverTask;
            return (result, output.ToArray());
        }
        finally
        {
            listener.Stop();
        }
    }

    private static void AssertRecordedBytes(RecordingResult result, byte[] output, params byte[][] segments)
    {
        Assert.True(result.Success, result.ErrorMessage);
        var expected = segments.SelectMany(segment => segment).ToArray();
        Assert.Equal(expected.Length, output.Length);
        Assert.Equal(expected.Length, result.BytesWritten);
        Assert.Equal(expected, output);
    }

    private static TsCheckResult AnalyzeOutput(byte[] output)
    {
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("hls-test.ts");
        analyzer.AppendOutput(output);
        return analyzer.CompleteSession();
    }

    private static void AssertConfirmedFixtureBoundary(
        byte[] previous, byte[] current, int resumePacketIndex, bool requirePatOriginalSample = true)
    {
        foreach (var (pid, prefixIndex, resumeIndex) in new[]
                 { (PatPid, 0, resumePacketIndex), (PmtPid, 1, resumePacketIndex + 1) })
        {
            var previousLastIndex = FindLastPacket(previous, pid);
            var candidate = current.AsSpan(prefixIndex * PacketSize, PacketSize).ToArray();
            if (pid != PatPid || requirePatOriginalSample)
            {
                Assert.True(Enumerable.Range(0, previous.Length / PacketSize).Any(index =>
                    previous.AsSpan(index * PacketSize, PacketSize).SequenceEqual(candidate)),
                    $"The stale PID 0x{pid:X4} packet must actually occur in the preceding segment.");
            }
            Assert.NotEqual(PacketCounter(previous, previousLastIndex), PacketCounter(current, prefixIndex));
            candidate[3] = (byte)((candidate[3] & 0xF0) | PacketCounter(previous, previousLastIndex));
            Assert.Equal(previous.AsSpan(previousLastIndex * PacketSize, PacketSize).ToArray(), candidate);
            Assert.Equal((PacketCounter(previous, previousLastIndex) + 1) & 0x0F,
                PacketCounter(current, resumeIndex));
        }

        foreach (var pid in new[] { VideoPid, AudioPid, PrivatePid })
        {
            var previousLast = FindLastPacket(previous, pid);
            var currentFirst = FindPacket(current, pid);
            Assert.Equal((PacketCounter(previous, previousLast) + 1) & 0x0F,
                PacketCounter(current, currentFirst));
        }
    }

    private sealed class PsiLogSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record PsiSegment(byte[] Bytes, byte[] RepairedBytes, int LastPatCc);

    private sealed class PsiStreamFixture
    {
        private const int SegmentPacketCount = 2500;
        private byte[]? _stalePat;
        private byte[]? _stalePmt;
        private int _patCc = 2;
        private int _pmtCc = 8;
        private int _videoCc = -1;
        private int _audioCc = -1;
        private int _privateCc = -1;
        private long _payloadOrdinal;

        public PsiStreamFixture(bool ac3Registration = true)
        {
            PatSection = BuildPatSection(PmtPid);
            PmtSection = BuildFixturePmtSection(ac3Registration);
        }

        public byte[] PatSection { get; }
        public byte[] PmtSection { get; }

        public PsiSegment NextSegment(
            bool stalePrefix,
            int resumePacketIndex = 1200,
            bool includeAudio = true,
            bool includePrivateEs = true,
            int audioStartPacket = 0)
        {
            if (resumePacketIndex < 2 || resumePacketIndex + 201 >= SegmentPacketCount)
            {
                throw new ArgumentOutOfRangeException(nameof(resumePacketIndex));
            }

            var previousPatCc = _patCc;
            var previousPmtCc = _pmtCc;
            // A stale prefix is copied byte-for-byte from an earlier actual table packet in
            // the immediately preceding segment, not synthesized from its final CC.
            var prefixPat = stalePrefix
                ? (_stalePat ?? throw new InvalidOperationException("No previous PAT sample."))
                : CreatePsiPacket(PatPid, NextCounter(ref _patCc), PatSection);
            var prefixPmt = stalePrefix
                ? (_stalePmt ?? throw new InvalidOperationException("No previous PMT sample."))
                : CreatePsiPacket(PmtPid, NextCounter(ref _pmtCc), PmtSection);
            var mainPat = CreatePsiPacket(PatPid, NextCounter(ref _patCc), PatSection);
            var mainPmt = CreatePsiPacket(PmtPid, NextCounter(ref _pmtCc), PmtSection);
            var lastPat = CreatePsiPacket(PatPid, NextCounter(ref _patCc), PatSection);
            var lastPmt = CreatePsiPacket(PmtPid, NextCounter(ref _pmtCc), PmtSection);
            _stalePat = mainPat;
            _stalePmt = mainPmt;

            var bytes = new byte[SegmentPacketCount * PacketSize];
            for (var index = 0; index < SegmentPacketCount; index++)
            {
                byte[] packet;
                if (index == 0) packet = prefixPat;
                else if (index == 1) packet = prefixPmt;
                else if (index == resumePacketIndex) packet = mainPat;
                else if (index == resumePacketIndex + 1) packet = mainPmt;
                else if (index == resumePacketIndex + 200) packet = lastPat;
                else if (index == resumePacketIndex + 201) packet = lastPmt;
                else
                {
                    var marker = ++_payloadOrdinal;
                    packet = (index % 4) switch
                    {
                        0 => CreatePayloadPacket(VideoPid, NextCounter(ref _videoCc), marker),
                        1 when includeAudio && index >= audioStartPacket =>
                            CreatePayloadPacket(AudioPid, NextCounter(ref _audioCc), marker),
                        2 when includePrivateEs =>
                            CreatePayloadPacket(PrivatePid, NextCounter(ref _privateCc), marker),
                        _ => CreatePayloadPacket(NullPid, 0, marker),
                    };
                }
                ReplacePacket(bytes, index, packet);
            }

            var repaired = bytes.ToArray();
            if (stalePrefix)
            {
                SetPacketCounter(repaired, 0, previousPatCc);
                SetPacketCounter(repaired, 1, previousPmtCc);
            }
            return new PsiSegment(bytes, repaired, _patCc);
        }

        private static int NextCounter(ref int counter) => counter = (counter + 1) & 0x0F;
    }

    private static int FindPacket(byte[] segment, int pid, int startPacket = 0)
    {
        for (var index = startPacket; index < segment.Length / PacketSize; index++)
        {
            var offset = index * PacketSize;
            if (((segment[offset + 1] & 0x1F) << 8 | segment[offset + 2]) == pid)
            {
                return index;
            }
        }
        throw new InvalidOperationException($"PID 0x{pid:X4} not found after packet {startPacket}.");
    }

    private static int FindLastPacket(byte[] segment, int pid)
    {
        for (var index = segment.Length / PacketSize - 1; index >= 0; index--)
        {
            var offset = index * PacketSize;
            if (((segment[offset + 1] & 0x1F) << 8 | segment[offset + 2]) == pid)
            {
                return index;
            }
        }
        throw new InvalidOperationException($"PID 0x{pid:X4} not found.");
    }

    private static int PacketCounter(byte[] segment, int packetIndex) =>
        segment[packetIndex * PacketSize + 3] & 0x0F;

    private static void SetPacketCounter(byte[] segment, int packetIndex, int counter)
    {
        var offset = packetIndex * PacketSize + 3;
        segment[offset] = (byte)((segment[offset] & 0xF0) | (counter & 0x0F));
    }

    private static void ShiftFirstPayloadCounter(byte[] segment, int pid, int delta)
    {
        var index = FindPacket(segment, pid);
        SetPacketCounter(segment, index, PacketCounter(segment, index) + delta);
    }

    private static void ReplacePacket(byte[] segment, int packetIndex, byte[] packet) =>
        packet.CopyTo(segment.AsSpan(packetIndex * PacketSize, PacketSize));

    private static void ReplacePidWithNullPackets(byte[] segment, int pid)
    {
        for (var index = 0; index < segment.Length / PacketSize; index++)
        {
            var offset = index * PacketSize;
            if (((segment[offset + 1] & 0x1F) << 8 | segment[offset + 2]) == pid)
            {
                ReplacePacket(segment, index, CreatePayloadPacket(NullPid, 0, index));
            }
        }
    }

    [Fact]
    public async Task RecordAsync_ReportsPcrBasedVideoAndAudioBitrates()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(PatPid, 0, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, 0, BuildPmtSection(
                VideoPid, (0x1B, VideoPid), (0x0F, AudioPid)))
        };
        var videoCc = 0;
        var audioCc = 0;
        const int intervals = 50;
        for (var index = 0; index < intervals; index++)
        {
            packets.Add(CreatePcrPacket(VideoPid, videoCc++ & 0x0F, index * 3600L));
            for (var filler = 0; filler < 7; filler++)
            {
                packets.Add(CreatePayloadPacket(VideoPid, videoCc++ & 0x0F));
            }
            packets.Add(CreatePayloadPacket(AudioPid, audioCc++ & 0x0F));
            packets.Add(CreatePayloadPacket(NullPid, 0));
        }
        var segment = packets.SelectMany(packet => packet).ToArray();

        var (result, _) = await RecordSegmentsAsync([segment]);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.NotNull(result.TsCheck);
        // 每 40ms 10 个 TS 包，PCR 区间对应 376 kbps；HLS 与普通直播使用同一 tscheck 码率逻辑。
        Assert.InRange(result.TsCheck!.BitrateKbps, 375.9, 376.1);
        Assert.NotNull(result.TsCheck.VideoBitrateKbps);
        Assert.InRange(result.TsCheck.VideoBitrateKbps!.Value, 299.5, 299.7);
        Assert.NotNull(result.TsCheck.AudioBitrateKbps);
        Assert.InRange(result.TsCheck.AudioBitrateKbps!.Value, 37.4, 37.5);
    }

    private static byte[] CreatePcrPacket(int pid, int continuityCounter, long pcrBase)
    {
        var packet = new byte[PacketSize];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) & 0x1F);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x30 | (continuityCounter & 0x0F));
        packet[4] = 7;
        packet[5] = 0x10;
        packet[6] = (byte)(pcrBase >> 25);
        packet[7] = (byte)(pcrBase >> 17);
        packet[8] = (byte)(pcrBase >> 9);
        packet[9] = (byte)(pcrBase >> 1);
        packet[10] = (byte)(((pcrBase & 1) << 7) | 0x7E);
        packet[11] = 0;
        return packet;
    }

    private static byte[] CreatePsiAvSegment(int patCc, int pmtCc, int videoCc, int audioCc)
    {
        var packets = new[]
        {
            CreatePsiPacket(PatPid, patCc, BuildPatSection(PmtPid)),
            CreatePsiPacket(PmtPid, pmtCc, BuildPmtSection(
                VideoPid, (0x1B, VideoPid), (0x81, AudioPid))),
            CreatePayloadPacket(VideoPid, videoCc),
            CreatePayloadPacket(AudioPid, audioCc),
        };
        return packets.SelectMany(packet => packet).ToArray();
    }

    private static byte[] CreatePsiPacket(int pid, int continuityCounter, byte[] section)
    {
        var packet = new byte[188];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)(0x40 | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (continuityCounter & 0x0F));
        packet[4] = 0;
        section.CopyTo(packet.AsSpan(5));
        return packet;
    }

    private static byte[] CreatePayloadPacket(int pid, int continuityCounter, long marker = 0)
    {
        var packet = new byte[PacketSize];
        Array.Fill(packet, (byte)0xFF);
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) & 0x1F);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (continuityCounter & 0x0F));
        BitConverter.TryWriteBytes(packet.AsSpan(4, sizeof(long)), marker);
        return packet;
    }

    private static byte[] BuildPatSection(int pmtPid, int transportStreamId = 1) => AppendCrc([
        0x00, 0xB0, 0x0D, (byte)(transportStreamId >> 8), (byte)transportStreamId, 0xC1, 0x00, 0x00,
        0x00, 0x01, (byte)(0xE0 | (pmtPid >> 8)), (byte)pmtPid,
    ]);

    private static byte[] BuildFixturePmtSection(bool ac3Registration)
    {
        // The audio PID is private PES (0x06), identified as AC-3 by registration
        // descriptor 05 04 41 43 2D 33. A second unclassified private ES makes
        // sure continuity checks cover every declared ES, not just known A/V types.
        byte[] audioDescriptors = ac3Registration ? [0x05, 0x04, 0x41, 0x43, 0x2D, 0x33] : [];
        var sectionLength = 9 + 5 + 5 + audioDescriptors.Length + 5 + 4;
        var section = new List<byte>
        {
            0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength,
            0x00, 0x01, 0xC1, 0x00, 0x00,
            (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
            0x1B, (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
            0x06, (byte)(0xE0 | (AudioPid >> 8)), (byte)(AudioPid & 0xFF),
            (byte)(0xF0 | (audioDescriptors.Length >> 8)), (byte)audioDescriptors.Length,
        };
        section.AddRange(audioDescriptors);
        section.AddRange([0x06, (byte)(0xE0 | (PrivatePid >> 8)), (byte)(PrivatePid & 0xFF), 0xF0, 0x00]);
        return AppendCrc(section.ToArray());
    }

    private static byte[] BuildPmtSection(
        int pcrPid,
        params (int StreamType, int Pid)[] streams)
    {
        var sectionLength = 9 + streams.Length * 5 + 4;
        var section = new List<byte>
        {
            0x02, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength,
            0x00, 0x01, 0xC1, 0x00, 0x00,
            (byte)(0xE0 | (pcrPid >> 8)), (byte)pcrPid, 0xF0, 0x00,
        };
        foreach (var stream in streams)
        {
            section.Add((byte)stream.StreamType);
            section.Add((byte)(0xE0 | (stream.Pid >> 8)));
            section.Add((byte)stream.Pid);
            section.Add(0xF0);
            section.Add(0x00);
        }

        return AppendCrc(section.ToArray());
    }

    private static byte[] AppendCrc(byte[] section)
    {
        uint crc = uint.MaxValue;
        foreach (var value in section)
        {
            crc ^= (uint)value << 24;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
            }
        }

        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private sealed class ObservingOutputStream(long threshold, TimeSpan firstWriteDelay = default) : MemoryStream
    {
        private readonly TaskCompletionSource<bool> _thresholdReached =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ThresholdReached => _thresholdReached.Task;

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Length == 0 && firstWriteDelay > TimeSpan.Zero)
            {
                await Task.Delay(firstWriteDelay, cancellationToken);
            }
            Write(buffer.Span);
            if (Length >= threshold)
            {
                _thresholdReached.TrySetResult(true);
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class PartiallyFailingOutputStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span[..Math.Min(PacketSize, buffer.Length)]);
            throw new IOException("Output stream failed after a partial write.");
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class CancellingOutputStream(CancellationTokenSource cancellation) : MemoryStream
    {
        private bool _cancelled;

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            if (!_cancelled)
            {
                _cancelled = true;
                cancellation.Cancel();
            }
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class RequestCounter
    {
        public int SegmentRequests;
    }

    private static async Task ServePartialPreambleAsync(
        TcpListener listener,
        byte[]? previousSegment,
        byte[] segment,
        int prefixLength,
        bool truncateBody,
        TaskCompletionSource<bool> prefixSent,
        TaskCompletionSource<bool> releaseBody,
        RequestCounter requests,
        CancellationToken cancellationToken)
    {
        var previousEntry = previousSegment is null ? string.Empty : "#EXTINF:6,\nprevious.ts\n";
        var playlist = Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:42\n" +
                            previousEntry + "#EXTINF:6,\npartial.ts\n#EXT-X-ENDLIST\n");
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                try
                {
                    await using var stream = client.GetStream();
                    var request = await ReadRequestHeadersAsync(stream, cancellationToken);
                    var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                    if (path == "/media.m3u8")
                    {
                        await WriteResponseHeadersAsync(stream, "application/vnd.apple.mpegurl", playlist.Length,
                            cancellationToken);
                        await stream.WriteAsync(playlist, cancellationToken);
                    }
                    else if (path == "/previous.ts" && previousSegment is not null)
                    {
                        await WriteResponseHeadersAsync(stream, "video/mp2t", previousSegment.Length, cancellationToken);
                        await stream.WriteAsync(previousSegment, cancellationToken);
                    }
                    else
                    {
                        Assert.Equal("/partial.ts", path);
                        Interlocked.Increment(ref requests.SegmentRequests);
                        // Advertise the complete segment, then deliberately hold back its remainder.
                        await WriteResponseHeadersAsync(stream, "video/mp2t", segment.Length, cancellationToken);
                        await stream.WriteAsync(segment.AsMemory(0, prefixLength), cancellationToken);
                        prefixSent.TrySetResult(true);
                        await releaseBody.Task.WaitAsync(cancellationToken);
                        if (!truncateBody)
                        {
                            await stream.WriteAsync(segment.AsMemory(prefixLength), cancellationToken);
                        }
                        // In the truncated case, closing below with an unsatisfied Content-Length
                        // makes the client's next HTTP body read fail rather than return a clean EOF.
                    }
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Cancellation or an injected output failure can close the client early.
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Some platforms surface that close as a socket exception.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task ServeStalledSegmentAsync(
        TcpListener listener,
        byte[] first,
        byte[] second,
        int prefixLength,
        TaskCompletionSource<bool> prefixSent,
        TaskCompletionSource<bool> releaseBody,
        CancellationToken cancellationToken)
    {
        try
        {
            var playlist = Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:42\n" +
                                "#EXTINF:6,\nseg0.ts\n#EXTINF:6,\nseg1.ts\n#EXT-X-ENDLIST\n");
            for (var index = 0; index < 3; index++)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                await using var stream = client.GetStream();
                var request = await ReadRequestHeadersAsync(stream, cancellationToken);
                var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                Assert.Equal(index switch { 0 => "/media.m3u8", 1 => "/seg0.ts", _ => "/seg1.ts" }, path);
                var body = index switch { 0 => playlist, 1 => first, _ => second };
                var type = index == 0 ? "application/vnd.apple.mpegurl" : "video/mp2t";
                await WriteResponseHeadersAsync(stream, type, body.Length, cancellationToken);
                if (index != 2)
                {
                    await stream.WriteAsync(body, cancellationToken);
                    continue;
                }

                await stream.WriteAsync(body.AsMemory(0, prefixLength), cancellationToken);
                prefixSent.TrySetResult(true);
                await releaseBody.Task.WaitAsync(cancellationToken);
                await stream.WriteAsync(body.AsMemory(prefixLength), cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task ServeUntilStoppedAsync(
        TcpListener listener, byte[] segment, RequestCounter requests, CancellationToken cancellationToken)
    {
        var playlist = Utf8("#EXTM3U\n#EXT-X-TARGETDURATION:6\n#EXT-X-MEDIA-SEQUENCE:42\n" +
                            "#EXTINF:6,\nseg.ts\n#EXT-X-ENDLIST\n");
        try
        {
            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cancellationToken);
                try
                {
                    await using var stream = client.GetStream();
                    var request = await ReadRequestHeadersAsync(stream, cancellationToken);
                    var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
                    var isSegment = path == "/seg.ts";
                    Assert.True(isSegment || path == "/media.m3u8", $"Unexpected request: {path}");
                    if (isSegment)
                    {
                        Interlocked.Increment(ref requests.SegmentRequests);
                    }
                    var body = isSegment ? segment : playlist;
                    var type = isSegment ? "video/mp2t" : "application/vnd.apple.mpegurl";
                    await WriteResponseHeadersAsync(stream, type, body.Length, cancellationToken);
                    await stream.WriteAsync(body, cancellationToken);
                }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    // The client can close a segment early after the injected output failure.
                }
                catch (SocketException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Some platforms surface the same early close as a socket exception.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) when (cancellationToken.IsCancellationRequested) { }
        catch (SocketException) when (cancellationToken.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested) { }
    }

    private static async Task WriteResponseHeadersAsync(
        Stream stream, string contentType, int bodyLength, CancellationToken cancellationToken)
    {
        var headers = $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\n" +
                      $"Content-Length: {bodyLength}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken);
    }

    private static async Task ServeAsync(
        TcpListener listener,
        CancellationToken cancellationToken,
        params (string Path, string ContentType, byte[] Body)[] responses)
    {
        var map = responses.GroupBy(item => item.Path, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => new Queue<(string Path, string ContentType, byte[] Body)>(group),
                StringComparer.Ordinal);

        for (var i = 0; i < responses.Length; i++)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();
            var request = await ReadRequestHeadersAsync(stream, cancellationToken);
            var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            var response = map[path].Dequeue();
            var headers =
                $"HTTP/1.1 200 OK\r\nContent-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), cancellationToken);
            await stream.WriteAsync(response.Body, cancellationToken);
        }
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);

    private static async Task<string> ReadRequestHeadersAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        var received = new StringBuilder();

        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return received.ToString();
    }

    private static byte[] CreateTsPayload(int packetCount, byte fill)
    {
        var payload = new byte[188 * packetCount];
        for (var offset = 0; offset < payload.Length; offset += 188)
        {
            payload[offset] = 0x47;
            payload[offset + 1] = fill;
            payload[offset + 2] = 0xFF;
            payload[offset + 3] = 0x10;
        }

        return payload;
    }
}
