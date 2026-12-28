using RtspRecServer.Server.Recording;
using RtspRecServer.Tests.TestSupport;

namespace RtspRecServer.Tests.Recording;

public class RecordingPcrDurationProbeTests
{
    [Fact]
    public void EstimatesDurationFromFirstAndLastPcr()
    {
        var path = CreateTempFile();
        try
        {
            var packets = new List<byte[]> { TsPacketBuilder.WithPcr(0) };
            packets.AddRange(Enumerable.Range(0, 10).Select(_ => TsPacketBuilder.WithoutPcr()));
            packets.Add(TsPacketBuilder.WithPcr(27_000_000L * 10));
            File.WriteAllBytes(path, TsPacketBuilder.Concatenate(packets.ToArray()));

            Assert.Equal(10, RecordingPcrDurationProbe.TryEstimateDurationSeconds(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EstimatesDurationWhenLastPcrIsInTailChunk()
    {
        var path = CreateTempFile();
        try
        {
            var packets = new List<byte[]> { TsPacketBuilder.WithPcr(0) };
            packets.AddRange(Enumerable.Range(0, 6000).Select(_ => TsPacketBuilder.WithoutPcr()));
            packets.Add(TsPacketBuilder.WithPcr(27_000_000L * 20));
            var bytes = TsPacketBuilder.Concatenate(packets.ToArray());
            Assert.True(bytes.Length > 1024 * 1024);
            File.WriteAllBytes(path, bytes);

            Assert.Equal(20, RecordingPcrDurationProbe.TryEstimateDurationSeconds(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReturnsNullWhenNoPcrExists()
    {
        var path = CreateTempFile();
        try
        {
            File.WriteAllBytes(path, TsPacketBuilder.Concatenate(
                Enumerable.Range(0, 10).Select(_ => TsPacketBuilder.WithoutPcr()).ToArray()));

            Assert.Null(RecordingPcrDurationProbe.TryEstimateDurationSeconds(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string CreateTempFile() =>
        Path.Combine(Path.GetTempPath(), $"rtsp-pcr-duration-{Guid.NewGuid():N}.ts");
}
