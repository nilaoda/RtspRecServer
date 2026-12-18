using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording.TsAnalysis;

public sealed partial class TsStreamAnalyzer
{
    private SignalWindow _signal;

    private struct SignalWindow
    {
        public long LastMediaPacket;
        public long LastNullCount;
        public long ResumePacket;
        public long GapPackets;
        public long NullPackets;
        public long FirstGapAfterResume;
        public long AnchorPacket;
        public long AnchorPcr;
        public double BaselineRate;
        public double PacketsPerMs;
        public long ConfirmFrom;
        public long ConfirmUntil;
        public UpstreamSignalAnomaly? Candidate;
    }

    private void ObserveMediaPacket()
    {
        // 只记相邻音视频负载间的空包差值，允许期间穿插少量节目表。
        var nullCount = _pidStateLookup[0x1FFF]?.Summary.PacketCount ?? 0;
        var gap = _packetIndex - _signal.LastMediaPacket - 1;
        if (_signal.LastMediaPacket > 0 && gap > _signal.GapPackets && gap >= 100 &&
            (nullCount - _signal.LastNullCount) >= gap * 0.98)
        {
            _signal.ResumePacket = _packetIndex;
            _signal.FirstGapAfterResume = 0;
            _signal.GapPackets = gap;
            _signal.NullPackets = nullCount - _signal.LastNullCount;
        }
        _signal.LastMediaPacket = _packetIndex;
        _signal.LastNullCount = nullCount;
    }

    private void ObserveSignalClock(PidState state, long pcr)
    {
        if (state.LastPcrPacketIndex < 0 || pcr <= state.LastPcr90k)
        {
            _signal = default;
            return;
        }

        // 中断期间也可能持续收到仅携带 PCR 的包。保留最后一个音视频包之前或
        // 同包的 PCR，按覆盖整段空包的时钟跨度核对传输速率。
        var startPacket = _signal.GapPackets > 0
            ? _signal.ResumePacket - _signal.GapPackets
            : _signal.LastMediaPacket + 1;
        if (state.LastPcrPacketIndex < startPacket)
        {
            _signal.AnchorPacket = state.LastPcrPacketIndex;
            _signal.AnchorPcr = state.LastPcr90k;
            _signal.BaselineRate = _signal.PacketsPerMs;
        }
        _signal.PacketsPerMs = (_packetIndex - state.LastPcrPacketIndex) * 90.0 / (pcr - state.LastPcr90k);
        if (_signal.GapPackets == 0)
            return;

        var elapsedMs = (pcr - _signal.AnchorPcr) / 90.0;
        var rate = (_packetIndex - _signal.AnchorPacket) / elapsedMs;
        var durationMs = _signal.GapPackets / rate;
        if (durationMs >= 150 && elapsedMs <= 1000 &&
            Math.Abs(rate - _signal.BaselineRate) <= rate * 0.05)
        {
            var startTime = ptsToSeconds(_signal.AnchorPcr) +
                            (startPacket - _signal.AnchorPacket) / rate / 1000;
            _signal.Candidate = new UpstreamSignalAnomaly((_result.UpstreamSignal?.Count ?? 0) + 1,
                startTime, (int)Math.Round(durationMs), _signal.NullPackets);
            // 第一个恢复的音视频包可能本身携带 PCR，CC 检查会稍后才运行。
            _signal.ConfirmFrom = _signal.ResumePacket;
            _signal.ConfirmUntil = _signal.ResumePacket + (long)(rate * 100);
            ConfirmSignalAnomaly(_signal.FirstGapAfterResume);
        }
        _signal.GapPackets = 0;
    }

    private void ObserveMediaGap(long packetIndex)
    {
        if (_signal.GapPackets > 0 && _signal.FirstGapAfterResume == 0 && packetIndex >= _signal.ResumePacket)
            _signal.FirstGapAfterResume = packetIndex;
        ConfirmSignalAnomaly(packetIndex);
    }

    private void ConfirmSignalAnomaly(long packetIndex)
    {
        if (_signal.Candidate is null || packetIndex < _signal.ConfirmFrom)
            return;

        if (packetIndex <= _signal.ConfirmUntil)
            _result.UpstreamSignal = _signal.Candidate;
        _signal.Candidate = null;
    }
}
