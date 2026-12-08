using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace RtspRecServer.Server.Recording;

// 与一组 first/last 时钟基准一起按录制会话保存，勿跨会话复用。
internal sealed class PcrClockState
{
    internal int? PcrPid { get; set; }
    internal bool DiscontinuityPending { get; set; }
    internal bool HasPcr { get; set; }
    internal long ElapsedTicks { get; set; }
}

internal static class PcrParser
{
    private const long PcrWrapTicks = (1L << 33) * 300L;

    public static bool TryUpdatePcrTicks(
        ReadOnlySpan<byte> payload,
        ref long? first,
        ref long? last,
        out long elapsedTicks,
        PcrClockState? clockState = null)
    {
        elapsedTicks = 0;
        if (payload.Length < 188)
        {
            return false;
        }

        ref byte payloadRef = ref MemoryMarshal.GetReference(payload);
        var offset = 0;
        var found = false;

        while (offset + 188 <= payload.Length)
        {
            if (Unsafe.Add(ref payloadRef, offset) != 0x47)
            {
                offset++;
                continue;
            }

            var packet = payload.Slice(offset, 188);
            var pid = ((packet[1] & 0x1F) << 8) | packet[2];
            if (clockState is not null)
            {
                // 损坏包和其他 PID 的标记、PCR 都不能影响当前时钟。
                if ((packet[1] & 0x80) != 0 ||
                    (clockState.PcrPid is { } trackedPid && pid != trackedPid))
                {
                    offset += 188;
                    continue;
                }

                if (clockState.PcrPid.HasValue && (packet[3] & 0x20) != 0 &&
                    packet[4] >= 1 && packet[4] <= 183 && (packet[5] & 0x80) != 0)
                {
                    // discontinuity 可能不与 PCR 同包，需保留到下一个有效 PCR。
                    clockState.DiscontinuityPending = true;
                }
            }

            if (TryGetPcrTicks(packet, out var pcrTicks))
            {
                if (clockState is not null)
                {
                    clockState.PcrPid ??= pid;
                }

                if (first is { } firstTicks && last is { } lastTicks)
                {
                    var discontinuity = (packet[5] & 0x80) != 0 || clockState?.DiscontinuityPending == true ||
                                        (pcrTicks < lastTicks && lastTicks - pcrTicks < PcrWrapTicks / 2);
                    if (clockState is not null)
                    {
                        if (!clockState.HasPcr)
                        {
                            clockState.ElapsedTicks = CalculateElapsedTicks(firstTicks, lastTicks);
                        }
                        if (!discontinuity)
                        {
                            // 相邻 PCR 差值使累计时长可以跨越多个回绕周期。
                            clockState.ElapsedTicks += CalculateElapsedTicks(lastTicks, pcrTicks);
                        }
                    }
                    if (discontinuity)
                    {
                        // 时钟重置并非 PCR 回绕；保留已累计的播放时长，避免误判为约 26 小时。
                        var elapsed = CalculateElapsedTicks(firstTicks, lastTicks);
                        first = (pcrTicks - elapsed + PcrWrapTicks) % PcrWrapTicks;
                    }
                }
                first ??= pcrTicks;
                last = pcrTicks;
                if (clockState is not null)
                {
                    clockState.HasPcr = true;
                    clockState.DiscontinuityPending = false;
                }
                found = true;
            }

            offset += 188;
        }

        if (found)
        {
            elapsedTicks = clockState?.ElapsedTicks ?? CalculateElapsedTicks(first!.Value, last!.Value);
        }
        return found;
    }

    public static bool TryGetPcrTicks(ReadOnlySpan<byte> packet, out long ticks)
    {
        ticks = 0;
        if (packet.Length < 188 || packet[0] != 0x47)
        {
            return false;
        }

        var adaptationFieldControl = (packet[3] >> 4) & 0x3;
        if (adaptationFieldControl != 2 && adaptationFieldControl != 3)
        {
            return false;
        }

        var adaptationLength = packet[4];
        if (adaptationLength < 7 || 5 + adaptationLength > 188)
        {
            return false;
        }

        if ((packet[5] & 0x10) == 0)
        {
            return false;
        }

        var baseIndex = 6;
        var pcrBase = ((long)packet[baseIndex] << 25)
                      | ((long)packet[baseIndex + 1] << 17)
                      | ((long)packet[baseIndex + 2] << 9)
                      | ((long)packet[baseIndex + 3] << 1)
                      | ((long)(packet[baseIndex + 4] >> 7));
        var pcrExt = ((packet[baseIndex + 4] & 0x1) << 8) | packet[baseIndex + 5];

        ticks = pcrBase * 300L + pcrExt;
        return true;
    }

    public static long CalculateElapsedTicks(long firstTicks, long lastTicks)
    {
        return lastTicks >= firstTicks ? lastTicks - firstTicks : lastTicks + PcrWrapTicks - firstTicks;
    }

    public static double CalculateElapsedSeconds(long firstTicks, long lastTicks)
    {
        return CalculateElapsedTicks(firstTicks, lastTicks) / 27_000_000D;
    }
}
