using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class MulticastScanServiceTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Scan_DetectsMulticastTsMetadataAndBitrates(bool useRtp)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("rtsp-multicast-scan-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            using var service = new MulticastScanService(
                configuration,
                new TestHostApplicationLifetime(),
                NullLogger<MulticastScanService>.Instance);
            var port = GetFreeUdpPort();
            var group = IPAddress.Parse("239.255.37.44");
            var request = new MulticastScanRequest
            {
                LocalAddress = IPAddress.Loopback.ToString(),
                AddressMode = "template",
                AddressTemplate = group.ToString(),
                Ports = port.ToString(),
                DurationSeconds = 1,
                Concurrency = 1,
                SkipExisting = false
            };

            var snapshot = service.Start(request);
            Assert.Equal("scanning", snapshot.Status);

            var payload = BuildScanTs();
            using var sender = new UdpClient(AddressFamily.InterNetwork);
            sender.MulticastLoopback = true;
            sender.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface,
                IPAddress.Loopback.GetAddressBytes());
            var endpoint = new IPEndPoint(group, port);
            var sending = Task.Run(async () =>
            {
                var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 2;
                ushort sequence = 0;
                const int chunkSize = 7 * TsStreamAnalyzer.PacketSize;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    for (var offset = 0; offset < payload.Length; offset += chunkSize)
                    {
                        var length = Math.Min(chunkSize, payload.Length - offset);
                        var chunk = payload.AsSpan(offset, length).ToArray();
                        var datagram = useRtp ? CreateRtpPacket(chunk, sequence++) : chunk;
                        await sender.SendAsync(datagram, datagram.Length, endpoint);
                    }
                    await Task.Delay(20);
                }
            });

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (true)
            {
                snapshot = service.GetSnapshot();
                if (snapshot.Status != "scanning")
                {
                    break;
                }

                await Task.Delay(50, deadline.Token);
            }

            await sending.WaitAsync(deadline.Token);
            Assert.Equal("completed", snapshot.Status);
            var result = Assert.Single(snapshot.Results);
            Assert.Equal(useRtp ? "rtp" : "udp", result.Protocol);
            var expectedUrl = useRtp
                ? $"rtp://{group}:{port}?localaddr=127.0.0.1"
                : $"udp://@{group}:{port}?localaddr=127.0.0.1";
            Assert.Equal(expectedUrl, result.Url);
            Assert.Equal("DEMO Channel", result.ServiceName);
            Assert.Equal("DEMO Provider", result.ProviderName);
            Assert.Equal(1, result.ProgramNumber);
            Assert.Equal("1920×1080p", result.Resolution);
            Assert.Contains(result.VideoTracks, track => track.Label.Contains("H.264"));
            Assert.Contains(result.AudioTracks, track => track.Label.Contains("AAC"));
            Assert.NotNull(result.VideoBitrateKbps);
            Assert.NotNull(result.AudioBitrateKbps);
            Assert.True(result.PacketCount > 0);

            using var tasks = new RecordingTaskStore(
                NullLogger<RecordingTaskStore>.Instance,
                Path.Combine(directory.FullName, "tasks.json"));
            var authenticated = configuration.UpdateAppConfig(new AppConfigUpdateRequest
            {
                UseAuth = true,
                Password = "scan-test"
            });
            var links = new PlaybackLinks(configuration, tasks, service);
            var previewPath = $"/api/multicast-scan/{snapshot.ScanId}/results/{result.Id}/play.ts";
            var signed = links.Sign([previewPath], authenticated);
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(links), "play"));
            var parts = signed[0].Split('?');
            context.Request.Path = PathString.FromUriComponent(parts[0]);
            context.Request.QueryString = new QueryString("?" + parts[1]);
            Assert.True(links.IsAuthorized(context, configuration.GetAppConfig()));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("rtp://{group}:{port}")]
    [InlineData("rtp://{group}:{port}?fec=5002")]
    [InlineData("rtp://{group}:{port}?localaddr=192.0.2.10")]
    [InlineData("rtp://{group}:{port}?localaddr=192.0.2.10&fec=5002")]
    [InlineData("rtp://@{group}:{port}?fec=5002")]
    [InlineData("udp://@{group}:{port}?localaddr=192.0.2.10")]
    public async Task Scan_SkipsExistingChannelWhenRequested(string urlTemplate)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-multicast-skip-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var group = IPAddress.Parse("239.255.37.45");
            const int port = 5000;
            var url = urlTemplate.Replace("{group}", group.ToString()).Replace("{port}", port.ToString());
            configuration.AddChannel(new ChannelConfig { Name = "DEMO", Url = url });
            using var service = new MulticastScanService(
                configuration,
                new TestHostApplicationLifetime(),
                NullLogger<MulticastScanService>.Instance);

            var snapshot = service.Start(new MulticastScanRequest
            {
                AddressMode = "template",
                AddressTemplate = group.ToString(),
                Ports = port.ToString(),
                DurationSeconds = 1,
                Concurrency = 1,
                SkipExisting = true
            });

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (snapshot.Status == "scanning")
            {
                await Task.Delay(20, deadline.Token);
                snapshot = service.GetSnapshot();
            }

            Assert.Equal("completed", snapshot.Status);
            Assert.Equal(1, snapshot.TotalTargets);
            Assert.Equal(1, snapshot.CompletedTargets);
            Assert.Equal(1, snapshot.SkippedExisting);
            Assert.Empty(snapshot.Results);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static byte[] CreateRtpPacket(byte[] payload, ushort sequence)
    {
        var packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = 0x21;
        packet[2] = (byte)(sequence >> 8);
        packet[3] = (byte)sequence;
        packet[8] = 0x12;
        packet[9] = 0x34;
        packet[10] = 0x56;
        packet[11] = 0x78;
        payload.CopyTo(packet, 12);
        return packet;
    }

    private static byte[] BuildScanTs()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.H264, 0x0101),
                (TsStreamTypes.Aac, 0x0102))),
            CreatePsiPacket(0x0011, 0, BuildSdtSection(1, "DEMO Provider", "DEMO Channel"))
        };
        var sps = new byte[]
        {
            0x00, 0x00, 0x00, 0x01, 0x67,
            0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0xC0, 0x44, 0x00, 0x00, 0x03,
            0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0x08, 0x3C, 0x60, 0xC6, 0x58, 0x00
        };
        var videoPacket = CreatePesPacket(0x0101, 0, 90_000);
        sps.CopyTo(videoPacket.AsSpan(18));
        packets.Add(videoPacket);

        var videoCc = 1;
        var audioCc = 0;
        for (var index = 0; index < 25; index++)
        {
            packets.Add(CreatePacket(0x0101, videoCc++ & 0x0F, pcrBase: index * 3600L));
            for (var filler = 0; filler < 7; filler++)
            {
                packets.Add(CreatePacket(0x0101, videoCc++ & 0x0F));
            }
            packets.Add(CreatePesPacket(0x0102, audioCc++ & 0x0F, 90_000 + index * 3600L, 0xC0));
            packets.Add(CreatePacket(0x1FFF, 0));
        }

        return packets.SelectMany(packet => packet).ToArray();
    }

    private static byte[] CreatePacket(
        int pid,
        int continuityCounter,
        long? pcrBase = null)
    {
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0x55);
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) & 0x1F);
        packet[2] = (byte)pid;
        packet[3] = (byte)((pcrBase is null ? 1 : 3) << 4 | (continuityCounter & 0x0F));
        if (pcrBase is not { } pcr)
        {
            return packet;
        }

        packet[4] = 7;
        packet[5] = 0x10;
        packet[6] = (byte)(pcr >> 25);
        packet[7] = (byte)(pcr >> 17);
        packet[8] = (byte)(pcr >> 9);
        packet[9] = (byte)(pcr >> 1);
        packet[10] = (byte)(((pcr & 1) << 7) | 0x7E);
        packet[11] = 0;
        return packet;
    }

    private static byte[] CreatePsiPacket(int pid, int continuityCounter, byte[] section)
    {
        var packet = CreatePacket(pid, continuityCounter);
        packet[1] |= 0x40;
        packet[4] = 0;
        section.CopyTo(packet.AsSpan(5));
        packet.AsSpan(5 + section.Length).Fill(0xFF);
        return packet;
    }

    private static byte[] CreatePesPacket(
        int pid, int continuityCounter, long pts, byte streamId = 0xE0)
    {
        var packet = CreatePacket(pid, continuityCounter);
        packet[1] |= 0x40;
        var payload = packet.AsSpan(4);
        payload[0] = 0;
        payload[1] = 0;
        payload[2] = 1;
        payload[3] = streamId;
        payload[4] = 0;
        payload[5] = 0;
        payload[6] = 0x80;
        payload[7] = 0x80;
        payload[8] = 5;
        WritePts(payload.Slice(9, 5), pts);
        return packet;
    }

    private static byte[] BuildPatSection(int pmtPid) => AppendCrc([
        0x00, 0xB0, 0x0D, 0x00, 0x01, 0xC1, 0x00, 0x00,
        0x00, 0x01, (byte)(0xE0 | (pmtPid >> 8)), (byte)pmtPid,
    ]);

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

    private static byte[] BuildSdtSection(int serviceId, string providerName, string serviceName)
    {
        var provider = Encoding.ASCII.GetBytes(providerName);
        var name = Encoding.ASCII.GetBytes(serviceName);
        var descriptorBody = new List<byte> { 0x01, (byte)provider.Length };
        descriptorBody.AddRange(provider);
        descriptorBody.Add((byte)name.Length);
        descriptorBody.AddRange(name);
        var descriptor = new List<byte> { 0x48, (byte)descriptorBody.Count };
        descriptor.AddRange(descriptorBody);

        var sectionLength = 17 + descriptor.Count;
        var section = new List<byte>
        {
            0x42, (byte)(0xB0 | (sectionLength >> 8)), (byte)sectionLength,
            0x00, 0x01, 0xC1, 0x00, 0x00,
            0x00, 0x01, 0xFF,
            (byte)(serviceId >> 8), (byte)serviceId,
            0xFC,
            (byte)(0x80 | (descriptor.Count >> 8)), (byte)descriptor.Count,
        };
        section.AddRange(descriptor);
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

    private static void WritePts(Span<byte> value, long pts)
    {
        value[0] = (byte)(0x21 | (((pts >> 30) & 0x07) << 1));
        value[1] = (byte)(pts >> 22);
        value[2] = (byte)(0x01 | (((pts >> 15) & 0x7F) << 1));
        value[3] = (byte)(pts >> 7);
        value[4] = (byte)(0x01 | ((pts & 0x7F) << 1));
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
