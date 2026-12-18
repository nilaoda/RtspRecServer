using System.Buffers.Binary;
using System.Diagnostics;
using RtspRecServer.Server.Recording;

namespace RtspRecServer.Tests.Recording;

public class RtpFecDecoderTests
{
    [Fact]
    public void RecoversLostPacketsWithHardcodedK100M5Matrix()
    {
        const int k = 100;
        const int m = 5;
        var media = CreateMediaPackets(k, 100);
        var fecPackets = EncodeFecPackets(media, 100, k, m, payloadType: 127);
        var generator = RsFecGenerator.Get(k, m) ?? throw new InvalidOperationException("测试矩阵不可用");
        var generatorRows = generator.Rows.Select(row => row.ToArray()).ToArray();
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");

        foreach (var fecPacket in fecPackets)
        {
            decoder.ProcessPacket(fecPacket, referenceSequence: null, baseSequence: null);
        }

        var packets = media.Select((packet, index) => (Sequence: (long)(100 + index), Packet: packet))
            .Where(item => item.Sequence is not (100 or 137 or 199))
            .ToDictionary(item => item.Sequence, item => item.Packet);

        foreach (var missing in new long[] { 100, 137, 199 })
        {
            Assert.True(decoder.TryRecover(missing, sequence =>
                packets.TryGetValue(sequence, out var packet) ? packet : null, out var payload));
            Assert.Equal(media[(int)(missing - 100)].AsSpan(12).ToArray(), payload);
        }

        Assert.Equal(3, decoder.RecoveredPackets);
        Assert.Equal(1, decoder.ActiveGroups);
        for (var row = 0; row < generatorRows.Length; row++)
        {
            Assert.Equal(generatorRows[row], generator.Rows[row]);
        }
    }

    [Fact]
    public void XorMultiplyMatchesScalarTable()
    {
        var random = new Random(20261218);
        foreach (var length in new[] { 15, 16, 32, 48, 257 })
        {
            var source = new byte[length];
            var target = new byte[length];
            random.NextBytes(source);
            random.NextBytes(target);
            foreach (var coefficient in Enumerable.Range(0, 256))
            {
                var expected = target.ToArray();
                for (var i = 0; i < length; i++)
                {
                    expected[i] ^= RsFecGenerator.Multiply((byte)coefficient, source[i]);
                }

                var actual = target.ToArray();
                RsFecGenerator.XorMultiply(source, coefficient, actual);
                Assert.Equal(expected, actual);
            }
        }
    }

    [Fact]
    public void RecoversPacketsAcrossSequenceWrapWithGeneralMatrix()
    {
        const int k = 17;
        const int m = 3;
        const ushort begin = 65530;
        var media = CreateMediaPackets(k, begin);
        var fecPackets = EncodeFecPackets(media, begin, k, m, payloadType: 97);
        using var decoder = new RtpFecDecoder(8003, "rtp://239.1.1.1:8000?fec=8003");

        foreach (var fecPacket in fecPackets)
        {
            decoder.ProcessPacket(fecPacket, referenceSequence: null, baseSequence: null);
        }

        var packets = media.Select((packet, index) => (Sequence: 65530L + index, Packet: packet))
            .Where(item => item.Sequence != 65542)
            .ToDictionary(item => item.Sequence, item => item.Packet);

        Assert.True(decoder.TryRecover(65542, sequence =>
            packets.TryGetValue(sequence, out var packet) ? packet : null, out var payload));
        Assert.Equal(media[12].AsSpan(12).ToArray(), payload);
    }

    [Fact]
    public void IgnoresInvalidFecPacketsAndCannotRecoverMoreLossesThanParity()
    {
        const int k = 8;
        const int m = 2;
        var media = CreateMediaPackets(k, 20);
        var fecPackets = EncodeFecPackets(media, 20, k, m, payloadType: 127);
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");

        Assert.False(decoder.ProcessPacket([1, 2, 3], null, null));
        decoder.ProcessPacket([0x80, 127, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], null, null);
        Assert.Equal(1, decoder.FecPacketsIgnored);

        foreach (var fecPacket in fecPackets)
        {
            decoder.ProcessPacket(fecPacket, null, null);
        }

        var packets = media.Select((packet, index) => (Sequence: (long)(20 + index), Packet: packet))
            .Where(item => item.Sequence is not (20 or 21 or 22))
            .ToDictionary(item => item.Sequence, item => item.Packet);
        Assert.False(decoder.TryRecover(20, sequence =>
            packets.TryGetValue(sequence, out var packet) ? packet : null, out _));
    }

    [Fact]
    public void ReorderBufferUsesFecToFillGapInOrder()
    {
        const int k = 12;
        const int m = 3;
        const ushort begin = 200;
        var media = CreateMediaPackets(k, begin);
        var fecPackets = EncodeFecPackets(media, begin, k, m, payloadType: 127);
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");
        using var reorder = new RtpReorderBuffer(TimeSpan.FromMilliseconds(80), fec: decoder);
        var timestamp = Stopwatch.GetTimestamp();

        foreach (var index in Enumerable.Range(0, 5))
        {
            var packet = media[index];
            using var datagram = new UdpDatagram(packet, timestamp);
            reorder.Push((ushort)(begin + index), datagram, packet.AsSpan(12).ToArray());
        }

        var releaseTimestamp = timestamp + Stopwatch.Frequency;
        foreach (var packet in reorder.ReleaseDue(releaseTimestamp))
        {
            packet.Dispose();
        }

        foreach (var index in Enumerable.Range(6, k - 6))
        {
            var packet = media[index];
            using var datagram = new UdpDatagram(packet, releaseTimestamp);
            reorder.Push((ushort)(begin + index), datagram, packet.AsSpan(12).ToArray());
        }

        IReadOnlyList<BufferedRtpPacket> released = [];
        foreach (var fecPacket in fecPackets)
        {
            decoder.ProcessPacket(fecPacket, reorder.ReferenceSequence, reorder.BaseSequence);
            released = reorder.ReleaseDue(releaseTimestamp);
            if (released.Count > 0)
            {
                break;
            }
        }

        try
        {
            Assert.Equal(Enumerable.Range(5, k - 5).Select(index => (long)(begin + index)), released.Select(packet => packet.Sequence));
            Assert.Equal(0, reorder.MissingSequences);
            var recovered = released.Single(packet => packet.Sequence == begin + 5);
            Assert.Equal(media[5].AsSpan(12).ToArray(), recovered.Payload.ToArray());
        }
        finally
        {
            foreach (var packet in released)
            {
                packet.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(97)]
    [InlineData(127)]
    public void MixedPortAllowsMediaWithDynamicPayloadType(byte payloadType)
    {
        using var decoder = new RtpFecDecoder(8000, "rtp://239.1.1.1:8000?fec=8000");
        var packet = CreateRtpPacket(1, payloadType, new byte[188]);
        packet[12] = 0x47;
        Assert.False(decoder.ProcessPacket(packet, null, null));
        Assert.Equal(0, decoder.FecPacketsIgnored);
    }

    [Fact]
    public void RetriesCorruptRecoveryOnlyWhenNewParityArrives()
    {
        var media = CreateMediaPackets(3, 0);
        ReadOnlyMemory<byte>? GetPacket(long sequence) => sequence == 1 ? null : media[sequence];
        var parity = EncodeFecPackets(media, 0, 3, 2, 127);
        parity[0][24 + 12] ^= 1;
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");
        decoder.ProcessPacket(parity[0], null, null);
        Assert.False(decoder.TryRecover(1, GetPacket, out _));
        Assert.False(decoder.TryRecover(1, GetPacket, out _));
        Assert.Equal(1, decoder.RecoveryFailures);

        decoder.ProcessPacket(parity[1], null, null);
        Assert.True(decoder.TryRecover(1, GetPacket, out var payload));
        Assert.Equal(media[1][12..], payload);
        Assert.Equal(2, decoder.RecoveryAttempts);
    }

    [Fact]
    public void RecoversNextGroupWhenGapStartsBeforeIt()
    {
        var media = CreateMediaPackets(5, 10);
        var parity = EncodeFecPackets(media[2..], 12, 3, 1, 127)[0];
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");
        var stats = new UdpReceptionStats();
        using var reorder = new RtpReorderBuffer(fec: decoder, stats: stats);
        foreach (var index in new[] { 0, 3, 4 })
        {
            using var datagram = new UdpDatagram(media[index], 0);
            Assert.Empty(reorder.Push((ushort)(10 + index), datagram, datagram.Payload[12..]));
        }

        decoder.ProcessPacket(parity, reorder.ReferenceSequence, reorder.BaseSequence);
        var released = reorder.Flush();
        try
        {
            Assert.Equal(new long[] { 10, 12, 13, 14 }, released.Select(packet => packet.Sequence));
            Assert.Equal(media[2][12..], released[1].Payload.ToArray());
            Assert.Equal(1, reorder.MissingSequences);
            Assert.Equal(1, stats.Snapshot().RtpMissingPackets);
            Assert.Equal(1, stats.Snapshot().FecRecoveredPackets);
        }
        finally
        {
            foreach (var packet in released)
            {
                packet.Dispose();
            }
        }
    }

    [Theory]
    [InlineData(100, 1000)]
    [InlineData(4950, 1000)]
    [InlineData(5100, 80)]
    public void RecordsDuringProbeAndRecoversWithLateParity(int gapMilliseconds, int expectedWindowMilliseconds)
    {
        var media = CreateMediaPackets(4, 10);
        var parity = EncodeFecPackets(media, 10, 4, 1, 127)[0];
        using var decoder = new RtpFecDecoder(8002, "rtp://239.1.1.1:8000?fec=8002");
        using var reorder = new RtpReorderBuffer(fec: decoder);
        using var first = new UdpDatagram(media[0], 0);
        Assert.Empty(reorder.Push(10, first, first.Payload[12..]));
        Assert.Equal(TimeSpan.FromMilliseconds(80), reorder.GetReleaseDelay(0));
        using var released = Assert.Single(reorder.ReleaseDue(Stopwatch.Frequency / 10));
        Assert.Equal(10, released.Sequence);

        using var second = new UdpDatagram(media[1], Stopwatch.Frequency / 10);
        Assert.True(reorder.TryReleaseInOrder(11, second));
        var gapTime = Stopwatch.Frequency * gapMilliseconds / 1000;
        using var fourth = new UdpDatagram(media[3], gapTime);
        Assert.Empty(reorder.Push(13, fourth, fourth.Payload[12..]));
        Assert.Equal(TimeSpan.FromMilliseconds(expectedWindowMilliseconds), reorder.GetReleaseDelay(gapTime));

        var parityDelay = expectedWindowMilliseconds / 2;
        var parityTime = gapTime + Stopwatch.Frequency * parityDelay / 1000;
        Assert.Empty(reorder.ReleaseDue(parityTime));
        decoder.ProcessPacket(parity, reorder.ReferenceSequence, reorder.BaseSequence);
        var ready = reorder.ReleaseDue(parityTime);
        try
        {
            Assert.Equal(new long[] { 12, 13 }, ready.Select(packet => packet.Sequence));
            Assert.Equal(media[2][12..], ready[0].Payload.ToArray());
            Assert.Equal(0, reorder.MissingSequences);
            Assert.False(reorder.IsFecProbeExpired(6 * Stopwatch.Frequency));
        }
        finally
        {
            foreach (var packet in ready)
            {
                packet.Dispose();
            }
        }
    }

    private static byte[][] CreateMediaPackets(int count, ushort begin)
    {
        var packets = new byte[count][];
        for (var index = 0; index < count; index++)
        {
            var payload = new byte[32];
            payload[0] = 0x47;
            for (var i = 1; i < payload.Length; i++)
            {
                payload[i] = (byte)(index * 13 + i * 7 + 3);
            }

            packets[index] = CreateRtpPacket((ushort)(begin + index), 96, payload);
        }

        return packets;
    }

    private static byte[][] EncodeFecPackets(byte[][] media, ushort begin, int k, int m, byte payloadType)
    {
        var generator = RsFecGenerator.Get(k, m) ?? throw new InvalidOperationException("测试矩阵不可用");
        var rtpLength = media.Max(packet => packet.Length);
        var padded = media.Select(packet =>
        {
            var data = new byte[rtpLength];
            packet.CopyTo(data, 0);
            return data;
        }).ToArray();
        var end = (ushort)(begin + k - 1);
        var result = new byte[m][];
        for (var redundancy = 0; redundancy < m; redundancy++)
        {
            var parity = new byte[rtpLength];
            for (var index = 0; index < k; index++)
            {
                var coefficient = generator.Rows[redundancy][index];
                if (coefficient == 0)
                {
                    continue;
                }

                for (var position = 0; position < rtpLength; position++)
                {
                    if (padded[index][position] != 0)
                    {
                        parity[position] ^= RsFecGenerator.Multiply(coefficient, padded[index][position]);
                    }
                }
            }

            var packet = new byte[24 + rtpLength];
            packet[0] = 0x80;
            packet[1] = payloadType;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)(redundancy + 1));
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(12, 2), begin);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(14, 2), end);
            packet[16] = (byte)m;
            packet[17] = (byte)redundancy;
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(18, 2), (ushort)rtpLength);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), (ushort)rtpLength);
            parity.CopyTo(packet, 24);
            result[redundancy] = packet;
        }

        return result;
    }

    private static byte[] CreateRtpPacket(ushort sequence, byte payloadType, byte[] payload)
    {
        var packet = new byte[12 + payload.Length];
        packet[0] = 0x80;
        packet[1] = payloadType;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), 123456);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8, 4), 0x12345678);
        payload.CopyTo(packet, 12);
        return packet;
    }
}
