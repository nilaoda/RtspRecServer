using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Recording;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class ChannelRecordingSimulationTests
{
    [Theory]
    [InlineData("http://host/live.m3u8?starttime=old&endtime=old")]
    [InlineData("http://host/TVOD/live.m3u8?starttime=old&endtime=old")]
    [InlineData("rtsp://host/live")]
    [InlineData("rtsp://host/PLTV/1.smil")]
    public async Task Start_UsesPlaybackPlatformOffset(string sourceUrl)
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-simulation-offset-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest
            {
                TimeZone = "Asia/Shanghai",
                HuaweiTimeOffsetHours = -4,
                ZteTimeOffsetHours = 2
            });
            var channel = configuration.AddChannel(new ChannelConfig { Name = "Test", Url = sourceUrl });
            var recordingService = new CapturingRecordingService();
            var simulation = new ChannelRecordingSimulation(
                recordingService,
                configuration,
                new TestHostApplicationLifetime(),
                NullLogger<ChannelRecordingSimulation>.Instance);

            simulation.Start(channel.Id, 5);
            var simulatedTask = await recordingService.TaskReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var taskWithoutPlaybackParameters = simulatedTask with { Url = sourceUrl };
            var playbackTimeZone = configuration.GetPlaybackTimeZone(sourceUrl);
            var expectedUrl = sourceUrl.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                ? HlsUrlBuilder.Build(taskWithoutPlaybackParameters, playbackTimeZone)
                : RecordingUrlBuilder.Build(taskWithoutPlaybackParameters, playbackTimeZone);

            Assert.Equal(expectedUrl, simulatedTask.Url);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class CapturingRecordingService : IRecordingService
    {
        public TaskCompletionSource<RecordingTask> TaskReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<RecordingResult> RecordAsync(
            RecordingTask task,
            string outputPath,
            TimeSpan? targetDuration,
            string recordingTransport,
            Action<RecordingProgress> onProgress,
            CancellationToken cancellationToken,
            Stream? output = null, bool resolveVideoResolution = false)
        {
            TaskReceived.TrySetResult(task);
            return Task.FromResult(new RecordingResult { Success = true, OutputPath = outputPath });
        }
    }

    private sealed class TestHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
