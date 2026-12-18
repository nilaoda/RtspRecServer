using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class PlaybackLinksTests
{
    [Fact]
    public void SignedLinksAreScopedToOnePlaybackResourceAndRevokedByPasswordChanges()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-playback-");
        try
        {
            using var tasks = new RecordingTaskStore(NullLogger<RecordingTaskStore>.Instance,
                Path.Combine(directory.FullName, "tasks.json"));
            var configuration = new ConfigurationService(directory.FullName);
            var config = configuration.UpdateAppConfig(new AppConfigUpdateRequest { UseAuth = true, Password = "initial" });
            var channel = configuration.AddChannel(new ChannelConfig { Name = "频道", Url = "udp://239.1.1.1:8000" });
            var task = tasks.Add(new RecordingTask { FilePath = "recording.ts" });
            var links = new PlaybackLinks(configuration, tasks);
            var signed = links.Sign([
                $"/api/channels/{channel.Id}/play.ts",
                $"/api/tasks/{task.Id}/play/recording.ts",
                "/api/recordings/play/" + Uri.EscapeDataString("节目 #1.ts")
            ], config);

            var saved = new ConfigurationService(directory.FullName).GetAppConfig();
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(links), "play"));
            foreach (var link in signed)
            {
                var parts = link.Split('?');
                context.Request.Path = PathString.FromUriComponent(parts[0]);
                context.Request.QueryString = new QueryString("?" + parts[1]);
                Assert.True(links.IsAuthorized(context, saved));
                context.Request.Path = "/api/recordings/play/other.ts";
                Assert.False(links.IsAuthorized(context, saved));
            }

            context.Request.Path = "/api/recordings/play/节目 #1.ts";
            context.Request.Method = "HEAD";
            Assert.True(links.IsAuthorized(context, saved));
            context.Request.Method = "POST";
            Assert.False(links.IsAuthorized(context, saved));
            context.Request.Method = "GET";
            var changed = configuration.UpdateAppConfig(new AppConfigUpdateRequest { Password = "changed" });
            Assert.False(links.IsAuthorized(context, changed));
            context.SetEndpoint(null);
            Assert.False(links.IsAuthorized(context, saved));
            Assert.Throws<InvalidOperationException>(() => links.Sign(["/api/config"], saved));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
