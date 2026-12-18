using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

// 每个共享直播源持有一份。接收、重排和录像写入可以分别在不同线程上运行。
internal sealed class UdpReceptionStats
{
    private long _missing = -1;
    private long _recovered = -1;
    private long _kernelDrops;
    private volatile bool _kernelStatsUnavailable;

    public void StartRtp(bool fecEnabled)
    {
        Interlocked.CompareExchange(ref _missing, 0, -1);
        if (fecEnabled) Interlocked.CompareExchange(ref _recovered, 0, -1);
    }

    public void AddMissing(long count) => Interlocked.Add(ref _missing, count);
    public void RecordRecovery() => Interlocked.Increment(ref _recovered);
    public void AddKernelDrops(uint count) => Interlocked.Add(ref _kernelDrops, count);

    // 一旦缺少某段接收数据，之后重连或旧 socket 的延迟上报都无法补全整个任务的统计。
    public void DisableKernelStats() => _kernelStatsUnavailable = true;

    public UdpReceptionSummary Snapshot(UdpReceptionSummary? baseline = null)
    {
        return new UdpReceptionSummary(
            Delta(Volatile.Read(ref _missing), baseline?.RtpMissingPackets),
            Delta(Volatile.Read(ref _recovered), baseline?.FecRecoveredPackets),
            _kernelStatsUnavailable ? null : Delta(Volatile.Read(ref _kernelDrops), baseline?.KernelDrops));
    }

    private static long? Delta(long total, long? start) => total < 0 ? null : total - (start ?? 0);
}
