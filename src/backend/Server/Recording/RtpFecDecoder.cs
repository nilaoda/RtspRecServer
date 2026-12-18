using System.Buffers.Binary;
using Serilog;

namespace RtspRecServer.Server.Recording;

internal static class RtpFecPacket
{
    private const byte PayloadType1 = 127;
    private const byte PayloadType2 = 97;

    public static bool IsFecPacket(ReadOnlySpan<byte> packet) =>
        packet.Length >= 12 &&
        (packet[0] >> 6) == 2 &&
        (packet[1] & 0x7F) is PayloadType1 or PayloadType2;
}

// 参考 rtp2httpd/rtp_fec.c：FEC 包使用独立的 RTP 负载类型和 12 字节组头，
// 原始 RTP 包按组计算 Reed-Solomon 冗余；丢失包只有在同组数据包和冗余包足够时才尝试恢复。
internal sealed class RtpFecDecoder : IDisposable
{
    private const int MaxGroups = 32;
    private const int MaxDataPackets = 255;
    private const int MaxFecPackets = 32;
    private const int MaxRtpLength = 4096;
    private const int FecHeaderLength = 12;

    private readonly int _fecPort;
    private readonly string _url;
    private readonly List<FecGroup> _groups = [];
    private bool _disposed;

    public RtpFecDecoder(int fecPort, string url)
    {
        _fecPort = fecPort;
        _url = url;
    }

    public long FecPacketsReceived { get; private set; }
    public long FecPacketsIgnored { get; private set; }
    public long RecoveryAttempts { get; private set; }
    public long RecoveryFailures { get; private set; }
    public long RecoveredPackets { get; private set; }
    public int ActiveGroups => _groups.Count;

    // 返回值表示包是否是有效的 FEC 包；调用方据此在混合端口模式下跳过普通媒体解析。
    public bool ProcessPacket(ReadOnlySpan<byte> packet, long? referenceSequence, long? baseSequence)
    {
        if (_disposed || !RtpFecPacket.IsFecPacket(packet))
        {
            return false;
        }

        if (!TryParsePacket(packet, out var header))
        {
            // 混合端口的正常媒体也可能使用动态负载类型 97 或 127。
            if (!RtpPayloadParser.TryGetRtpPayloadSegment(packet, out var offset, out var length) ||
                !MpegTsValidator.LooksLikeMpegTs(packet.Slice(offset, length)))
            {
                FecPacketsIgnored++;
            }
            return false;
        }

        FecPacketsReceived++;
        if (FecPacketsReceived == 1)
        {
            Log.Information(
                "RTP FEC 已激活: 端口 {FecPort}，k={K}，m={M}，RTP 长度 {RtpLength}: {Url}",
                _fecPort,
                header.K,
                header.M,
                header.RtpLength,
                _url);
        }

        var beginSequence = referenceSequence.HasValue
            ? ExtendSequence(header.BeginSequence, referenceSequence.Value)
            : header.BeginSequence;
        var endSequence = beginSequence + header.K - 1;
        if (baseSequence.HasValue && endSequence < baseSequence.Value)
        {
            return true;
        }

        var group = FindGroup(beginSequence, endSequence);
        if (group is null)
        {
            if (_groups.Count >= MaxGroups)
            {
                var oldest = 0;
                for (var i = 1; i < _groups.Count; i++)
                {
                    if (_groups[i].BeginSequence < _groups[oldest].BeginSequence)
                    {
                        oldest = i;
                    }
                }

                _groups.RemoveAt(oldest);
            }

            group = new FecGroup(beginSequence, endSequence, header.K, header.M, header.RtpLength);
            _groups.Add(group);
        }
        else if (group.K != header.K || group.M != header.M || group.RtpLength != header.RtpLength)
        {
            FecPacketsIgnored++;
            return true;
        }

        if (group.Parity[header.RedundancyIndex] is null)
        {
            var parity = new byte[header.RtpLength];
            packet.Slice(header.ParityOffset, header.RtpLength).CopyTo(parity);
            group.Parity[header.RedundancyIndex] = parity;
            // 后续重试优先使用新到的校验包，避免一直选中同一条损坏的校验方程。
            group.ParityIndices.Insert(0, header.RedundancyIndex);
            group.LastAttemptMissing = null;
        }

        return true;
    }

    public bool TryRecover(long sequence, Func<long, ReadOnlyMemory<byte>?> getRtpPacket, out byte[] payload)
    {
        payload = [];
        if (_disposed)
        {
            return false;
        }

        var group = FindGroup(sequence);
        if (group is null)
        {
            return false;
        }

        if (group.RecoveredPayloads.TryGetValue(sequence, out var cached))
        {
            payload = cached;
            return true;
        }

        if (!TryDecodeGroup(group, getRtpPacket) ||
            !group.RecoveredPayloads.TryGetValue(sequence, out var recovered))
        {
            return false;
        }

        payload = recovered;
        return true;
    }

    public long NextGroupStart(long sequence, long limit)
    {
        foreach (var group in _groups)
        {
            if (group.BeginSequence > sequence && group.BeginSequence < limit)
            {
                limit = group.BeginSequence;
            }
        }

        return limit;
    }

    public void ReleaseExpired(long baseSequence)
    {
        for (var i = _groups.Count - 1; i >= 0; i--)
        {
            if (_groups[i].EndSequence < baseSequence)
            {
                _groups.RemoveAt(i);
            }
        }
    }

    public void Reset()
    {
        if (_disposed)
        {
            return;
        }

        _groups.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _groups.Clear();
        if (RecoveryAttempts == 0 && FecPacketsIgnored == 0)
        {
            return;
        }

        Log.Information(
            "RTP FEC 统计: 端口 {FecPort}，收到 {FecPackets}，忽略 {Ignored}，尝试解码 {Attempts} 次，失败 {Failures} 次，解码出 {Recovered} 个包: {Url}",
            _fecPort,
            FecPacketsReceived,
            FecPacketsIgnored,
            RecoveryAttempts,
            RecoveryFailures,
            RecoveredPackets,
            _url);
    }

    private bool TryParsePacket(ReadOnlySpan<byte> packet, out FecPacketHeader header)
    {
        header = default;
        if (packet.Length < 12 + FecHeaderLength || (packet[0] >> 6) != 2 ||
            !RtpPayloadParser.TryGetRtpHeaderLength(packet, out var rtpHeaderLength) ||
            rtpHeaderLength + FecHeaderLength > packet.Length)
        {
            return false;
        }

        var offset = rtpHeaderLength;
        var beginSequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
        var endSequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
        var redundancyCount = packet[offset + 4];
        var redundancyIndex = packet[offset + 5];
        var fecLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 6, 2));
        var rtpLength = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 8, 2));
        var k = (short)(endSequence - beginSequence) + 1;
        if (k is <= 0 or > MaxDataPackets || redundancyCount is <= 0 or > MaxFecPackets ||
            k + redundancyCount > 255 || redundancyIndex >= redundancyCount ||
            rtpLength is < 12 or > MaxRtpLength || fecLength < rtpLength ||
            offset + FecHeaderLength + fecLength > packet.Length)
        {
            return false;
        }

        header = new FecPacketHeader(
            beginSequence,
            k,
            redundancyCount,
            redundancyIndex,
            offset + FecHeaderLength,
            rtpLength);
        return true;
    }

    private bool TryDecodeGroup(FecGroup group, Func<long, ReadOnlyMemory<byte>?> getRtpPacket)
    {
        // 已知数据包直接用引用参与计算，只有真正缺失的包才进入待求解集合。
        var received = new List<(int Index, ReadOnlyMemory<byte> Packet)>(group.K);
        var missing = new List<int>();
        for (var i = 0; i < group.K; i++)
        {
            var historyPacket = getRtpPacket(group.BeginSequence + i);
            if (historyPacket is { } packet && packet.Length > 0)
            {
                received.Add((i, packet));
            }
            else
            {
                missing.Add(i);
                if (missing.Count > group.ParityIndices.Count)
                {
                    return false;
                }
            }
        }

        // 组外的媒体包也会触发重排，缺包和校验包均未变化时无需重复求解。
        if (missing.Count == 0 || (group.LastAttemptMissing is not null && group.LastAttemptMissing.SequenceEqual(missing)))
        {
            return false;
        }

        group.LastAttemptMissing = missing;
        RecoveryAttempts++;
        var generator = RsFecGenerator.Get(group.K, group.M);
        if (generator is null)
        {
            RecoveryFailures++;
            return false;
        }

        // 收到数据包对应的方程是单位向量，消去这些已知项后只需对缺失包做 l×l 求逆。
        // 相比直接构造 k×k 方程组，常见少量丢包时矩阵运算从 k^3 降到 l^3。
        var missingCount = missing.Count;
        var fecIndices = group.ParityIndices;
        var equations = new byte[missingCount][];
        for (var row = 0; row < missingCount; row++)
        {
            var generatorRow = generator.Rows[fecIndices[row]];
            var equation = new byte[missingCount];
            for (var col = 0; col < missingCount; col++)
            {
                equation[col] = generatorRow[missing[col]];
            }

            equations[row] = equation;
        }

        var inverse = RsFecGenerator.Invert(equations);
        if (inverse is null)
        {
            RecoveryFailures++;
            return false;
        }

        // 先计算每个已收到的 FEC 校验方程减去已知数据贡献后的目标向量。
        var adjustedParity = new byte[missingCount][];
        for (var row = 0; row < missingCount; row++)
        {
            var parity = group.Parity[fecIndices[row]]!;
            var target = new byte[group.RtpLength];
            parity.CopyTo(target, 0);
            var generatorRow = generator.Rows[fecIndices[row]];
            foreach (var (index, packet) in received)
            {
                var coefficient = generatorRow[index];
                if (coefficient != 0 && packet.Length > 0)
                {
                    RsFecGenerator.XorMultiply(packet.Span, coefficient, target);
                }
            }

            adjustedParity[row] = target;
        }

        var decodedPayloads = new List<(int Index, byte[] Payload)>(missingCount);
        for (var missingColumn = 0; missingColumn < missingCount; missingColumn++)
        {
            var missingIndex = missing[missingColumn];
            var coefficients = inverse[missingColumn];
            var recovered = new byte[group.RtpLength];
            for (var row = 0; row < missingCount; row++)
            {
                var coefficient = coefficients[row];
                if (coefficient != 0)
                {
                    RsFecGenerator.XorMultiply(adjustedParity[row], coefficient, recovered);
                }
            }

            var expectedSequence = (ushort)(group.BeginSequence + missingIndex);
            if (recovered.Length < 12 || (recovered[0] >> 6) != 2 ||
                BinaryPrimitives.ReadUInt16BigEndian(recovered.AsSpan(2, 2)) != expectedSequence ||
                !RtpPayloadParser.TryGetRtpPayloadSegment(recovered, out var payloadOffset, out var payloadLength) ||
                !MpegTsValidator.LooksLikeMpegTs(recovered.AsSpan(payloadOffset, payloadLength)))
            {
                RecoveryFailures++;
                return false;
            }

            decodedPayloads.Add((missingIndex, recovered.AsSpan(payloadOffset, payloadLength).ToArray()));
        }

        foreach (var (index, payload) in decodedPayloads)
        {
            group.RecoveredPayloads[group.BeginSequence + index] = payload;
        }

        RecoveredPackets += decodedPayloads.Count;
        return true;
    }

    private FecGroup? FindGroup(long beginSequence, long endSequence)
    {
        foreach (var group in _groups)
        {
            if (group.BeginSequence == beginSequence && group.EndSequence == endSequence)
            {
                return group;
            }
        }

        return null;
    }

    private FecGroup? FindGroup(long sequence)
    {
        foreach (var group in _groups)
        {
            if (sequence >= group.BeginSequence && sequence <= group.EndSequence)
            {
                return group;
            }
        }

        return null;
    }

    private static long ExtendSequence(ushort sequence, long reference)
    {
        var referenceLow = (ushort)(reference & 0xFFFF);
        var difference = (int)sequence - referenceLow;
        if (difference < -32768)
        {
            difference += 65536;
        }
        else if (difference > 32767)
        {
            difference -= 65536;
        }

        return reference + difference;
    }

    private readonly record struct FecPacketHeader(
        ushort BeginSequence,
        int K,
        int M,
        int RedundancyIndex,
        int ParityOffset,
        int RtpLength);

    private sealed class FecGroup(long beginSequence, long endSequence, int k, int m, int rtpLength)
    {
        public long BeginSequence { get; } = beginSequence;
        public long EndSequence { get; } = endSequence;
        public int K { get; } = k;
        public int M { get; } = m;
        public int RtpLength { get; } = rtpLength;
        public byte[]?[] Parity { get; } = new byte[]?[m];
        public List<int> ParityIndices { get; } = new(m);
        public List<int>? LastAttemptMissing { get; set; }
        public Dictionary<long, byte[]> RecoveredPayloads { get; } = [];
    }
}
