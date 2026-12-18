using System.Net.Sockets;
using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

public interface IRecordingService
{
    Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false);
}

// 只在上游网络操作处标记，避免把输出流、日志或分片缓存抛出的同类异常视为断流。
internal sealed class RetryableSourceException(string message, Exception? inner = null) : IOException(message, inner)
{
    public static bool IsTransientStatus(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    public static bool IsTransientNetworkError(Exception? error) => error switch
    {
        TimeoutException or EndOfStreamException => true,
        OperationCanceledException { InnerException: TimeoutException } => true,
        HttpRequestException { StatusCode: { } status } => IsTransientStatus((int)status),
        HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } => true,
        HttpRequestException { HttpRequestError: HttpRequestError.Unknown or HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } request
            => IsTransientNetworkError(request.InnerException),
        HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => true,
        IOException { InnerException: SocketException socket } => IsTransientNetworkError(socket),
        SocketException socket => socket.SocketErrorCode is SocketError.TimedOut or SocketError.ConnectionRefused
            or SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.NetworkReset
            or SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostDown
            or SocketError.HostUnreachable or SocketError.TryAgain,
        _ => false
    };
}
