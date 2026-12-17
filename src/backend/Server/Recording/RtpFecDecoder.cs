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
    private bool _activatedLogged;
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
            FecPacketsIgnored++;
            return true;
        }

        FecPacketsReceived++;
        if (!_activatedLogged)
        {
            _activatedLogged = true;
            Log.Information(
                "RTP FEC 已收到有效 FEC 包，开始尝试丢包恢复: 组 {Begin}-{End}，k={K}，m={M}，RTP长度={RtpLength}，FEC端口={FecPort}: {Url}",
                header.BeginSequence,
                header.EndSequence,
                header.K,
                header.M,
                header.RtpLength,
                _fecPort,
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
            group.FecReceivedCount++;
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
        Log.Information(
            "RTP FEC 统计: 收到有效 FEC 包 {FecPackets} 个，忽略无效包 {Ignored} 个，恢复尝试 {Attempts} 次，成功恢复 {Recovered} 个包，失败 {Failures} 次，FEC端口={FecPort}: {Url}",
            FecPacketsReceived,
            FecPacketsIgnored,
            RecoveryAttempts,
            RecoveredPackets,
            RecoveryFailures,
            _fecPort,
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
            endSequence,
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
            }
        }

        if (missing.Count == 0 || missing.Count > group.M ||
            received.Count + group.FecReceivedCount < group.K)
        {
            return false;
        }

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
        var fecIndices = new List<int>(missingCount);
        for (var i = 0; i < group.M && fecIndices.Count < missingCount; i++)
        {
            if (group.Parity[i] is not null)
            {
                fecIndices.Add(i);
            }
        }

        if (fecIndices.Count < missingCount)
        {
            RecoveryFailures++;
            return false;
        }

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
                payloadLength <= 0)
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
        Log.Debug(
            "RTP FEC 恢复成功: 组 {Begin}-{End}，恢复 {Count} 个包: {Url}",
            group.BeginSequence,
            group.EndSequence,
            decodedPayloads.Count,
            _url);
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
        ushort EndSequence,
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
        public int FecReceivedCount { get; set; }
        public Dictionary<long, byte[]> RecoveredPayloads { get; } = [];
    }
}
