using RtspRecServer.Server.Recording.TsAnalysis;

namespace RtspRecServer.Tests.Recording;

public class TsAnalysisTests
{
    [Theory]
    [InlineData(3, 21600, true)]
    [InlineData(3, 21600, true, true)]
    [InlineData(2, 21600, false)] // 只有填充，没有 CC 缺口
    [InlineData(3, 36000, false)] // 时钟跨度与到达包数不符
    public void LiveSession_RequiresStableRateAndContinuityGapAfterNullBurst(int counter, long pcr,
        bool expected, bool clockInGap = false)
    {
        using var session = new TsLiveAnalysisSession("test");
        session.Append(CreatePsiPacket(0, 0, BuildPatSection(0x100)));
        session.Append(CreatePsiPacket(0x100, 0, BuildPmtSection(0x101, (TsStreamTypes.H264, 0x101))));
        session.Append(CreatePacket(0x101, 0, pcrBase: 0));
        var padding = CreatePacket(0x1FFF, 0);
        for (var i = 0; i < 39; i++)
            session.Append(padding);
        session.Append(CreatePacket(0x101, 1, pcrBase: 3600));
        var middle = CreatePsiPacket(0, 1, BuildPatSection(0x100));
        if (clockInGap)
        {
            middle = CreatePacket(0x101, 1, pcrBase: 12600);
            middle[3] = 0x21; // 只有 adaptation field，携带 PCR
            middle[4] = 183;
        }
        for (var i = 0; i < 199; i++)
            session.Append(i == 99 ? middle : padding);
        // 覆盖 CC 缺口和 PCR 同包，以及缺口先于下一个 PCR 到达两种顺序。
        if (!clockInGap)
            session.Append(CreatePacket(0x101, counter, pcrBase: pcr));
        else
        {
            session.Append(CreatePacket(0x101, counter));
            session.Append(CreatePacket(0x101, counter + 1, pcrBase: pcr + 90));
        }

        var summary = session.Complete()!;
        Assert.Equal(expected, summary.UpstreamSignal is not null);
        if (expected)
        {
            Assert.Equal(198, summary.UpstreamSignal!.NullPackets);
            Assert.Equal(199, summary.UpstreamSignal.DurationMs);
            Assert.Equal(1, summary.ErrorCount);
        }
    }

    [Fact]
    public void LiveSession_DetectsVideoAndAudioStreams()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.H264, 0x0101),
                (TsStreamTypes.Aac, 0x0102))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePesPacket(0x0101, 1, 90_000),
            CreatePesPacket(0x0102, 0, 90_000, 0xC0),
            CreatePacket(0x0101, 2, pcrBase: 3_000),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.Contains("H.264", summary!.Video);
        Assert.Contains("AAC", summary.Audio);
        Assert.True(summary.PidCount >= 2);
        Assert.Equal(0, summary.ErrorCount);
    }

    [Fact]
    public void LiveSession_ReportsPcrBasedBitrateAndAudioBitrate()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.H264, 0x0101),
                (TsStreamTypes.Aac, 0x0102)))
        };
        var videoCc = 0;
        var audioCc = 0;
        const int intervals = 50;
        for (var index = 0; index < intervals; index++)
        {
            packets.Add(CreatePacket(0x0101, videoCc++ & 0x0F, pcrBase: index * 3600L));
            for (var filler = 0; filler < 7; filler++)
                packets.Add(CreatePacket(0x0101, videoCc++ & 0x0F));
            packets.Add(CreatePesPacket(0x0102, audioCc++ & 0x0F, 90_000 + index * 3600L, 0xC0));
            packets.Add(CreatePacket(0x1FFF, 0));
        }

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        // 每 40ms 10 个 TS 包，PCR 区间对应 376 kbps，与测试执行的真实耗时无关。
        Assert.InRange(summary!.BitrateKbps, 375.9, 376.1);
        Assert.NotNull(summary.VideoBitrateKbps);
        Assert.InRange(summary.VideoBitrateKbps!.Value, 299.5, 299.7);
        Assert.NotNull(summary.AudioBitrateKbps);
        Assert.InRange(summary.AudioBitrateKbps!.Value, 37.4, 37.5);
    }

    [Fact]
    public void LiveSession_ParsesVideoResolutionOnlyWhenRequested()
    {
        var videoPacket = CreatePesPacket(0x0101, 1, 90_000);
        var sps = new byte[]
        {
            0x00, 0x00, 0x00, 0x01, 0x67,
            0x64, 0x00, 0x28, 0xAC, 0xD9, 0x40, 0x78, 0x02, 0x27, 0xE5, 0xC0, 0x44, 0x00, 0x00, 0x03,
            0x00, 0x04, 0x00, 0x00, 0x03, 0x00, 0x08, 0x3C, 0x60, 0xC6, 0x58, 0x00
        };
        sps.CopyTo(videoPacket.AsSpan(18));
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101, (TsStreamTypes.H264, 0x0101))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            videoPacket,
            CreatePacket(0x0101, 2, pcrBase: 3_000),
        };

        using (var session = new TsLiveAnalysisSession("test", resolveVideoResolution: true))
        {
            foreach (var packet in packets)
            {
                session.Append(packet);
            }
            Assert.NotNull(session.Complete());
            Assert.Equal("1920×1080p", session.Resolution);
        }

        using (var session = new TsLiveAnalysisSession("test"))
        {
            foreach (var packet in packets)
            {
                session.Append(packet);
            }
            Assert.NotNull(session.Complete());
            Assert.Null(session.Resolution);
        }
    }

    [Fact]
    public void LiveSession_MapsMultipleAudioTracks()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.H264, 0x0101),
                (TsStreamTypes.Aac, 0x0102),
                (TsStreamTypes.Ac3, 0x0103))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePesPacket(0x0101, 1, 90_000),
            CreatePesPacket(0x0102, 0, 90_000, 0xC0),
            CreatePesPacket(0x0103, 0, 90_000, 0xBD),
            CreatePacket(0x0101, 2, pcrBase: 3_000),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.True(summary!.AudioTracks.Length >= 2);
        Assert.Contains(summary.AudioTracks, track => track.Label.Contains("AAC"));
        Assert.Contains(summary.AudioTracks, track => track.Label.Contains("AC-3"));
    }

    [Fact]
    public void LiveSession_MapsHevcAndAc3Streams()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.Hevc, 0x0101),
                (TsStreamTypes.Ac3, 0x0102))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePesPacket(0x0101, 1, 90_000),
            CreatePesPacket(0x0102, 0, 90_000, 0xBD),
            CreatePacket(0x0101, 2, pcrBase: 3_000),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.Contains("HEVC", summary!.Video);
        Assert.Contains("AC-3", summary.Audio);
    }

    [Fact]
    public void LiveSession_ReportsContinuityGap()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101, (TsStreamTypes.H264, 0x0101))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePacket(0x0101, 1, pcrBase: 90_000),
            CreatePacket(0x0101, 3),
            CreatePacket(0x0101, 4),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.True(summary!.ErrorCount > 0);
        Assert.Equal("error", summary.Verdict);
        // 事件只带相对录制开始的 0-based 时刻（此处最后已知 PCR 为 1 秒），
        // 绝对时间由前端按浏览器时区渲染，避免服务端时区与用户不一致。
        var gapLine = Assert.Single(summary.AnomalyEvents, line => line.Contains("连续计数缺口"));
        Assert.Contains("00:00:01", gapLine);
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3}\*? ", gapLine);
        var gapDetail = Assert.Single(summary.AnomalyEventDetails, item => item.Text.Contains("连续计数缺口"));
        Assert.Equal(gapLine, gapDetail.Text);
        Assert.NotNull(gapDetail.TimeSeconds);
        Assert.True(gapDetail.IsRelativeTime);
        Assert.NotNull(summary.DataStartedAt);
        Assert.NotNull(summary.LastEvent);
        Assert.NotNull(summary.LastEventDetails);
        Assert.Equal(summary.LastEvent, summary.LastEventDetails.Text);
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3}\*? ", summary.LastEvent);
        Assert.DoesNotContain(" / ", gapLine);
    }

    [Fact]
    public void LiveSession_ShowsOccurrenceCountForMergedSamePidAnomalies()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(0x0101, (TsStreamTypes.H264, 0x0101))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePacket(0x0101, 1),
            CreatePacket(0x0101, 3),
            CreatePacket(0x0101, 4),
            CreatePacket(0x0101, 6),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        // 同一 PID 的两次缺口在合并窗口内应显示发生次数
        var gapLine = Assert.Single(summary!.AnomalyEvents, line => line.Contains("连续计数缺口"));
        Assert.Contains("×2", gapLine);
        Assert.Contains("(PID 0x0101)", gapLine);
        Assert.DoesNotContain("个 PID", gapLine);
    }

    [Fact]
    public void LiveSession_MergesShortBurstAnomaliesAcrossPids()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                0x0101,
                (TsStreamTypes.H264, 0x0101),
                (TsStreamTypes.Aac, 0x0102))),
            CreatePacket(0x0101, 0, pcrBase: 0),
            CreatePesPacket(0x0101, 0, 90_000),
            CreatePesPacket(0x0102, 0, 90_000, 0xC0),
            CreatePesPacket(0x0101, 1, 90_000),
            CreatePesPacket(0x0102, 1, 90_000, 0xC0),
            CreatePesPacket(0x0101, 3, 180_000),
            CreatePesPacket(0x0102, 3, 180_000, 0xC0),
        };

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        // 两个 PID 在相近时刻的同类异常应合并为一条并显示次数
        var gapLine = Assert.Single(summary!.AnomalyEvents, line => line.Contains("连续计数缺口"));
        Assert.Contains("×2", gapLine);
        Assert.Contains("2 个 PID", gapLine);
        // 事件文本只带相对录制开始的时刻，绝对时间由前端按浏览器时区渲染
        Assert.Matches(@"^\d{2}:\d{2}:\d{2}\.\d{3}\*? ", gapLine);
        Assert.DoesNotContain(" / ", gapLine);
    }

    [Fact]
    public void LiveSession_IgnoresAvSyncJitter()
    {
        // 音频按 PES 打包、视频有 B 帧重排，单次采样 PTS 差会成段抖动（一个 GOP 内连续几秒偏一侧）；
        // 这类抖动不能被判成音画漂移。
        var packets = BuildAvStream(
            seconds: 40,
            videoJitter: i => (i % 6) < 3 ? -90_000 : 90_000,
            audioJitter: _ => 0);

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.DoesNotContain(summary!.AnomalyEvents, line => line.Contains("音画漂移"));
        Assert.DoesNotContain("音画漂移", summary.LastEvent ?? string.Empty);
    }

    [Fact]
    public void LiveSession_ReportsSustainedAvSyncDriftOnce()
    {
        // 音频整体错位 1.5 秒并持续存在：应上报一次并附带漂移幅度
        var packets = BuildAvStream(
            seconds: 60,
            videoJitter: _ => 0,
            audioJitter: i => i >= 20 ? 135_000 : 0);

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        var driftLines = summary!.AnomalyEvents.Where(line => line.Contains("音画漂移")).ToArray();
        var driftLine = Assert.Single(driftLines);
        Assert.Contains("+1500ms", driftLine);
    }

    [Fact]
    public void LiveSession_MuxBufferDepthChangesDoNotCreateDrift()
    {
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0, 0, BuildPatSection(0x1000)),
            CreatePsiPacket(0x1000, 0, BuildPmtSection(
                0x0103, (TsStreamTypes.H264, 0x0101), (TsStreamTypes.Aac, 0x0102)))
        };
        var video = 0;
        var audio = 0;
        var pcr = 0;
        for (var second = 0; second < 30; second++)
        {
            // 视频提前到达的帧数发生变化，各轨道自身仍始终每 20 ms 前进。
            var leadFrames = second is >= 10 and < 20 ? 70 : 105;
            while (video < (second + 1) * 50 + leadFrames)
            {
                packets.Add(CreatePesPacket(0x0101, video & 15, 900_000 + video * 1_800));
                video++;
            }
            while (audio < (second + 1) * 50)
            {
                packets.Add(CreatePesPacket(0x0102, audio & 15, 900_000 + audio * 1_800, 0xC0));
                audio++;
            }
            for (var quarter = 1; quarter <= 4; quarter++)
            {
                packets.Add(CreatePacket(0x0103, pcr++ & 15,
                    pcrBase: 900_000 + second * 90_000L + quarter * 22_500L));
            }
        }

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();
        Assert.NotNull(summary);
        Assert.Equal(0, summary!.ErrorCount);
        Assert.DoesNotContain(summary.AnomalyEvents, line => line.Contains("音画漂移"));
    }

    [Fact]
    public void LiveSession_GradualAudioClockDriftIsStillReported()
    {
        var packets = BuildAvStream(
            seconds: 40,
            videoJitter: _ => 0,
            audioJitter: second => Math.Max(0, second - 9) * 9_000L);

        using var session = new TsLiveAnalysisSession("test");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();
        Assert.NotNull(summary);
        Assert.Contains(summary!.AnomalyEvents, line => line.Contains("音画漂移"));
    }

    [Fact]
    public void LiveSession_IgnoresContinuityGapsDuringStartupWarmup()
    {
        // 组播录制启动的前几秒（加入组播组、接收预热）会丢初始数据包，
        // 这段缺口单独计数，不计入错误统计；预热之后的缺口照常上报。
        const int videoPid = 0x0101;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(videoPid, (TsStreamTypes.H264, videoPid))),
        };

        var cc = 0;
        for (var step = 0; step < 28; step++)
        {
            if (step == 4)
            {
                cc = (cc + 5) & 0x0F; // 约 1 秒处：预热阶段缺口
            }
            else if (step == 24)
            {
                cc = (cc + 7) & 0x0F; // 约 6 秒处：预热之后缺口
            }

            packets.Add(CreatePacket(videoPid, cc, pcrBase: step * 22_500));
            cc = (cc + 1) & 0x0F;
        }

        using var session = new TsLiveAnalysisSession("test", TsLiveAnalysisSession.StartupWarmupSeconds);
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.Equal(1, summary!.StartupContinuityGaps);
        Assert.Equal(1, summary.StartupAnomalies);
        Assert.Equal(1, summary.ContinuityErrors);
        var gapLine = Assert.Single(summary.AnomalyEvents, line => line.Contains("连续计数缺口"));
        Assert.Contains("00:00:06", gapLine);
    }

    [Fact]
    public void LiveSession_IgnoresAllAnomaliesDuringStartupWarmup()
    {
        // 预热阶段不仅忽略连续计数缺口，也忽略 TEI 等其他错误；
        // 预热之后的同类错误照常计入。
        const int videoPid = 0x0101;
        const int damagedPid = 0x0200;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(videoPid, (TsStreamTypes.H264, videoPid))),
        };

        var cc = 0;
        for (var step = 0; step < 28; step++)
        {
            packets.Add(CreatePacket(videoPid, cc, pcrBase: step * 22_500));
            cc = (cc + 1) & 0x0F;

            // 约 1 秒处：预热阶段 TEI；约 6 秒处：预热之后的 TEI
            if (step == 4 || step == 24)
            {
                packets.Add(CreatePacket(damagedPid, 0, transportError: true));
            }
        }

        using var session = new TsLiveAnalysisSession("test", TsLiveAnalysisSession.StartupWarmupSeconds);
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.Equal(1, summary!.StartupAnomalies);
        Assert.Equal(0, summary.StartupContinuityGaps);
        Assert.Equal(0, summary.ContinuityErrors);
        Assert.Equal(1, summary.TransportErrors);
        Assert.Equal(1, summary.ErrorCount);
        Assert.Equal("error", summary.Verdict);
    }

    [Fact]
    public void LiveSession_HighBitrateStream_WarmupBoundaryWorks()
    {
        // ~40Mbps：PCR 每 40ms 一个，每个间隔填充约 1062 个空包。
        // 验证预热判定与包密度（码率）无关，且 5 秒边界两侧行为正确。
        const int videoPid = 0x0101;
        const int audioPid = 0x0102;
        const int nullPid = 0x1FFF;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                videoPid, (TsStreamTypes.H264, videoPid), (TsStreamTypes.Aac, audioPid))),
        };

        var videoCc = 0;
        var audioCc = 0;
        const int pcrIntervals = 150; // 150 × 40ms = 6 秒
        const int fillerPerInterval = 1062; // ≈ 40 Mbps
        for (var i = 0; i < pcrIntervals; i++)
        {
            var pcr = i * 3600L;
            packets.Add(CreatePacket(videoPid, videoCc++ & 0x0F, pcrBase: pcr));
            for (var n = 0; n < fillerPerInterval; n++)
            {
                packets.Add(CreatePacket(nullPid, 0));
            }

            // 0.48s（i=12）：预热内缺口；5.48s（i=137）：预热后缺口
            if (i == 12)
            {
                videoCc = (videoCc + 5) & 0x0F;
            }
            else if (i == 137)
            {
                videoCc = (videoCc + 7) & 0x0F;
            }

            packets.Add(CreatePesPacket(videoPid, videoCc++ & 0x0F, pcr));
            packets.Add(CreatePesPacket(audioPid, audioCc++ & 0x0F, pcr, 0xC0));
        }

        using var session = new TsLiveAnalysisSession("test", TsLiveAnalysisSession.StartupWarmupSeconds);
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.True(summary!.PacketCount > 150_000, $"PacketCount={summary.PacketCount}");
        Assert.Equal(1, summary.StartupContinuityGaps);
        Assert.Equal(1, summary.ContinuityErrors);
        Assert.DoesNotContain(summary.AnomalyEvents, line => line.Contains("音画漂移"));
    }

    [Fact]
    public async Task GapOnlyWarmup_UsesFirstWriteWallClockUntilPcrAndKeepsBufferedPacketClassification()
    {
        const int dataPid = 0x0102;
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("rtsp-live.ts", new TsStreamAnalyzeOptions
        {
            ContinuityWarmupSeconds = 0.01,
            StartupWarmupContinuityGapsOnly = true
        });

        // Not enough packets to acquire sync yet. The gap is received before the wall-clock boundary.
        analyzer.AppendOutput([.. CreatePacket(dataPid, 0), .. CreatePacket(dataPid, 2)]);
        await Task.Delay(100);
        analyzer.AppendOutput([.. CreatePacket(0x0101, 0, pcrBase: 900_000), .. CreatePacket(dataPid, 4)]);

        var result = analyzer.CompleteSession();

        Assert.Equal(1, result.StartupContinuityGaps);
        Assert.Equal(1, result.StartupAnomalies);
        Assert.Equal(1, result.Pids[dataPid].ContinuityErrors);
        var gap = Assert.Single(result.Events, item => item.Type == TsCheckEventType.ContinuityGap);
        Assert.Equal(3, gap.StartPacket);
    }

    [Theory]
    [InlineData(0.15, true)]
    [InlineData(0.10, false)]
    public void GapOnlyWarmup_UsesDeferredGapPacketTimeAtSettlement(double warmupSeconds, bool exemptGaps)
    {
        var packets = CreateCounterResetSegments(2);
        // Only PAT/PMT have reset. Advance the clock past both warmup durations without confirming the new segment.
        var crossingPcr = CreatePacket(0x0101, 7, pcrBase: 900_000 + 8 * 1_800);
        crossingPcr[3] = 0x27; // Adaptation-only: this packet does not affect payload continuity.
        crossingPcr[4] = 183;
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("rtsp-live.ts", new TsStreamAnalyzeOptions
        {
            ContinuityWarmupSeconds = warmupSeconds,
            StartupWarmupContinuityGapsOnly = true
        });
        analyzer.AppendOutput([.. packets.Take(31).SelectMany(packet => packet), .. crossingPcr]);

        var result = analyzer.CompleteSession();

        Assert.Equal(exemptGaps ? 2 : 0, result.StartupContinuityGaps);
        Assert.Equal(exemptGaps ? 2 : 0, result.StartupAnomalies);
        Assert.Equal(exemptGaps ? 0 : 2, result.Pids.Values.Sum(pid => pid.ContinuityErrors));
        Assert.Equal(exemptGaps ? 0 : 2, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SegmentCounterResetsWithContinuousClocksProduceWarnings(bool incremental)
    {
        var packets = CreateCounterResetSegments(3);
        var bytes = packets.SelectMany(packet => packet).ToArray();
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("segments.ts");
        var chunkSize = incremental ? 317 : bytes.Length;
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            analyzer.AppendOutput(bytes.AsSpan(offset, Math.Min(chunkSize, bytes.Length - offset)));
        }
        var result = analyzer.CompleteSession();

        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(2, result.WarningCount);
        Assert.Equal(2, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.Equal(0, result.Pids[0x0101].ErrorCount);
        Assert.True(result.Pids[0x0102].DuplicatePackets > 0);
        var warning = result.Events.First(item => item.Type == TsCheckEventType.SegmentContinuityReset);
        Assert.Equal(29, warning.StartPacket);
        Assert.Equal(29 * TsStreamAnalyzer.PacketSize, warning.FileOffset);
        Assert.Contains("0x0102: 0→0/1 @#32", (string)warning.MessageArguments[2]);
    }

    [Fact]
    public void LiveSession_FormatsSegmentResetWarning()
    {
        var packets = CreateCounterResetSegments(2);
        using var session = new TsLiveAnalysisSession("segments.ts");
        foreach (var packet in packets)
        {
            session.Append(packet);
        }

        var summary = session.Complete();

        Assert.NotNull(summary);
        Assert.Equal(0, summary!.ErrorCount);
        Assert.Contains(summary.AnomalyEvents, line =>
            line.Contains("疑似分片 CC 重置") && line.Contains("节目 1"));
    }

    [Fact]
    public void UnconfirmedSegmentResetIsReportedAtEndOrCancellation()
    {
        var packets = CreateCounterResetSegments(2);
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("partial-segment.ts");
        analyzer.AppendOutput(packets.Take(31).SelectMany(packet => packet).ToArray());
        var result = analyzer.CompleteSession();
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.Equal(2, Count(result, TsCheckEventType.ContinuityGap));
        Assert.Equal(29, result.Events.First(item => item.Type == TsCheckEventType.ContinuityGap).StartPacket);
    }

    [Fact]
    public void SegmentResetCandidateExpiresBeforeLateMediaStarts()
    {
        var packets = CreateCounterResetSegments(2);
        packets.InsertRange(31, Enumerable.Range(0, 8_193).Select(_ => CreatePacket(0x1FFF, 0)));
        var result = AnalyzeInMemory(packets);
        Assert.True(result.ErrorCount > 0);
        Assert.Equal(0, Count(result, TsCheckEventType.SegmentContinuityReset));
        Assert.True(Count(result, TsCheckEventType.ContinuityGap) >= 2);
    }

    [Fact]
    public void SegmentResetCountsStayConsistentWithoutDetailsAndWithoutSupportingChecks()
    {
        var packets = CreateCounterResetSegments(2);
        var summary = AnalyzeInMemory(packets, TsStreamAnalyzeFeatures.Default & ~TsStreamAnalyzeFeatures.DetailedEvents);
        Assert.Equal(0, summary.ErrorCount);
        Assert.Equal(1, summary.WarningCount);
        Assert.Empty(summary.Events);
        var withoutPesValidation = AnalyzeInMemory(packets,
            TsStreamAnalyzeFeatures.Default & ~TsStreamAnalyzeFeatures.PesSizeValidation);
        Assert.True(withoutPesValidation.ErrorCount > 0);
        Assert.Equal(0, Count(withoutPesValidation, TsCheckEventType.SegmentContinuityReset));
    }

    private static TsCheckResult AnalyzeInMemory(
        IEnumerable<byte[]> packets,
        TsStreamAnalyzeFeatures? features = null)
    {
        using var analyzer = new TsStreamAnalyzer();
        analyzer.BeginSession("memory.ts", new TsStreamAnalyzeOptions
        {
            Features = features ?? TsStreamAnalyzeFeatures.Default
        });
        analyzer.AppendOutput(packets.SelectMany(packet => packet).ToArray());
        return analyzer.CompleteSession();
    }

    private static List<byte[]> CreateCounterResetSegments(int count)
    {
        var packets = new List<byte[]>();
        var pat = BuildPatSection(0x1000);
        var pmt = BuildPmtSection(0x0101, (TsStreamTypes.H264, 0x0101), (TsStreamTypes.Aac, 0x0102));
        for (var segment = 0; segment < count; segment++)
        {
            packets.Add(CreatePsiPacket(0, 0, pat));
            packets.Add(CreatePsiPacket(0x1000, 0, pmt));
            var audioCounter = 0;
            for (var frame = 0; frame < 8; frame++)
            {
                if (frame == 4)
                {
                    packets.Add(CreatePsiPacket(0, 1, pat));
                    packets.Add(CreatePsiPacket(0x1000, 1, pmt));
                }
                var index = segment * 8 + frame;
                var dts = 900_000 + index * 1_800;
                var video = CreatePacket(0x0101, frame, pcrBase: dts);
                video[1] |= 0x40;
                var payload = video.AsSpan(12);
                CreatePesPacket(0x0101, frame, dts + 3_600).AsSpan(4, payload.Length).CopyTo(payload);
                var declared = payload.Length - 6;
                payload[4] = (byte)(declared >> 8);
                payload[5] = (byte)declared;
                payload[7] = 0xC0;
                payload[8] = 10;
                WritePts(payload.Slice(9, 5), dts + 3_600);
                payload[9] |= 0x30;
                WritePts(payload.Slice(14, 5), dts);
                payload[14] = (byte)((payload[14] & 15) | 0x10);
                packets.Add(video);

                // 每个音频 PES 两包，末帧三包，使下一片的 CC=0 与前一片末包相同。
                var audioPackets = frame == 7 ? 3 : 2;
                var audio = CreatePesPacket(0x0102, audioCounter++, 900_000 + index * 1_920, 0xC0);
                declared = audioPackets * 184 - 6;
                audio[8] = (byte)(declared >> 8);
                audio[9] = (byte)declared;
                packets.Add(audio);
                for (var continuation = 1; continuation < audioPackets; continuation++)
                    packets.Add(CreatePacket(0x0102, audioCounter++));
            }
        }
        return packets;
    }

    private static int Count(TsCheckResult result, TsCheckEventType type) => result.Events
        .Where(item => item.Type == type)
        .Sum(item => item.Occurrences);

    private static List<byte[]> BuildAvStream(
        int seconds,
        Func<int, long> videoJitter,
        Func<int, long> audioJitter)
    {
        const int videoPid = 0x0101;
        const int audioPid = 0x0102;
        var packets = new List<byte[]>
        {
            CreatePsiPacket(0x0000, 0, BuildPatSection(0x0100)),
            CreatePsiPacket(0x0100, 0, BuildPmtSection(
                videoPid,
                (TsStreamTypes.H264, videoPid),
                (TsStreamTypes.Aac, audioPid))),
        };

        var videoCc = 0;
        var audioCc = 0;
        for (var second = 0; second < seconds; second++)
        {
            var clock = second * 90_000L;
            // 真实码流的 PCR 间隔约几十毫秒，这里每 0.25 秒一个，避免触发 PCR 间隔告警
            for (var step = 0; step < 4; step++)
            {
                packets.Add(CreatePacket(videoPid, videoCc++ & 0x0F, pcrBase: clock + step * 22_500));
            }

            packets.Add(CreatePesPacket(videoPid, videoCc++ & 0x0F, clock + videoJitter(second)));
            packets.Add(CreatePesPacket(audioPid, audioCc++ & 0x0F, clock + audioJitter(second), 0xC0));
        }

        return packets;
    }

    private static byte[] CreatePacket(
        int pid,
        int continuityCounter,
        bool transportError = false,
        int adaptationControl = 1,
        long? pcrBase = null)
    {
        var packet = new byte[TsStreamAnalyzer.PacketSize];
        Array.Fill(packet, (byte)0x55);
        packet[0] = 0x47;
        packet[1] = (byte)((transportError ? 0x80 : 0) | ((pid >> 8) & 0x1F));
        packet[2] = (byte)pid;
        packet[3] = (byte)((adaptationControl << 4) | (continuityCounter & 0x0F));
        if (pcrBase is not { } pcr)
        {
            return packet;
        }

        packet[3] = (byte)(0x30 | (continuityCounter & 0x0F));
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

    private static byte[] AppendCrc(byte[] section)
    {
        uint crc = uint.MaxValue;
        foreach (var value in section)
        {
            crc = UpdateCrc(crc, value);
        }

        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static uint UpdateCrc(uint crc, byte value)
    {
        crc ^= (uint)value << 24;
        for (var bit = 0; bit < 8; bit++)
        {
            crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }

        return crc;
    }

    private static void WritePts(Span<byte> value, long pts)
    {
        value[0] = (byte)(0x21 | (((pts >> 30) & 0x07) << 1));
        value[1] = (byte)(pts >> 22);
        value[2] = (byte)(0x01 | (((pts >> 15) & 0x7F) << 1));
        value[3] = (byte)(pts >> 7);
        value[4] = (byte)(0x01 | ((pts & 0x7F) << 1));
    }
}
