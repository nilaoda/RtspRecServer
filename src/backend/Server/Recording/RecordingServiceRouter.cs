using RtspRecServer.Shared;

namespace RtspRecServer.Server.Recording;

internal sealed class RecordingServiceRouter : IRecordingService
{
    private readonly RtspRecordingService _rtspRecordingService;
    private readonly HlsRecordingService _hlsRecordingService;
    private readonly HttpLiveRecordingService _httpLiveRecordingService;
    private readonly UdpLiveRecordingService _udpLiveRecordingService;
    private readonly SharedLiveRecordingService _sharedLiveRecordingService;
    internal SharedLiveRecordingService SharedSources => _sharedLiveRecordingService;

    public RecordingServiceRouter(
        RtspRecordingService rtspRecordingService,
        HlsRecordingService hlsRecordingService,
        HttpLiveRecordingService httpLiveRecordingService,
        UdpLiveRecordingService udpLiveRecordingService,
        SharedLiveRecordingService sharedLiveRecordingService)
    {
        _rtspRecordingService = rtspRecordingService;
        _hlsRecordingService = hlsRecordingService;
        _httpLiveRecordingService = httpLiveRecordingService;
        _udpLiveRecordingService = udpLiveRecordingService;
        _sharedLiveRecordingService = sharedLiveRecordingService;
    }

    public Task<RecordingResult> RecordAsync(
        RecordingTask task,
        string outputPath,
        TimeSpan? targetDuration,
        string recordingTransport,
        Action<RecordingProgress> onProgress,
        CancellationToken cancellationToken,
        Stream? output = null,
        bool resolveVideoResolution = false)
    {
        if (task.IsHls)
        {
            return _hlsRecordingService.RecordAsync(
                task, outputPath, targetDuration, recordingTransport, onProgress, cancellationToken, output, resolveVideoResolution);
        }

        if (task.IsLive)
        {
            // 扫描与模拟录制的调用方提供输出流，保持它们独立采样。
            if (output is null && LiveRecordingSourceKey.FromTask(task) is { } sourceKey)
            {
                return _sharedLiveRecordingService.RecordAsync(task, sourceKey, outputPath, onProgress, cancellationToken, output, resolveVideoResolution);
            }

            if (LiveSourceClassifier.IsHttpLive(task.Url))
            {
                return _httpLiveRecordingService.RecordAsync(
                    task, outputPath, targetDuration, recordingTransport, onProgress, cancellationToken, output, resolveVideoResolution);
            }

            if (LiveSourceClassifier.IsDirectLive(task.Url))
            {
                return _udpLiveRecordingService.RecordAsync(
                    task, outputPath, targetDuration, recordingTransport, onProgress, cancellationToken, output, resolveVideoResolution);
            }

            if (LiveSourceClassifier.IsRtsp(task.Url))
            {
                return _rtspRecordingService.RecordAsync(
                    task, outputPath, targetDuration, recordingTransport, onProgress, cancellationToken, output, resolveVideoResolution);
            }

            return Task.FromResult(new RecordingResult
            {
                Success = false,
                ErrorMessage = "当前版本不支持该直播源协议",
                OutputPath = outputPath
            });
        }

        return _rtspRecordingService.RecordAsync(
            task, outputPath, targetDuration, recordingTransport, onProgress, cancellationToken, output, resolveVideoResolution);
    }
}
