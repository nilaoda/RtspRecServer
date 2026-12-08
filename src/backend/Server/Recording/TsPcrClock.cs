namespace RtspRecServer.Server.Recording;

// HLS 的 HTTP 读取块不一定对齐 TS 包，先拼接尾部再交给 PCR 解析器。
internal sealed class TsPcrClock
{
    private const int PacketSize = 188;
    private readonly byte[] _remainder = new byte[PacketSize];
    private readonly PcrClockState _state = new();
    private int _remainderLength;
    private long? _first;
    private long? _last;

    public double? ElapsedSeconds => _state.HasPcr ? _state.ElapsedTicks / 27_000_000D : null;

    public void Discontinuity()
    {
        _remainderLength = 0;
        _first = null;
        _last = null;
        _state.PcrPid = null;
        _state.DiscontinuityPending = false;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (_remainderLength > 0)
        {
            var count = Math.Min(PacketSize - _remainderLength, data.Length);
            data[..count].CopyTo(_remainder.AsSpan(_remainderLength));
            _remainderLength += count;
            data = data[count..];
            if (_remainderLength < PacketSize) return;
            Process(_remainder);
            _remainderLength = 0;
        }

        var completeLength = data.Length / PacketSize * PacketSize;
        if (completeLength > 0)
        {
            Process(data[..completeLength]);
            data = data[completeLength..];
        }
        data.CopyTo(_remainder);
        _remainderLength = data.Length;
    }

    private void Process(ReadOnlySpan<byte> data) =>
        PcrParser.TryUpdatePcrTicks(data, ref _first, ref _last, out _, _state);
}
