namespace RtspRecServer.Server.Recording;

/// <summary>
/// 录制文件没有任务时长时，读取首尾 PCR 估算大致时长，供播放器进度条使用。
/// 只读取文件头尾少量数据，不扫描整个文件。
/// </summary>
internal static class RecordingPcrDurationProbe
{
    private const int PacketSize = 188;
    private const int ProbeBytes = 1024 * 1024;
    private const int MaxBackwardChunks = 4;

    public static double? TryEstimateDurationSeconds(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.RandomAccess);
            var length = stream.Length;
            if (length < PacketSize)
            {
                return null;
            }

            var firstSize = (int)Math.Min(length, ProbeBytes);
            var firstBuffer = new byte[firstSize];
            if (!ReadAt(stream, 0, firstBuffer))
            {
                return null;
            }

            var syncOffset = FindSyncOffset(firstBuffer);
            if (syncOffset < 0)
            {
                return null;
            }

            long? firstPcr = null;
            long? firstChunkLastPcr = null;
            if (!PcrParser.TryUpdatePcrTicks(firstBuffer.AsSpan(syncOffset), ref firstPcr, ref firstChunkLastPcr, out _) ||
                firstPcr is null)
            {
                return null;
            }

            long? lastPcr = firstChunkLastPcr;
            if (length > firstSize)
            {
                lastPcr = FindLastPcr(stream, length, syncOffset);
            }

            if (lastPcr is null)
            {
                return null;
            }

            var seconds = PcrParser.CalculateElapsedSeconds(firstPcr.Value, lastPcr.Value);
            return double.IsFinite(seconds) && seconds > 0 ? Math.Round(seconds, 1) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static long? FindLastPcr(FileStream stream, long length, int syncOffset)
    {
        var end = length;
        for (var attempt = 0; attempt < MaxBackwardChunks && end > 0; attempt++)
        {
            var start = Math.Max(0, end - ProbeBytes);
            var alignedStart = AlignToPacket(start, syncOffset);
            if (alignedStart >= end)
            {
                break;
            }

            var size = (int)(end - alignedStart);
            var buffer = new byte[size];
            if (!ReadAt(stream, alignedStart, buffer))
            {
                return null;
            }

            long? chunkFirst = null;
            long? chunkLast = null;
            if (PcrParser.TryUpdatePcrTicks(buffer, ref chunkFirst, ref chunkLast, out _) && chunkLast is { } pcr)
            {
                return pcr;
            }

            end = alignedStart;
        }

        return null;
    }

    private static long AlignToPacket(long offset, int syncOffset)
    {
        if (offset <= syncOffset)
        {
            return syncOffset;
        }

        var delta = (offset - syncOffset) % PacketSize;
        return offset - delta;
    }

    private static int FindSyncOffset(ReadOnlySpan<byte> data)
    {
        if (data.Length < PacketSize)
        {
            return -1;
        }

        if (data.Length < PacketSize * 2)
        {
            return data[0] == 0x47 ? 0 : -1;
        }

        var limit = Math.Min(PacketSize, data.Length - PacketSize);
        for (var offset = 0; offset <= limit; offset++)
        {
            if (data[offset] == 0x47 && data[offset + PacketSize] == 0x47)
            {
                return offset;
            }
        }

        return -1;
    }

    private static bool ReadAt(FileStream stream, long offset, Span<byte> buffer)
    {
        stream.Position = offset;
        var read = 0;
        while (read < buffer.Length)
        {
            var count = stream.Read(buffer[read..]);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }
}
