using System.Net;
using System.Net.Sockets;
using System.Text;
using RtspRecServer.Server.Recording;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Recording;

public class HttpLiveRecordingServiceTests
{
    [Fact]
    public async Task RecordAsync_WritesBodyToFileAndReportsStreamEnd()
    {
        // 横跨多个收流缓冲块，验证写入顺序和结尾完整性。
        var payload = CreateTsPayload(packetCount: 1024);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-live-{Guid.NewGuid():N}.ts");

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await ReadRequestHeadersAsync(stream);

            var headers = $"HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
            await stream.WriteAsync(payload);
        });

        try
        {
            var service = new HttpLiveRecordingService();
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/rtp/239.1.1.1:8000",
                IsLive = true
            };
            long reportedBytes = 0;

            var result = await service.RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: progress => reportedBytes = progress.BytesWritten,
                cancellationToken: CancellationToken.None);

            await serverTask;

            Assert.False(result.Success);
            Assert.Equal("直播流已结束", result.ErrorMessage);
            Assert.Equal(payload.Length, result.BytesWritten);
            Assert.Equal(payload.Length, reportedBytes);
            Assert.True(result.RetryableSourceFailure);
            Assert.Equal(payload, await File.ReadAllBytesAsync(outputPath));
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
    public async Task RecordAsync_OutputFailureStopsReadingAnOpenConnection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var task = new RecordingTask { Url = $"http://127.0.0.1:{port}/udp/239.1.1.1:8000", IsLive = true };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var sink = new FailingOutput();
        var recording = new HttpLiveRecordingService().RecordAsync(
            task, string.Empty, null, "MP2T/TCP", _ => { }, cancellation.Token, sink);

        using var client = await listener.AcceptTcpClientAsync(cancellation.Token);
        await using var stream = client.GetStream();
        await ReadRequestHeadersAsync(stream);
        await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\n\r\n"u8.ToArray(), cancellation.Token);
        await stream.WriteAsync(CreateTsPayload(), cancellation.Token);

        var result = await recording.WaitAsync(cancellation.Token);

        Assert.False(result.Success);
        Assert.Equal("模拟写入失败", result.ErrorMessage);
        Assert.False(result.RetryableSourceFailure);
    }

    [Fact]
    public async Task RecordAsync_RejectsHtmlResponse()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-live-{Guid.NewGuid():N}.ts");

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await ReadRequestHeadersAsync(stream);

            var body = Encoding.UTF8.GetBytes("<html>error</html>");
            var headers = $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
            await stream.WriteAsync(body);
        });

        try
        {
            var service = new HttpLiveRecordingService();
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/rtp/239.1.1.1:8000",
                IsLive = true
            };

            var result = await service.RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: CancellationToken.None);

            await serverTask;

            Assert.False(result.Success);
            Assert.Contains("非视频内容", result.ErrorMessage ?? string.Empty);
            Assert.False(File.Exists(outputPath));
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
    public async Task RecordAsync_RejectsNonTsBody()
    {
        var body = Encoding.ASCII.GetBytes(new string('A', 1000));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-live-{Guid.NewGuid():N}.ts");

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            await ReadRequestHeadersAsync(stream);

            var headers = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
            await stream.WriteAsync(body);
        });

        try
        {
            var service = new HttpLiveRecordingService();
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/rtp/239.1.1.1:8000",
                IsLive = true
            };

            var result = await service.RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: CancellationToken.None);

            await serverTask;

            Assert.False(result.Success);
            Assert.Contains("MPEG-TS", result.ErrorMessage ?? string.Empty);
            Assert.False(result.RetryableSourceFailure);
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
    public async Task RecordAsync_RetriesTransientHttpFailures()
    {
        var payload = CreateTsPayload(packetCount: 16);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-live-{Guid.NewGuid():N}.ts");
        var requestCount = 0;

        var serverTask = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                await ReadRequestHeadersAsync(stream);
                Interlocked.Increment(ref requestCount);

                if (attempt < 3)
                {
                    await WriteResponseAsync(stream, 500, "Internal Server Error");
                }
                else
                {
                    await WriteResponseAsync(stream, 200, "OK", payload);
                }
            }
        });

        try
        {
            var service = new HttpLiveRecordingService(TimeSpan.Zero);
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/rtp/239.1.1.1:8000",
                IsLive = true
            };

            var result = await service.RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: CancellationToken.None);

            await serverTask;

            Assert.Equal(4, requestCount);
            Assert.False(result.Success);
            Assert.Equal("直播流已结束", result.ErrorMessage);
            Assert.Equal(payload.Length, result.BytesWritten);
            Assert.Equal(payload, await File.ReadAllBytesAsync(outputPath));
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
    [InlineData(503, "Service Unavailable", true)]
    [InlineData(401, "Unauthorized", false)]
    public async Task RecordAsync_StopsAfterThreeRetries(int status, string reason, bool retryable)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var outputPath = Path.Combine(Path.GetTempPath(), $"rtsp-live-{Guid.NewGuid():N}.ts");
        var requestCount = 0;

        var serverTask = Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                await ReadRequestHeadersAsync(stream);
                Interlocked.Increment(ref requestCount);
                await WriteResponseAsync(stream, status, reason);
            }
        });

        try
        {
            var service = new HttpLiveRecordingService(TimeSpan.Zero);
            var task = new RecordingTask
            {
                Url = $"http://127.0.0.1:{port}/rtp/239.1.1.1:8000",
                IsLive = true
            };

            var result = await service.RecordAsync(
                task,
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: CancellationToken.None);

            await serverTask;

            Assert.Equal(4, requestCount);
            Assert.False(result.Success);
            Assert.Contains("重试 3 次后仍失败", result.ErrorMessage ?? string.Empty);
            Assert.Contains($"HTTP {status}", result.ErrorMessage ?? string.Empty);
            Assert.Equal(retryable, result.RetryableSourceFailure);
            Assert.False(File.Exists(outputPath));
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

    private static byte[] CreateTsPayload(int packetCount = 2)
    {
        var payload = new byte[188 * packetCount];
        for (var offset = 0; offset < payload.Length; offset += 188)
        {
            payload[offset] = 0x47;
            payload[offset + 1] = 0x1F;
            payload[offset + 2] = 0xFF;
            payload[offset + 3] = (byte)(0x10 | (offset / 188 & 0x0F));
        }

        return payload;
    }

    private sealed class FailingOutput : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => ValueTask.FromException(new IOException("模拟写入失败"));
    }

    private static async Task WriteResponseAsync(Stream stream, int status, string reason, byte[]? body = null)
    {
        var bodyBytes = body ?? [];
        var headers =
            $"HTTP/1.1 {status} {reason}\r\n" +
            $"Content-Type: {(body is null ? "text/plain" : "video/mp2t")}\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(headers));
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes);
        }
    }

    private static async Task ReadRequestHeadersAsync(Stream stream)
    {
        var buffer = new byte[1024];
        var received = new StringBuilder();

        while (!received.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
    }
}
