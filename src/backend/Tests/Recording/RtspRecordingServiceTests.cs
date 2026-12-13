using System.Net;
using System.Net.Sockets;
using System.Text;
using RtspRecServer.Server.Recording;
using RtspRecServer.Shared;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Recording;

public class RtspRecordingServiceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RecordAsync_KeepsMediaCoalescedWithPlayResponse(bool extraResponse, bool live)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new MemoryStream();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test", IsLive = live },
            string.Empty, null, "MP2T/TCP", _ => { }, deadline.Token, output);

        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var stream = client.GetStream();
        using var requests = new StreamReader(stream, leaveOpen: true);
        var payload = TsPacketBuilder.Concatenate(TsPacketBuilder.WithoutPcr(), TsPacketBuilder.WithoutPcr());
        foreach (var method in new[] { "DESCRIBE", "SETUP", "PLAY" })
        {
            var line = await requests.ReadLineAsync(deadline.Token);
            Assert.StartsWith(method + " ", line);
            do
            {
                line = await requests.ReadLineAsync(deadline.Token);
                Assert.NotNull(line);
                if (method == "PLAY" && live)
                {
                    Assert.False(line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase));
                }
            } while (line.Length > 0);

            if (method != "PLAY")
            {
                await stream.WriteAsync("RTSP/1.0 200 OK\r\n\r\n"u8.ToArray(), deadline.Token);
                continue;
            }

            var response = "RTSP/1.0 200 OK\r\n\r\n";
            if (extraResponse)
            {
                response += "RTSP/1.0 200 OK\r\ncontent-length: 3\r\n\r\n流";
            }

            byte[] mediaHeader = [0x24, 0, (byte)(payload.Length >> 8), (byte)payload.Length];
            await stream.WriteAsync((byte[])[.. Encoding.UTF8.GetBytes(response), .. mediaHeader, .. payload], deadline.Token);
        }
        client.Client.Shutdown(SocketShutdown.Send);

        var result = await recording.WaitAsync(deadline.Token);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(payload, output.ToArray());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task RecordAsync_ExemptsStartupContinuityGapsOnlyForLiveRtsp(bool live, bool useRtp)
    {
        var result = await RecordMediaPayloadAsync(TsPacketBuilder.Concatenate(CreateStartupGapPackets()), live, useRtp);

        var check = Assert.IsType<TsCheckSummary>(result.TsCheck);
        Assert.Equal(live ? "pass" : "error", check.Verdict);
        Assert.Equal(live ? 1 : 0, check.StartupContinuityGaps);
        Assert.Equal(live ? 1 : 0, check.StartupAnomalies);
        Assert.Equal(live ? 0 : 1, check.ContinuityErrors);
        Assert.Equal(live ? 0 : 1, check.ErrorCount);
    }

    [Fact]
    public async Task RecordAsync_LiveRtspWithNoValidTsReportsSyncError()
    {
        var result = await RecordMediaPayloadAsync(new byte[4 * TsPacketBuilder.PacketSize]);

        var check = Assert.IsType<TsCheckSummary>(result.TsCheck);
        Assert.Equal(0, check.PacketCount);
        Assert.Equal("error", check.Verdict);
        Assert.Equal(0, check.StartupAnomalies);
        Assert.Contains(check.AnomalyEvents, line => line.Contains("TS 同步丢失"));
    }

    [Theory]
    [InlineData(0, 0x0000)]
    [InlineData(1, WarmupPmtPid)]
    public async Task RecordAsync_LiveRtspWithMissingProgramTableReportsError(int missingPacket, int tablePid)
    {
        var packets = CreateStartupGapPackets().Where((_, index) => index != missingPacket).ToArray();
        var result = await RecordMediaPayloadAsync(TsPacketBuilder.Concatenate(packets));

        var check = Assert.IsType<TsCheckSummary>(result.TsCheck);
        Assert.Equal("error", check.Verdict);
        Assert.Equal(1, check.ErrorCount);
        Assert.Equal(1, check.StartupContinuityGaps);
        Assert.Equal(1, check.StartupAnomalies);
        Assert.Equal(0, check.ContinuityErrors);
        Assert.Contains(check.AnomalyEvents, line => line.Contains("缺少节目表") && line.Contains($"PID 0x{tablePid:X4}"));
    }

    [Fact]
    public async Task RecordAsync_LiveRtspKeepsNonGapAnomaliesDuringStartup()
    {
        var conflictingDuplicate = CreatePayloadPacket(WarmupDataPid, 2);
        conflictingDuplicate[4] ^= 1;
        var tei = CreatePayloadPacket(WarmupDataPid, 3);
        tei[1] |= 0x80;
        var invalidHeader = CreatePayloadPacket(WarmupDataPid, 4);
        invalidHeader[3] = 0;
        var corruptPat = CreateWarmupPatPacket();
        corruptPat[3] |= 1;
        corruptPat[20] ^= 1; // Last byte of the PAT CRC.
        var payload = TsPacketBuilder.Concatenate(
            [.. CreateStartupGapPackets(), conflictingDuplicate, tei, invalidHeader, corruptPat, new byte[13]]);
        var result = await RecordMediaPayloadAsync(payload);

        var check = Assert.IsType<TsCheckSummary>(result.TsCheck);
        Assert.Equal("error", check.Verdict);
        Assert.Equal(4, check.ErrorCount);
        Assert.Equal(1, check.WarningCount);
        Assert.Equal(1, check.StartupContinuityGaps);
        Assert.Equal(1, check.StartupAnomalies);
        foreach (var label in new[] { "冲突重复包", "传输错误", "TS 包头异常", "节目表 CRC 错误", "尾部残留字节" })
        {
            Assert.Contains(check.AnomalyEvents, line => line.Contains(label));
        }
    }

    [Fact]
    public async Task RecordAsync_LiveRtspUsesPacketPcrAndDoesNotReopenWarmupAfterReset()
    {
        const long ticksPerSecond = 27_000_000;
        const long interval = ticksPerSecond / 4;
        var packets = new List<byte[]> { CreateWarmupPatPacket(), CreateWarmupPmtPacket(), CreatePayloadPacket(WarmupDataPid, 0) };
        void AddPcr(long ticks, bool reset = false)
        {
            var packet = WithPid(TsPacketBuilder.WithPcr(ticks), WarmupPcrPid);
            if (reset) packet[5] |= 0x80;
            packets.Add(packet);
        }

        for (var step = 0; step <= 12; step++)
        {
            AddPcr(100 * ticksPerSecond + step * interval);
        }
        AddPcr(2 * ticksPerSecond, reset: true);
        for (var step = 1; step <= 8; step++)
        {
            AddPcr(2 * ticksPerSecond + step * interval);
            if (step == 7)
                packets.Add(CreatePayloadPacket(WarmupDataPid, 2)); // At 4.75 s (accumulated).
        }
        packets.Add(CreatePayloadPacket(WarmupDataPid, 4)); // At exactly 5 s.
        AddPcr(0, reset: true);
        packets.Add(CreatePayloadPacket(WarmupDataPid, 6));

        // All samples share one interleaved frame: using its final PCR for every gap is incorrect.
        var result = await RecordMediaPayloadAsync(TsPacketBuilder.Concatenate(packets.ToArray()));

        Assert.Equal(5d, result.PcrElapsedSeconds);
        var check = Assert.IsType<TsCheckSummary>(result.TsCheck);
        Assert.Equal("error", check.Verdict);
        Assert.Equal(1, check.StartupContinuityGaps);
        Assert.Equal(1, check.StartupAnomalies);
        Assert.Equal(2, check.ContinuityErrors);
        Assert.Equal(2, check.ErrorCount);
        Assert.Equal(0, check.WarningCount);
    }

    [Fact]
    public async Task RecordAsync_CancelsWhileWaitingForDescribeResponse()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);

        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" },
            string.Empty, null, "MP2T/TCP", _ => { }, stop.Token, Stream.Null);

        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        var bytes = await client.GetStream().ReadAsync(new byte[256], deadline.Token);
        Assert.True(bytes > 0);
        stop.Cancel();

        var result = await recording.WaitAsync(deadline.Token);
        Assert.False(result.Success);
        Assert.Equal(0, result.BytesWritten);
    }

    [Fact]
    public async Task RecordAsync_CancelsDuringMediaRead()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var mediaReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var payload = TsPacketBuilder.Concatenate(TsPacketBuilder.WithoutPcr(), TsPacketBuilder.WithoutPcr());
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" },
            string.Empty, null, "MP2T/TCP", _ => mediaReceived.TrySetResult(), stop.Token, Stream.Null);

        using var client = await listener.AcceptTcpClientAsync(deadline.Token);
        await using var stream = client.GetStream();
        using var requests = new StreamReader(stream, leaveOpen: true);
        foreach (var method in new[] { "DESCRIBE", "SETUP", "PLAY" })
        {
            var line = await requests.ReadLineAsync(deadline.Token);
            Assert.StartsWith(method + " ", line);
            do
            {
                line = await requests.ReadLineAsync(deadline.Token);
                Assert.NotNull(line);
            } while (line.Length > 0);

            await stream.WriteAsync("RTSP/1.0 200 OK\r\n\r\n"u8.ToArray(), deadline.Token);
        }

        byte[] mediaHeader = [0x24, 0, (byte)(payload.Length >> 8), (byte)payload.Length];
        while (!mediaReceived.Task.IsCompleted)
        {
            await stream.WriteAsync((byte[])[.. mediaHeader, .. payload], deadline.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(100), deadline.Token);
        }

        stop.Cancel();
        var result = await recording.WaitAsync(deadline.Token);

        Assert.False(result.Success);
        Assert.Null(result.ErrorMessage);
        Assert.True(result.BytesWritten > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_WithoutTargetTracksPcrInNonTenthMediaPayloads(bool useRtp)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var output = new MemoryStream();
        RecordingProgress? finalProgress = null;
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null,
            useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", progress => finalProgress = progress, deadline.Token, output);
        var first = TsPacketBuilder.WithPcr(0);
        var second = TsPacketBuilder.WithoutPcr();
        var third = TsPacketBuilder.Concatenate(TsPacketBuilder.WithPcr(27_000_000), TsPacketBuilder.WithPcr(54_000_000));
        var expected = TsPacketBuilder.Concatenate(first, second, third);

        using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
        var stream = client.GetStream();
        await SendMediaAsync(stream, first, useRtp, deadline.Token);
        await SendMediaAsync(stream, second, useRtp, deadline.Token);
        await SendMediaAsync(stream, third, useRtp, deadline.Token);
        client.Client.Shutdown(SocketShutdown.Send);

        var result = await recording.WaitAsync(deadline.Token);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(expected, output.ToArray());
        Assert.Equal(expected.Length, result.BytesWritten);
        Assert.Equal(2d, result.PcrElapsedSeconds);
        Assert.NotNull(finalProgress);
        Assert.Equal(2d, finalProgress.PcrElapsedSeconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_PreservesPcrAcrossPayloadDiscontinuityAndInvalidPackets(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        const int trackedPid = 0x101;
        const int otherPid = 0x201;
        var corruptInitial = WithPid(TsPacketBuilder.WithPcr(0), otherPid);
        corruptInitial[1] |= 0x80;
        var otherPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), otherPid);
        var corruptPcr = WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), trackedPid);
        corruptPcr[1] |= 0x80;
        var otherMarker = WithPid(TsPacketBuilder.WithoutPcr(), otherPid);
        otherMarker[5] = 0x80;
        var corruptMarker = WithPid(TsPacketBuilder.WithoutPcr(), trackedPid);
        corruptMarker[1] |= 0x80;
        corruptMarker[5] = 0x80;
        var marker = WithPid(TsPacketBuilder.WithoutPcr(), trackedPid);
        marker[5] = 0x80;
        var payloads = new[]
        {
            corruptInitial,
            WithPid(TsPacketBuilder.WithPcr(100 * ticksPerSecond), trackedPid),
            WithPid(TsPacketBuilder.WithPcr(105 * ticksPerSecond), trackedPid),
            otherPcr, corruptPcr, otherMarker, corruptMarker,
            WithPid(TsPacketBuilder.WithPcr(106 * ticksPerSecond), trackedPid),
            marker, otherPcr, corruptPcr, WithPid(TsPacketBuilder.WithoutPcr(), trackedPid),
            WithPid(TsPacketBuilder.WithPcr(1000 * ticksPerSecond), trackedPid),
            WithPid(TsPacketBuilder.WithPcr(1001 * ticksPerSecond), trackedPid),
            WithPid(TsPacketBuilder.WithPcr(1002 * ticksPerSecond), trackedPid),
            WithPid(TsPacketBuilder.WithPcr(1003 * ticksPerSecond), trackedPid) // Must not be recorded.
        };
        var expected = TsPacketBuilder.Concatenate(payloads[..^1]);
        var checkpointLengths = new[] { 3, 8, 13, 14, 15 }
            .Select(count => count * TsPacketBuilder.PacketSize).ToArray();
        var checkpoints = checkpointLengths.Select(_ => NewProgressSignal()).ToArray();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, TimeSpan.FromSeconds(8),
            useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", progress =>
            {
                for (var i = 0; i < checkpoints.Length; i++)
                {
                    if (progress.BytesWritten >= checkpointLengths[i]) checkpoints[i].TrySetResult(progress);
                }
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[0], payloads[1]);
            var beforeInvalid = await SendWithProgressWhileRecordingAsync(
                stream, payloads[2], useRtp, checkpoints[0].Task, recording, deadline.Token);
            Assert.Equal(checkpointLengths[0], beforeInvalid.BytesWritten);
            Assert.Equal(5d, beforeInvalid.PcrElapsedSeconds);

            // Neither PCR nor discontinuity on another PID or a TEI packet may affect the clock.
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[3], payloads[4], payloads[5], payloads[6]);
            var afterInvalid = await SendWithProgressWhileRecordingAsync(
                stream, payloads[7], useRtp, checkpoints[1].Task, recording, deadline.Token);
            Assert.Equal(checkpointLengths[1], afterInvalid.BytesWritten);
            Assert.Equal(6d, afterInvalid.PcrElapsedSeconds);

            // The same-PID marker has no PCR; it must survive several subsequent payloads.
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[8], payloads[9], payloads[10], payloads[11]);
            var afterReset = await SendWithProgressWhileRecordingAsync(
                stream, payloads[12], useRtp, checkpoints[2].Task, recording, deadline.Token, waitForPeriodicProgress: true);
            Assert.Equal(checkpointLengths[2], afterReset.BytesWritten);
            Assert.Equal(6d, afterReset.PcrElapsedSeconds);

            var afterAdvance = await SendWithProgressWhileRecordingAsync(
                stream, payloads[13], useRtp, checkpoints[3].Task, recording, deadline.Token);
            Assert.Equal(checkpointLengths[3], afterAdvance.BytesWritten);
            Assert.Equal(7d, afterAdvance.PcrElapsedSeconds);

            // Coalesce two distinct interleaved frames so the second proves the target stopped recording.
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[14], payloads[15]);
            client.Client.Shutdown(SocketShutdown.Send);
            var result = await recording.WaitAsync(deadline.Token);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(8d, result.PcrElapsedSeconds);
            Assert.True(checkpoints[4].Task.IsCompletedSuccessfully);
            var finalProgress = await checkpoints[4].Task;
            Assert.Equal(expected.Length, finalProgress.BytesWritten);
            Assert.Equal(8d, finalProgress.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_ReportsAndStopsOnAccumulatedPcrBeyondWrap(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        const long wrap = (1L << 33) * 300L;
        var payloads = new[]
        {
            TsPacketBuilder.WithPcr(0),
            TsPacketBuilder.WithPcr(wrap / 3),
            TsPacketBuilder.WithPcr(2 * wrap / 3),
            TsPacketBuilder.WithPcr(wrap - 300),
            TsPacketBuilder.WithPcr(300),
            TsPacketBuilder.WithPcr(ticksPerSecond),
            TsPacketBuilder.WithPcr(2 * ticksPerSecond) // Must not be recorded.
        };
        var expected = TsPacketBuilder.Concatenate(payloads[..^1]);
        var beforeTarget = NewProgressSignal();
        var finalProgress = NewProgressSignal();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, TimeSpan.FromSeconds(95_444),
            useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= 5 * TsPacketBuilder.PacketSize) beforeTarget.TrySetResult(progress);
                if (progress.BytesWritten >= expected.Length) finalProgress.TrySetResult(progress);
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[..4]);
            var progress = await SendWithProgressWhileRecordingAsync(
                stream, payloads[4], useRtp, beforeTarget.Task, recording, deadline.Token);
            Assert.Equal(5 * TsPacketBuilder.PacketSize, progress.BytesWritten);
            Assert.Equal((wrap + 300) / (double)ticksPerSecond, progress.PcrElapsedSeconds);

            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[5], payloads[6]);
            // End the stream too: an implementation using only first/last PCR must fail the
            // output and elapsed assertions rather than waiting indefinitely for its target.
            client.Client.Shutdown(SocketShutdown.Send);
            var result = await recording.WaitAsync(deadline.Token);
            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal((wrap + ticksPerSecond) / (double)ticksPerSecond, result.PcrElapsedSeconds);
            Assert.True(finalProgress.Task.IsCompletedSuccessfully);
            var final = await finalProgress.Task;
            Assert.Equal(expected.Length, final.BytesWritten);
            Assert.Equal((wrap + ticksPerSecond) / (double)ticksPerSecond, final.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAsync_RedirectPreservesAccumulatedPcrOnMediaFailure(bool useRtp)
    {
        const long ticksPerSecond = 27_000_000L;
        var marker = TsPacketBuilder.WithoutPcr();
        marker[5] = 0x80;
        var payloads = new[]
        {
            TsPacketBuilder.WithPcr(100 * ticksPerSecond),
            TsPacketBuilder.WithPcr(105 * ticksPerSecond),
            marker,
            TsPacketBuilder.WithPcr(1000 * ticksPerSecond),
            TsPacketBuilder.WithPcr(1001 * ticksPerSecond)
        };
        var expected = TsPacketBuilder.Concatenate(payloads);
        var received = NewProgressSignal();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/before" }, string.Empty, null,
            useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= expected.Length) received.TrySetResult(progress);
            }, stop.Token, output);

        try
        {
            using (var redirectClient = await listener.AcceptTcpClientAsync(deadline.Token))
            {
                var redirectStream = redirectClient.GetStream();
                using var requests = new StreamReader(redirectStream, leaveOpen: true);
                var line = await requests.ReadLineAsync(deadline.Token);
                Assert.StartsWith($"DESCRIBE rtsp://127.0.0.1:{port}/before ", line);
                do
                {
                    line = await requests.ReadLineAsync(deadline.Token);
                    Assert.NotNull(line);
                } while (line.Length > 0);
                var redirect = $"RTSP/1.0 302 Found\r\nLocation: rtsp://127.0.0.1:{port}/after\r\n\r\n";
                await redirectStream.WriteAsync(Encoding.UTF8.GetBytes(redirect), deadline.Token);
            }

            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendMediaBatchAsync(stream, useRtp, deadline.Token, payloads[..4]);
            var progress = await SendWithProgressWhileRecordingAsync(
                stream, payloads[4], useRtp, received.Task, recording, deadline.Token);
            Assert.Equal(expected.Length, progress.BytesWritten);
            Assert.Equal(6d, progress.PcrElapsedSeconds);

            // The redirected recorder fails after media; the outer failure result must retain its clock.
            await stream.WriteAsync("RTSP/1.0 200 OK\r\nContent-Length: 1048577\r\n\r\n"u8.ToArray(), deadline.Token);
            var result = await recording.WaitAsync(deadline.Token);
            Assert.False(result.Success);
            Assert.Contains("RTSP 响应体长度无效", result.ErrorMessage);
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(6d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RecordAsync_CancellationPreservesTailAndPcr(bool useRtp, bool useFile)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var path = Path.Combine(Path.GetTempPath(), $"rtsp-tail-{Guid.NewGuid():N}.ts");
        var first = TsPacketBuilder.WithPcr(0);
        var second = TsPacketBuilder.Concatenate(TsPacketBuilder.WithoutPcr(), TsPacketBuilder.WithPcr(27_000_000));
        var expected = TsPacketBuilder.Concatenate(first, second);
        var firstProgress = NewProgressSignal();
        var secondProgress = NewProgressSignal();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, path, null,
            useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= first.Length) firstProgress.TrySetResult(progress);
                if (progress.BytesWritten >= expected.Length) secondProgress.TrySetResult(progress);
            }, stop.Token, useFile ? null : output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendWithProgressAsync(stream, first, useRtp, firstProgress.Task, deadline.Token);
            var progress = await SendWithProgressAsync(stream, second, useRtp, secondProgress.Task, deadline.Token);
            // Leave the recorder blocked inside a partial interleaved header when cancellation arrives.
            await stream.WriteAsync(new byte[] { 0x24, 0 }, deadline.Token);
            await Task.Delay(100, deadline.Token);
            stop.Cancel();

            var result = await recording.WaitAsync(deadline.Token);
            var actual = useFile ? await File.ReadAllBytesAsync(path, deadline.Token) : output.ToArray();
            Assert.False(result.Success);
            Assert.Null(result.ErrorMessage);
            Assert.Equal(expected, actual);
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(1d, progress.PcrElapsedSeconds);
            Assert.Equal(1d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task RecordAsync_ConnectionResetPreservesReceivedBatch()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var payload = TsPacketBuilder.Concatenate(TsPacketBuilder.WithPcr(0), TsPacketBuilder.WithPcr(27_000_000));
        var received = NewProgressSignal();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null, "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= payload.Length) received.TrySetResult(progress);
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var progress = await SendWithProgressAsync(client.GetStream(), payload, false, received.Task, deadline.Token);
            Assert.Equal(1d, progress.PcrElapsedSeconds);

            // Abortive close produces a TCP RST, not a graceful end-of-stream.
            client.Client.LingerState = new LingerOption(true, 0);
            client.Client.Close(0);
            var result = await recording.WaitAsync(deadline.Token);

            Assert.False(result.Success);
            Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
            Assert.True(result.RetryableSourceFailure);
            Assert.Equal(payload, output.ToArray());
            Assert.Equal(payload.Length, result.BytesWritten);
            Assert.Equal(1d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RecordAsync_InvalidResponseFlushesReceivedBatchWithoutRetryingWriteFailure()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new PartiallyFailingMemoryStream();
        var payload = TsPacketBuilder.Concatenate(TsPacketBuilder.WithPcr(0), TsPacketBuilder.WithPcr(27_000_000));
        var received = NewProgressSignal();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null, "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= payload.Length) received.TrySetResult(progress);
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendWithProgressAsync(stream, payload, false, received.Task, deadline.Token);
            // A post-PLAY response with an oversized body raises InvalidDataException.
            await stream.WriteAsync("RTSP/1.0 200 OK\r\nContent-Length: 1048577\r\n\r\n"u8.ToArray(), deadline.Token);
            var result = await recording.WaitAsync(deadline.Token);

            Assert.False(result.Success);
            Assert.Contains("RTSP 响应体长度无效", result.ErrorMessage);
            var expected = payload[..PartiallyFailingMemoryStream.PartialWriteLength];
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(1d, result.PcrElapsedSeconds);
            Assert.Contains("injected tail write failure", result.ErrorMessage);
            Assert.False(result.RetryableSourceFailure);
            Assert.Equal(1, output.WriteAttempts);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RecordAsync_NonCallerCancellationDuringProgressFlushesReceivedBatch()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new MemoryStream();
        var payload = TsPacketBuilder.Concatenate(TsPacketBuilder.WithPcr(0), TsPacketBuilder.WithPcr(27_000_000));
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null, "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= payload.Length) throw new OperationCanceledException("internal timeout");
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            await SendMediaAsync(client.GetStream(), payload, false, deadline.Token);
            var result = await recording.WaitAsync(deadline.Token);

            Assert.False(stop.IsCancellationRequested);
            Assert.False(result.Success);
            Assert.Contains("internal timeout", result.ErrorMessage);
            Assert.False(result.RetryableSourceFailure);
            Assert.Equal(payload, output.ToArray());
            Assert.Equal(payload.Length, result.BytesWritten);
            Assert.Equal(1d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecordAsync_CancellationReportsTailWriteOrFlushFailure(bool failWrite)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new FailingMemoryStream(failWrite);
        var first = BuildLargePayload(340, 0);
        var second = BuildLargePayload(10, 27_000_000);
        var expected = TsPacketBuilder.Concatenate(first, second);
        var firstProgress = NewProgressSignal();
        var secondProgress = NewProgressSignal();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null, "MP2T/TCP", progress =>
            {
                if (progress.BytesWritten >= first.Length) firstProgress.TrySetResult(progress);
                if (progress.BytesWritten >= expected.Length) secondProgress.TrySetResult(progress);
            }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            var stream = client.GetStream();
            await SendWithProgressAsync(stream, first, false, firstProgress.Task, deadline.Token);
            await SendWithProgressAsync(stream, second, false, secondProgress.Task, deadline.Token);
            await stream.WriteAsync(new byte[] { 0x24, 0 }, deadline.Token);
            await Task.Delay(100, deadline.Token);
            stop.Cancel();

            var result = await recording.WaitAsync(deadline.Token);
            Assert.False(result.Success);
            Assert.Equal(failWrite ? "tail write failed" : "flush failed", result.ErrorMessage);
            Assert.Equal(2, output.WriteAttempts);
            var expectedOutput = failWrite ? expected[..(first.Length + FailingMemoryStream.PartialWriteLength)] : expected;
            Assert.Equal(expectedOutput, output.ToArray());
            Assert.Equal(expectedOutput.Length, result.BytesWritten);
            Assert.Equal(1d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task RecordAsync_CancellationDuringBatchWriteDoesNotLoseOrRepeatData()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var output = new PausingMemoryStream();
        var first = BuildLargePayload(340, 0);
        var second = BuildLargePayload(10, 27_000_000);
        var expected = TsPacketBuilder.Concatenate(first, second);
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test" }, string.Empty, null, "MP2T/TCP",
            _ => { }, stop.Token, output);

        try
        {
            using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
            await SendMediaAsync(client.GetStream(), first, false, deadline.Token);
            await SendMediaAsync(client.GetStream(), second, false, deadline.Token);
            await output.WriteStarted.Task.WaitAsync(deadline.Token);
            stop.Cancel();
            output.ContinueWrite.TrySetResult();

            var result = await recording.WaitAsync(deadline.Token);
            Assert.False(result.Success);
            Assert.Null(result.ErrorMessage);
            Assert.Equal(2, output.WriteAttempts);
            Assert.Equal(expected, output.ToArray());
            Assert.Equal(expected.Length, result.BytesWritten);
            Assert.Equal(1d, result.PcrElapsedSeconds);
        }
        finally
        {
            stop.Cancel();
            output.ContinueWrite.TrySetResult();
            if (!recording.IsCompleted) await recording.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private const int WarmupPmtPid = 0x1000;
    private const int WarmupPcrPid = 0x0100;
    private const int WarmupDataPid = 0x1020;

    private static byte[][] CreateStartupGapPackets() =>
    [
        CreateWarmupPatPacket(),
        CreateWarmupPmtPacket(),
        WithPid(TsPacketBuilder.WithPcr(0), WarmupPcrPid),
        CreatePayloadPacket(WarmupDataPid, 0),
        CreatePayloadPacket(WarmupDataPid, 2)
    ];

    // Program 1 points to a PMT with a PCR PID and a private-data elementary stream.
    private static byte[] CreateWarmupPatPacket() =>
        CreatePsiPacket(0, Convert.FromHexString("00B00D0001C100000001F0002AB104B2"));

    private static byte[] CreateWarmupPmtPacket() =>
        CreatePsiPacket(WarmupPmtPid, Convert.FromHexString("02B0120001C10000E100F00006F020F000AE1387A6"));

    private static byte[] CreatePsiPacket(int pid, ReadOnlySpan<byte> section)
    {
        var packet = CreatePayloadPacket(pid, 0);
        packet[1] |= 0x40;
        packet[4] = 0;
        section.CopyTo(packet.AsSpan(5));
        return packet;
    }

    private static TaskCompletionSource<RecordingProgress> NewProgressSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static byte[] CreatePayloadPacket(int pid, int continuityCounter)
    {
        var packet = new byte[TsPacketBuilder.PacketSize];
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) & 0x1F);
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x10 | (continuityCounter & 0x0F));
        packet.AsSpan(4).Fill(0xFF);
        return packet;
    }

    private static byte[] WithPid(byte[] packet, int pid)
    {
        packet[1] = (byte)((packet[1] & 0xE0) | (pid >> 8));
        packet[2] = (byte)pid;
        return packet;
    }

    private static async Task<RecordingProgress> SendWithProgressWhileRecordingAsync(
        Stream stream, byte[] payload, bool useRtp, Task<RecordingProgress> progress,
        Task<RecordingResult> recording, CancellationToken cancellationToken, bool waitForPeriodicProgress = false)
    {
        if (waitForPeriodicProgress)
        {
            // A non-advancing PCR is reported on the periodic progress interval.
            await Task.Delay(TimeSpan.FromMilliseconds(1100), cancellationToken);
        }
        if (!recording.IsCompleted)
        {
            await SendMediaAsync(stream, payload, useRtp, cancellationToken);
        }
        await Task.WhenAny(progress, recording).WaitAsync(cancellationToken);
        if (recording.IsCompleted)
        {
            var result = await recording;
            Assert.Fail($"Recording ended before the progress checkpoint: " +
                $"success={result.Success}, bytes={result.BytesWritten}, PCR={result.PcrElapsedSeconds}, error={result.ErrorMessage}");
        }
        return await progress.WaitAsync(cancellationToken);
    }

    private static async Task<RecordingProgress> SendWithProgressAsync(
        Stream stream, byte[] payload, bool useRtp, Task<RecordingProgress> progress, CancellationToken cancellationToken)
    {
        await SendMediaAsync(stream, payload, useRtp, cancellationToken);
        return await progress.WaitAsync(cancellationToken);
    }

    private static byte[] BuildLargePayload(int packetCount, long pcrTicks)
    {
        var packets = Enumerable.Range(0, packetCount)
            .Select(index => index == 0 ? TsPacketBuilder.WithPcr(pcrTicks) : TsPacketBuilder.WithoutPcr())
            .ToArray();
        return TsPacketBuilder.Concatenate(packets);
    }

    private static async Task<RecordingResult> RecordMediaPayloadAsync(byte[] payload, bool live = true, bool useRtp = false)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var output = new MemoryStream();
        var recording = new RtspRecordingService().RecordAsync(
            new RecordingTask { Url = $"rtsp://127.0.0.1:{port}/test", IsLive = live },
            string.Empty, null, useRtp ? "MP2T/RTP/TCP" : "MP2T/TCP", _ => { }, deadline.Token, output);

        using var client = await AcceptAndHandshakeAsync(listener, deadline.Token);
        await SendMediaAsync(client.GetStream(), payload, useRtp, deadline.Token);
        client.Client.Shutdown(SocketShutdown.Send);

        var result = await recording.WaitAsync(deadline.Token);
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(payload.Length, result.BytesWritten);
        Assert.Equal(payload, output.ToArray());
        return result;
    }

    private static async Task<TcpClient> AcceptAndHandshakeAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        var client = await listener.AcceptTcpClientAsync(cancellationToken);
        try
        {
            var stream = client.GetStream();
            using var requests = new StreamReader(stream, leaveOpen: true);
            foreach (var method in new[] { "DESCRIBE", "SETUP", "PLAY" })
            {
                var line = await requests.ReadLineAsync(cancellationToken);
                Assert.StartsWith(method + " ", line);
                do
                {
                    line = await requests.ReadLineAsync(cancellationToken);
                    Assert.NotNull(line);
                } while (line.Length > 0);
                await stream.WriteAsync("RTSP/1.0 200 OK\r\n\r\n"u8.ToArray(), cancellationToken);
            }
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task SendMediaAsync(Stream stream, byte[] payload, bool useRtp, CancellationToken cancellationToken)
    {
        await stream.WriteAsync(BuildMediaFrame(payload, useRtp), cancellationToken);
    }

    private static async Task SendMediaBatchAsync(
        Stream stream, bool useRtp, CancellationToken cancellationToken, params byte[][] payloads)
    {
        var frames = payloads.Select(payload => BuildMediaFrame(payload, useRtp)).ToArray();
        await stream.WriteAsync(TsPacketBuilder.Concatenate(frames), cancellationToken);
    }

    private static byte[] BuildMediaFrame(byte[] payload, bool useRtp)
    {
        byte[] media = useRtp ? [0x80, 33, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. payload] : payload;
        Assert.InRange(media.Length, 1, ushort.MaxValue);
        return [0x24, 0, (byte)(media.Length >> 8), (byte)media.Length, .. media];
    }

    private sealed class PartiallyFailingMemoryStream : MemoryStream
    {
        public const int PartialWriteLength = 13;
        public int WriteAttempts { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAttempts++;
            await base.WriteAsync(buffer[..PartialWriteLength], cancellationToken);
            throw new IOException("injected tail write failure");
        }
    }

    private sealed class FailingMemoryStream(bool failWrite) : MemoryStream
    {
        public const int PartialWriteLength = 13;
        public int WriteAttempts { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAttempts++;
            if (failWrite && WriteAttempts == 2)
            {
                await base.WriteAsync(buffer[..PartialWriteLength], cancellationToken);
                throw new IOException("tail write failed");
            }
            await base.WriteAsync(buffer, cancellationToken);
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            failWrite ? base.FlushAsync(cancellationToken) : Task.FromException(new IOException("flush failed"));
    }

    private sealed class PausingMemoryStream : MemoryStream
    {
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WriteAttempts { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAttempts++;
            if (WriteAttempts == 1)
            {
                WriteStarted.TrySetResult();
                await ContinueWrite.Task.WaitAsync(cancellationToken);
            }
            await base.WriteAsync(buffer, cancellationToken);
        }
    }
}
