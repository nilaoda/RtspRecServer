using RtspRecServer.Server.Recording.TsAnalysis;

namespace RtspRecServer.Server.Recording;

internal sealed class HlsPsiPrefixNormalizer
{
    public const int PacketSize = TsStreamAnalyzer.PacketSize;
    public const int InitialPreamblePacketCount = 3;
    public const int PreamblePacketCount = 2048;
    public const int PreambleBufferBytes = PacketSize * PreamblePacketCount;

    private const int RecentPsiPacketCount = 4;
    private const int MaxElementaryPids = 16;
    private StreamState? _lastState;
    private SegmentState? _segment;

    public bool CanNormalizePrefix => _segment is { AllowPrefixChange: true, PreviousState: { } previous } segment &&
                                            previous.Sequence + 1 == segment.Sequence && previous.IsUsableBaseline();

    public void BeginSegment(long sequence, bool allowPrefixChange)
    {
        if (_segment is not null)
        {
            throw new InvalidOperationException("An HLS segment is already being processed.");
        }

        _segment = new SegmentState(sequence, allowPrefixChange, _lastState, new StreamState(sequence));
    }

    public bool MayMatchPrefix(ReadOnlySpan<byte> data)
    {
        var segment = _segment ?? throw new InvalidOperationException("No HLS segment is active.");
        if (!CanNormalizePrefix || data.Length < 2 * PacketSize ||
            !TryGetRepeatedPrefix(data, segment.PreviousState!, out var pat, out var pmt))
        {
            return false;
        }

        var previous = segment.PreviousState!;
        return pat.ContinuityCounter != previous.LastPayloadCc[0] ||
               pmt.ContinuityCounter != previous.LastPayloadCc[previous.PmtPid!.Value];
    }

    public PreambleResult ProcessPreamble(ReadOnlySpan<byte> data, bool allowRepair = true)
    {
        var segment = _segment ?? throw new InvalidOperationException("No HLS segment is active.");
        if (segment.PreambleProcessed)
        {
            throw new InvalidOperationException("The HLS segment preamble was already processed.");
        }

        segment.PreambleProcessed = true;
        var changes = allowRepair && CanNormalizePrefix && data.Length % PacketSize == 0
            ? FindPrefixChanges(data, segment.PreviousState!)
            : [];
        var output = data.ToArray();
        foreach (var change in changes)
        {
            var headerOffset = change.PacketIndex * PacketSize + 3;
            output[headerOffset] = (byte)((output[headerOffset] & 0xF0) | change.PreviousCc);
        }

        if (changes.Count == 0)
        {
            TrackData(segment, output);
        }
        else
        {
            // 已输出的 CC 用于主链状态；近期表包必须保留源字节，不能把修正结果当作源端实见。
            for (var offset = 0; offset < 2 * PacketSize; offset += PacketSize)
            {
                ProcessPacket(segment.State, output.AsSpan(offset, PacketSize), data.Slice(offset, PacketSize));
            }
            TrackData(segment, output.AsSpan(2 * PacketSize));
        }
        return new PreambleResult(output, changes);
    }

    public void ProcessRemainder(ReadOnlySpan<byte> data)
    {
        var segment = _segment ?? throw new InvalidOperationException("No HLS segment is active.");
        if (!segment.PreambleProcessed)
        {
            throw new InvalidOperationException("Process the HLS segment preamble first.");
        }

        TrackData(segment, data);
    }

    public void CompleteSegment(long sourceBytes)
    {
        var segment = _segment ?? throw new InvalidOperationException("No HLS segment is active.");
        if (sourceBytes % PacketSize != 0 || segment.CarryLength != 0)
        {
            segment.State.Reliable = false;
        }

        _lastState = segment.State;
        _segment = null;
    }

    public void AbortSegment()
    {
        _segment = null;
    }

    private static void TrackData(SegmentState segment, ReadOnlySpan<byte> data)
    {
        if (segment.CarryLength > 0)
        {
            var take = Math.Min(PacketSize - segment.CarryLength, data.Length);
            data[..take].CopyTo(segment.Carry.AsSpan(segment.CarryLength));
            segment.CarryLength += take;
            data = data[take..];
            if (segment.CarryLength == PacketSize)
            {
                ProcessPacket(segment.State, segment.Carry);
                segment.CarryLength = 0;
            }
        }

        while (data.Length >= PacketSize)
        {
            ProcessPacket(segment.State, data[..PacketSize]);
            data = data[PacketSize..];
        }

        if (!data.IsEmpty)
        {
            data.CopyTo(segment.Carry);
            segment.CarryLength = data.Length;
        }
    }

    private static void ProcessPacket(StreamState state, ReadOnlySpan<byte> packet) => ProcessPacket(state, packet, packet);

    private static void ProcessPacket(StreamState state, ReadOnlySpan<byte> packet, ReadOnlySpan<byte> sourcePacket)
    {
        var info = TsPacketParser.Parse(packet);
        if (!info.IsValid)
        {
            state.Reliable = false;
            return;
        }

        if (info.TransportError || info.ScramblingControl != 0 || info.Discontinuity)
        {
            state.Reliable = false;
        }

        if (info.HasPayload)
        {
            state.LastPayloadCc[info.Pid] = info.ContinuityCounter;
        }

        if (!info.HasPayload || (info.Pid != 0 && info.Pid != state.PmtPid))
        {
            return;
        }

        if (!TryReadSingleSection(packet, info, out var section) ||
            !TsDvbTimeTableParser.HasValidMpegCrc(section))
        {
            state.Reliable = false;
            return;
        }

        if (info.Pid == 0)
        {
            if (!TryParsePat(section, out var programNumber, out var pmtPid) ||
                (state.PmtPid is { } existing && existing != pmtPid) ||
                (state.ProgramNumber is { } existingProgram && existingProgram != programNumber))
            {
                state.Reliable = false;
                return;
            }

            state.ProgramNumber = programNumber;
            state.PmtPid = pmtPid;
        }
        else
        {
            if (state.ProgramNumber is not { } programNumber ||
                !TryParsePmt(section, info.Pid, programNumber, out var elementaryPids) ||
                (state.ElementaryPids.Count > 0 && !state.ElementaryPids.SetEquals(elementaryPids)))
            {
                state.Reliable = false;
                return;
            }

            state.ElementaryPids = elementaryPids;
        }

        if (state.LastPsiPackets.TryGetValue(info.Pid, out var previousPacket) &&
            !MatchesIgnoringCc(packet, previousPacket))
        {
            state.Reliable = false;
            return;
        }

        state.RememberPsiPacket(info.Pid, packet, sourcePacket);
    }

    private static IReadOnlyList<PrefixChange> FindPrefixChanges(ReadOnlySpan<byte> data, StreamState previous)
    {
        if (!TryGetRepeatedPrefix(data, previous, out var pat, out var pmt))
        {
            return [];
        }

        var pmtPid = previous.PmtPid!.Value;
        var tablePids = new[] { 0, pmtPid };
        var lastTableCc = tablePids.ToDictionary(pid => pid, pid => previous.LastPayloadCc[pid]);
        var lastElementaryCc = previous.ElementaryPids.ToDictionary(pid => pid, pid => previous.LastPayloadCc[pid]);
        var seenMainTables = new HashSet<int>();
        var seenElementaryPids = new HashSet<int>();

        for (var offset = 2 * PacketSize; offset < data.Length; offset += PacketSize)
        {
            var packet = data.Slice(offset, PacketSize);
            var info = TsPacketParser.Parse(packet);
            if (!info.IsValid || info.TransportError || info.ScramblingControl != 0 || info.Discontinuity)
            {
                return [];
            }

            if (!info.HasPayload)
            {
                continue;
            }

            if (lastTableCc.TryGetValue(info.Pid, out var tableCc))
            {
                if (!MatchesIgnoringCc(packet, previous.LastPsiPackets[info.Pid]) ||
                    info.ContinuityCounter != ((tableCc + 1) & 0x0F))
                {
                    return [];
                }

                lastTableCc[info.Pid] = info.ContinuityCounter;
                seenMainTables.Add(info.Pid);
            }
            else if (lastElementaryCc.TryGetValue(info.Pid, out var elementaryCc))
            {
                if (info.ContinuityCounter != ((elementaryCc + 1) & 0x0F))
                {
                    return [];
                }

                lastElementaryCc[info.Pid] = info.ContinuityCounter;
                seenElementaryPids.Add(info.Pid);
            }
        }

        if (seenMainTables.Count != tablePids.Length || !seenElementaryPids.SetEquals(previous.ElementaryPids))
        {
            return [];
        }

        var changes = new List<PrefixChange>(2);
        AddChangeIfNeeded(changes, 0, previous.LastPayloadCc[0], pat.ContinuityCounter, 0);
        AddChangeIfNeeded(changes, pmtPid, previous.LastPayloadCc[pmtPid], pmt.ContinuityCounter, 1);
        return changes;
    }

    private static void AddChangeIfNeeded(List<PrefixChange> changes, int pid, int previousCc, int actualCc, int packetIndex)
    {
        if (previousCc != actualCc)
        {
            changes.Add(new PrefixChange(pid, previousCc, actualCc, packetIndex));
        }
    }

    private static bool TryGetRepeatedPrefix(
        ReadOnlySpan<byte> data,
        StreamState previous,
        out TsPacketInfo pat,
        out TsPacketInfo pmt)
    {
        pat = default;
        pmt = default;
        if (!previous.IsUsableBaseline() || data.Length < 2 * PacketSize)
        {
            return false;
        }

        var patPacket = data[..PacketSize];
        var pmtPacket = data.Slice(PacketSize, PacketSize);
        pat = TsPacketParser.Parse(patPacket);
        pmt = TsPacketParser.Parse(pmtPacket);
        var pmtPid = previous.PmtPid!.Value;
        return IsKnownRepeatedPsi(patPacket, pat, 0, previous) &&
               IsKnownRepeatedPsi(pmtPacket, pmt, pmtPid, previous);
    }

    private static bool IsKnownRepeatedPsi(ReadOnlySpan<byte> packet, TsPacketInfo info, int pid, StreamState previous)
    {
        if (!info.IsValid || info.Pid != pid || info.TransportError || info.ScramblingControl != 0 ||
            info.Discontinuity || !info.HasPayload ||
            !previous.LastPsiPackets.TryGetValue(pid, out var lastPacket) ||
            !previous.LastPayloadCc.TryGetValue(pid, out var lastCc) ||
            info.ContinuityCounter == ((lastCc + 1) & 0x0F) ||
            !MatchesIgnoringCc(packet, lastPacket) ||
            !previous.RecentPsiPackets.TryGetValue(pid, out var recentPackets))
        {
            return false;
        }

        foreach (var recent in recentPackets)
        {
            if (packet.SequenceEqual(recent))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesIgnoringCc(ReadOnlySpan<byte> packet, ReadOnlySpan<byte> previous) =>
        packet.Length == PacketSize && previous.Length == PacketSize &&
        packet[..3].SequenceEqual(previous[..3]) &&
        (packet[3] & 0xF0) == (previous[3] & 0xF0) &&
        packet[4..].SequenceEqual(previous[4..]);

    private static bool TryReadSingleSection(
        ReadOnlySpan<byte> packet,
        TsPacketInfo info,
        out ReadOnlySpan<byte> section)
    {
        section = default;
        if (info.AdaptationControl != 1 || !info.PayloadStart || packet[info.PayloadOffset] != 0)
        {
            return false;
        }

        var payload = packet[info.PayloadOffset..];
        const int sectionOffset = 1;
        if (sectionOffset + 3 > payload.Length)
        {
            return false;
        }

        var sectionLength = 3 + ((payload[sectionOffset + 1] & 0x0F) << 8) + payload[sectionOffset + 2];
        if (sectionLength < 8 || sectionOffset + sectionLength > payload.Length)
        {
            return false;
        }

        foreach (var value in payload[(sectionOffset + sectionLength)..])
        {
            if (value != 0xFF)
            {
                return false;
            }
        }

        section = payload.Slice(sectionOffset, sectionLength);
        return true;
    }

    private static bool TryParsePat(ReadOnlySpan<byte> section, out int programNumber, out int pmtPid)
    {
        programNumber = -1;
        pmtPid = -1;
        if (section.Length < 16 || section[0] != 0x00 || !HasCurrentSingleSectionSyntax(section))
        {
            return false;
        }

        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var end = section.Length - 4;
        if (sectionLength + 3 != section.Length || end < 8 || (end - 8) % 4 != 0)
        {
            return false;
        }

        var networkPid = -1;
        for (var offset = 8; offset + 4 <= end; offset += 4)
        {
            var program = (section[offset] << 8) | section[offset + 1];
            var pid = ((section[offset + 2] & 0x1F) << 8) | section[offset + 3];
            if (pid < 0x10 || pid == 0x1FFF || (section[offset + 2] & 0xE0) != 0xE0)
            {
                return false;
            }
            if (program == 0)
            {
                if (networkPid >= 0 || pid == pmtPid)
                {
                    return false;
                }
                networkPid = pid;
                continue;
            }

            if (pmtPid >= 0 || pid == networkPid)
            {
                return false;
            }
            programNumber = program;
            pmtPid = pid;
        }

        return pmtPid >= 0;
    }

    private static bool TryParsePmt(ReadOnlySpan<byte> section, int pmtPid, int programNumber, out HashSet<int> elementaryPids)
    {
        elementaryPids = [];
        if (section.Length < 16 || section[0] != 0x02 || !HasCurrentSingleSectionSyntax(section) ||
            ((section[3] << 8) | section[4]) != programNumber)
        {
            return false;
        }

        var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
        var end = section.Length - 4;
        if (sectionLength + 3 != section.Length || end < 12 ||
            (section[8] & 0xE0) != 0xE0 || (section[10] & 0xF0) != 0xF0)
        {
            return false;
        }

        var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
        var offset = 12 + programInfoLength;
        if (offset > end || !HasValidDescriptors(section.Slice(12, programInfoLength)))
        {
            return false;
        }

        while (offset + 5 <= end)
        {
            var streamType = section[offset];
            var elementaryPid = ((section[offset + 1] & 0x1F) << 8) | section[offset + 2];
            var infoLength = ((section[offset + 3] & 0x0F) << 8) | section[offset + 4];
            if (offset + 5 + infoLength > end || streamType == 0 || elementaryPid < 0x10 ||
                elementaryPid == 0x1FFF || elementaryPid == pmtPid ||
                (section[offset + 1] & 0xE0) != 0xE0 || (section[offset + 3] & 0xF0) != 0xF0 ||
                !HasValidDescriptors(section.Slice(offset + 5, infoLength)) ||
                !elementaryPids.Add(elementaryPid) || elementaryPids.Count > MaxElementaryPids)
            {
                return false;
            }

            offset += 5 + infoLength;
        }

        return offset == end && elementaryPids.Count > 0;
    }

    private static bool HasValidDescriptors(ReadOnlySpan<byte> descriptors)
    {
        var offset = 0;
        while (offset < descriptors.Length)
        {
            if (offset + 2 > descriptors.Length || offset + 2 + descriptors[offset + 1] > descriptors.Length)
            {
                return false;
            }
            var tag = descriptors[offset];
            var length = descriptors[offset + 1];
            switch (tag)
            {
                case 0x05 when length >= 4: // registration_descriptor
                case 0x0A when length > 0 && length % 4 == 0: // ISO 639 language
                case 0x52 when length == 1: // stream identifier
                    break;
                case 0x6A when length > 0: // DVB AC-3 descriptor
                    var flags = descriptors[offset + 2] >> 4;
                    var requiredLength = 1 + System.Numerics.BitOperations.PopCount((uint)flags);
                    if (length < requiredLength)
                    {
                        return false;
                    }
                    break;
                default:
                    return false;
            }
            offset += 2 + length;
        }
        return true;
    }

    private static bool HasCurrentSingleSectionSyntax(ReadOnlySpan<byte> section) =>
        (section[1] & 0xF0) == 0xB0 && (section[5] & 0xC1) == 0xC1 &&
        section[6] == 0 && section[7] == 0;

    internal readonly record struct PrefixChange(
        int Pid,
        int PreviousCc,
        int ActualCc,
        int PacketIndex);

    internal sealed record PreambleResult(byte[] Bytes, IReadOnlyList<PrefixChange> Changes);

    private sealed class SegmentState(long sequence, bool allowPrefixChange, StreamState? previousState, StreamState state)
    {
        public long Sequence { get; } = sequence;
        public bool AllowPrefixChange { get; } = allowPrefixChange;
        public StreamState? PreviousState { get; } = previousState;
        public StreamState State { get; } = state;
        public bool PreambleProcessed { get; set; }
        public byte[] Carry { get; } = new byte[PacketSize];
        public int CarryLength { get; set; }
    }

    private sealed class StreamState(long sequence)
    {
        public long Sequence { get; } = sequence;
        public bool Reliable { get; set; } = true;
        public int? ProgramNumber { get; set; }
        public int? PmtPid { get; set; }
        public HashSet<int> ElementaryPids { get; set; } = [];
        public Dictionary<int, int> LastPayloadCc { get; } = [];
        public Dictionary<int, byte[]> LastPsiPackets { get; } = [];
        public Dictionary<int, List<byte[]>> RecentPsiPackets { get; } = [];

        public bool IsUsableBaseline() => Reliable && PmtPid is { } pmtPid && ElementaryPids.Count > 0 &&
                                          LastPsiPackets.ContainsKey(0) && LastPsiPackets.ContainsKey(pmtPid) &&
                                          LastPayloadCc.ContainsKey(0) && LastPayloadCc.ContainsKey(pmtPid) &&
                                          ElementaryPids.All(LastPayloadCc.ContainsKey);

        public void RememberPsiPacket(int pid, ReadOnlySpan<byte> packet, ReadOnlySpan<byte> sourcePacket)
        {
            var copy = packet.ToArray();
            LastPsiPackets[pid] = copy;
            if (!RecentPsiPackets.TryGetValue(pid, out var recent))
            {
                recent = [];
                RecentPsiPackets[pid] = recent;
            }
            recent.Add(packet.SequenceEqual(sourcePacket) ? copy : sourcePacket.ToArray());
            if (recent.Count > RecentPsiPacketCount)
            {
                recent.RemoveAt(0);
            }
        }
    }
}
