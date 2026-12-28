using RtspRecServer.Server.Recording.TsAnalysis;

namespace RtspRecServer.Tests.Recording;

public class TsCheckSummaryMapperTests
{
    [Fact]
    public void FromProgress_UsesDecimalKilobitForBitrate()
    {
        var progress = new TsCheckProgress(
            BytesScanned: 1_000_000,
            FileSize: 2_000_000,
            PacketCount: 100,
            ErrorCount: 0,
            WarningCount: 0,
            BytesPerSecond: 1_000_000,
            Elapsed: TimeSpan.FromSeconds(1),
            Pids: [],
            NewEvent: null,
            Timeline: []);

        var summary = TsCheckSummaryMapper.FromProgress(progress);

        Assert.Equal(8000, summary.BitrateKbps, 3);
    }

    [Fact]
    public void FromResult_UsesDecimalKilobitForBitrate()
    {
        var result = new TsCheckResult
        {
            FilePath = "test.ts",
            FileSize = 2_000_000,
            BytesScanned = 1_000_000,
            Elapsed = TimeSpan.FromSeconds(1)
        };

        var summary = TsCheckSummaryMapper.FromResult(result);

        Assert.Equal(8000, summary.BitrateKbps, 3);
    }

    [Fact]
    public void FromResult_PrefersPcrBitrateAndReportsAudioBitrate()
    {
        var result = new TsCheckResult
        {
            FilePath = "test.ts",
            FileSize = 10_000,
            BytesScanned = 1_000,
            Elapsed = TimeSpan.FromSeconds(1),
            Pids =
            {
                [0x0100] = new TsCheckPidSummary
                {
                    Pid = 0x0100,
                    StreamType = TsStreamTypes.H264,
                    PacketCount = 80,
                    Bitrate = 8_000_000
                },
                [0x0101] = new TsCheckPidSummary
                {
                    Pid = 0x0101,
                    StreamType = TsStreamTypes.Aac,
                    PacketCount = 10,
                    Bitrate = 256_000
                },
                [0x1FFF] = new TsCheckPidSummary
                {
                    Pid = 0x1FFF,
                    PacketCount = 5,
                    Bitrate = 100_000
                }
            }
        };

        var summary = TsCheckSummaryMapper.FromResult(result);

        Assert.Equal(8356, summary.BitrateKbps, 3);
        Assert.Equal(8000, summary.VideoBitrateKbps!.Value, 3);
        Assert.Equal(256, summary.AudioBitrateKbps!.Value, 3);
    }

    [Fact]
    public void FromProgress_KeepsLatestAnomalyGroups()
    {
        var events = Enumerable.Range(0, 6)
            .Select(index => new TsCheckEvent
            {
                Severity = TsCheckSeverity.Error,
                Type = TsCheckEventType.ContinuityGap,
                Pid = 0x0101,
                StartPacket = index,
                FileOffset = index * 188L,
                TimeSeconds = index * 5.0,
                IsRelativeTime = true,
                MessageCode = TsCheckMessageCode.ContinuityGap
            })
            .ToArray();
        var progress = new TsCheckProgress(
            BytesScanned: 1_000,
            FileSize: 1_000,
            PacketCount: 6,
            ErrorCount: 6,
            WarningCount: 0,
            BytesPerSecond: 1_000,
            Elapsed: TimeSpan.FromSeconds(1),
            Pids: [],
            NewEvent: null,
            Timeline: []);

        var summary = TsCheckSummaryMapper.FromProgress(progress, events);

        Assert.Equal(TsCheckSummaryMapper.MaxAnomalyEvents, summary.AnomalyEventDetails.Length);
        Assert.Contains("00:00:05.000", summary.AnomalyEvents[0]);
        Assert.Contains("00:00:25.000", summary.AnomalyEvents[^1]);
        Assert.DoesNotContain(summary.AnomalyEvents, line => line.Contains("00:00:00.000"));
    }
}
