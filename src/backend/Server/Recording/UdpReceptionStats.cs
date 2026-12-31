using System.Diagnostics;
using RtspRecServer.Server.Recording.TsAnalysis;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

// 共享收流的每个订阅有自己的起点。只在缺口、纠错、内核丢包及读统计时加锁。
internal sealed class UdpReceptionStats(bool warming = false)
{
    private readonly Lock _sync = new();
    private readonly List<Window> _subscriptions = [];
    private readonly Window _source = new();
    private bool _rtp;
    private bool _fec;
    private long _recovered;
    private long? _kernelDrops = 0;
    private long _writeFrom = warming ? long.MaxValue : long.MinValue;

    // 首个录像订阅接管预热源时，重排队列可能仍持有预热阶段收到的包。
    public bool CanWrite(long receivedTimestamp) => receivedTimestamp >= Volatile.Read(ref _writeFrom);

    internal sealed class Window
    {
        internal long? Start;
        internal long Missing;
        internal long StartupMissing;
        internal long RecoveredBaseline;
        internal long KernelBaseline;

        internal void AddMissing(long count, long timestamp)
        {
            if (Start is not { } start || timestamp < start) return;
            Missing += count;
            if (Stopwatch.GetElapsedTime(start, timestamp).TotalSeconds < TsLiveAnalysisSession.StartupWarmupSeconds)
                StartupMissing += count;
        }
    }

    public Window Subscribe()
    {
        lock (_sync)
        {
            var now = Stopwatch.GetTimestamp();
            if (_writeFrom == long.MaxValue) Volatile.Write(ref _writeFrom, now);
            var window = new Window
            {
                Start = _rtp ? now : null,
                RecoveredBaseline = _recovered,
                KernelBaseline = _kernelDrops ?? 0
            };
            _subscriptions.Add(window);
            return window;
        }
    }

    public void StartRtp(bool fecEnabled, long timestamp)
    {
        lock (_sync)
        {
            _rtp = true;
            _fec |= fecEnabled;
            _source.Start ??= timestamp;
            foreach (var window in _subscriptions) window.Start ??= timestamp;
        }
    }

    public void AddMissing(long count, long timestamp)
    {
        lock (_sync)
        {
            _source.AddMissing(count, timestamp);
            foreach (var window in _subscriptions) window.AddMissing(count, timestamp);
        }
    }

    public void RecordRecovery()
    {
        lock (_sync) _recovered++;
    }

    public void AddKernelDrops(uint count)
    {
        lock (_sync) _kernelDrops += count;
    }

    public void DisableKernelStats()
    {
        lock (_sync) _kernelDrops = null;
    }

    public UdpReceptionSummary Snapshot(Window? window = null, bool unsubscribe = false)
    {
        lock (_sync)
        {
            window ??= _source;
            if (unsubscribe) _subscriptions.Remove(window);
            return new UdpReceptionSummary(
                _rtp ? window.Missing : null,
                _fec ? _recovered - window.RecoveredBaseline : null,
                _kernelDrops - window.KernelBaseline,
                _rtp ? window.StartupMissing : null);
        }
    }
}
