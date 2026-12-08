using System.Net;
using System.Net.Sockets;
using System.Text;
using RtspRecServer.Server.Recording;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Recording;

public class HlsRecordingServiceTests
{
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

    [Fact]
    public async Task RecordAsync_AcceptsDirectMediaPlaylist()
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
                new RecordingTask { Url = $"http://127.0.0.1:{port}/live.m3u8", IsLive = true },
                outputPath,
                targetDuration: null,
                recordingTransport: "MP2T/TCP",
                onProgress: _ => { },
                cancellationToken: cancellation.Token);

            await serverTask;

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(segment.Length, result.BytesWritten);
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

    private static async Task ServeAsync(
        TcpListener listener,
        CancellationToken cancellationToken,
        params (string Path, string ContentType, byte[] Body)[] responses)
    {
        var map = responses.ToDictionary(item => item.Path, StringComparer.Ordinal);

        for (var i = 0; i < responses.Length; i++)
        {
            using var client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using var stream = client.GetStream();
            var request = await ReadRequestHeadersAsync(stream, cancellationToken);
            var path = request.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            var response = map[path];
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
