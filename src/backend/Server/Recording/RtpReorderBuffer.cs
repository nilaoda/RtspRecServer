using System.Diagnostics;

namespace RtspRecServer.Server.Recording;

internal readonly record struct BufferedRtpPacket(
    long Sequence, UdpDatagram Datagram, ReadOnlyMemory<byte> Payload) : IDisposable
{
    public void Dispose() => Datagram.Dispose();
}

internal sealed class RtpReorderBuffer : IDisposable
{
    private static readonly TimeSpan DefaultDelay = TimeSpan.FromMilliseconds(80);
    private static readonly TimeSpan FecDefaultDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan FecProbeDuration = TimeSpan.FromSeconds(5);
    private const int DefaultMaxPackets = 512;
    private const int FecHistoryCapacity = 1024;

    private readonly TimeSpan _delay;
    private readonly TimeSpan _fecDelay;
    private readonly int _maxPackets;
    private readonly RtpFecDecoder? _fec;
    private readonly UdpReceptionStats? _stats;
    private readonly SortedDictionary<long, BufferedRtpPacket> _packets = new();
    // FEC 需要已按顺序写出的近期 RTP 包参与同组解码；保留数量覆盖重排窗口和 FEC 组跨度。
    private readonly Dictionary<long, BufferedRtpPacket> _history = new();
    private readonly Queue<long> _historyOrder = new();
    private long _referenceSequence;
    private long _nextSequence;
    private long _startupTimestamp;
    private bool _initialized;
    private bool _hasReleased;
    private bool _disposed;

    public long MissingSequences { get; private set; }
    public long OldPackets { get; private set; }
    public long? BaseSequence => _initialized ? _nextSequence : null;
    public long? ReferenceSequence => _initialized ? _referenceSequence : null;

    public RtpReorderBuffer(TimeSpan? delay = null, int maxPackets = DefaultMaxPackets,
        RtpFecDecoder? fec = null, UdpReceptionStats? stats = null)
    {
        _delay = delay ?? DefaultDelay;
        _fecDelay = delay ?? FecDefaultDelay;
        _maxPackets = Math.Max(1, maxPackets);
        _fec = fec;
        _stats = stats;
    }

    public bool TryReleaseInOrder(ushort sequence, UdpDatagram datagram)
    {
        if (_disposed || !_hasReleased || _packets.Count != 0 ||
            sequence != unchecked((ushort)_nextSequence))
        {
            return false;
        }

        if (_fec is not null)
        {
            AddHistory(_nextSequence, datagram);
            _fec.ReleaseExpired(_nextSequence + 1);
        }

        _referenceSequence = _nextSequence++;
        return true;
    }

    public IReadOnlyList<BufferedRtpPacket> Push(
        ushort sequence,
        UdpDatagram datagram,
        ReadOnlyMemory<byte> payload)
    {
        if (_disposed || payload.Length == 0)
        {
            return [];
        }

        var extendedSequence = ExtendSequence(sequence);
        if ((_hasReleased && extendedSequence < _nextSequence) || _packets.ContainsKey(extendedSequence))
        {
            OldPackets++;
            return ReleaseDue(datagram.ReceivedTimestamp);
        }

        datagram.Retain();
        _packets.Add(extendedSequence, new BufferedRtpPacket(extendedSequence, datagram, payload));
        if (_fec is not null)
        {
            AddHistory(extendedSequence, datagram);
        }

        if (!_initialized)
        {
            _referenceSequence = extendedSequence;
            _nextSequence = extendedSequence;
            _startupTimestamp = datagram.ReceivedTimestamp;
            _stats?.StartRtp(_fec is not null, _startupTimestamp);
            _initialized = true;
        }
        else
        {
            _referenceSequence = Math.Max(_referenceSequence, extendedSequence);
            if (!_hasReleased && extendedSequence < _nextSequence)
            {
                _nextSequence = extendedSequence;
            }
        }

        return ReleaseDue(datagram.ReceivedTimestamp);
    }

    public TimeSpan? GetReleaseDelay(long timestamp)
    {
        return _packets.Count == 0 ? null : DelayRemaining(_packets.First().Value, timestamp);
    }

    public IReadOnlyList<BufferedRtpPacket> ReleaseDue(long timestamp) => DrainDue(timestamp, force: false);

    public IReadOnlyList<BufferedRtpPacket> Flush()
    {
        return DrainDue(0, force: true);
    }

    private IReadOnlyList<BufferedRtpPacket> DrainDue(long timestamp, bool force)
    {
        if (_disposed || _packets.Count == 0)
        {
            return [];
        }

        List<BufferedRtpPacket>? ready = null;
        while (_packets.Count > 0)
        {
            if (_fec is not null && _hasReleased)
            {
                while (_packets.Count > 0 && _packets.First().Value.Sequence > _nextSequence)
                {
                    // 恢复包沿用缺口后首包的时间，停录 Flush 时传入的 timestamp 为 0。
                    if (!TryRecoverSequence(_nextSequence, _packets.First().Value.Datagram.ReceivedTimestamp))
                    {
                        break;
                    }
                }
            }

            var first = _packets.First();
            var packet = first.Value;
            var due = force ||
                      (_hasReleased && packet.Sequence == _nextSequence) ||
                      _packets.Count > _maxPackets ||
                      DelayRemaining(packet, timestamp) <= TimeSpan.Zero;
            if (!due)
            {
                break;
            }

            // 缺口可能跨组。前一组无法恢复时，仍给后续组一次恢复机会。
            if (_fec is not null && _hasReleased && packet.Sequence > _nextSequence)
            {
                var nextGroup = _fec.NextGroupStart(_nextSequence, packet.Sequence);
                if (nextGroup < packet.Sequence)
                {
                    SkipTo(nextGroup, packet.Datagram.ReceivedTimestamp);
                    continue;
                }
            }

            _packets.Remove(first.Key);
            if (_hasReleased && packet.Sequence > _nextSequence)
            {
                SkipTo(packet.Sequence, packet.Datagram.ReceivedTimestamp);
            }

            _nextSequence = packet.Sequence + 1;
            _hasReleased = true;
            _fec?.ReleaseExpired(_nextSequence);
            (ready ??= []).Add(packet);
        }

        return ready ?? [];
    }

    private void SkipTo(long sequence, long receivedTimestamp)
    {
        var count = sequence - _nextSequence;
        MissingSequences += count;
        // 用缺口后首包的收包时间，避免等待重排或 FEC 将启动丢包推到窗口外。
        _stats?.AddMissing(count, receivedTimestamp);
        _nextSequence = sequence;
    }

    private bool TryRecoverSequence(long sequence, long timestamp)
    {
        if (_fec is null || !_fec.TryRecover(sequence, GetHistoryPacket, out var payload))
        {
            return false;
        }

        var datagram = new UdpDatagram(payload, timestamp);
        _packets.Add(sequence, new BufferedRtpPacket(sequence, datagram, datagram.Payload));
        // 解码器可能同时算出组内其他包，只统计实际补入重排窗口的序列。
        _stats?.RecordRecovery();
        return true;
    }

    private ReadOnlyMemory<byte>? GetHistoryPacket(long sequence) =>
        _history.TryGetValue(sequence, out var buffered) ? buffered.Datagram.Payload : null;

    private void AddHistory(long sequence, UdpDatagram datagram)
    {
        if (_history.ContainsKey(sequence))
        {
            return;
        }

        datagram.Retain();
        _history[sequence] = new BufferedRtpPacket(sequence, datagram, datagram.Payload);
        _historyOrder.Enqueue(sequence);
        while (_history.Count > FecHistoryCapacity)
        {
            var oldest = _historyOrder.Dequeue();
            if (_history.Remove(oldest, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    public bool IsFecProbeExpired(long timestamp) =>
        _initialized && _fec is { FecPacketsReceived: 0 } &&
        Stopwatch.GetElapsedTime(_startupTimestamp, timestamp) >= FecProbeDuration;

    private TimeSpan DelayRemaining(BufferedRtpPacket packet, long timestamp)
    {
        // 首批包只等普通乱序窗口。缺口按首个后续包的到达时间决定等待时长，避免探测结束时截短已有窗口。
        if (!_hasReleased)
        {
            return _delay - Stopwatch.GetElapsedTime(_startupTimestamp, timestamp);
        }

        var received = packet.Datagram.ReceivedTimestamp;
        var delay = _fec is not null && !IsFecProbeExpired(received) ? _fecDelay : _delay;
        return delay - Stopwatch.GetElapsedTime(received, timestamp);
    }

    private long ExtendSequence(ushort sequence)
    {
        if (!_initialized)
        {
            return sequence;
        }

        var referenceLow = (ushort)(_referenceSequence & 0xFFFF);
        var difference = (int)sequence - referenceLow;
        if (difference < -32768)
        {
            difference += 65536;
        }
        else if (difference > 32767)
        {
            difference -= 65536;
        }

        return _referenceSequence + difference;
    }

    public void Reset()
    {
        if (_disposed)
        {
            return;
        }

        foreach (var packet in _packets.Values)
        {
            packet.Dispose();
        }

        foreach (var packet in _history.Values)
        {
            packet.Dispose();
        }

        _packets.Clear();
        _history.Clear();
        _historyOrder.Clear();
        _fec?.Reset();
        MissingSequences = 0;
        OldPackets = 0;
        _referenceSequence = 0;
        _nextSequence = 0;
        _initialized = false;
        _hasReleased = false;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var packet in _packets.Values)
        {
            packet.Dispose();
        }

        foreach (var packet in _history.Values)
        {
            packet.Dispose();
        }

        _packets.Clear();
        _history.Clear();
        _historyOrder.Clear();
    }
}
