using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Infrastructure;

public class JsonContractTests
{
    [Fact]
    public void AppConfig_UsesCamelCaseAndRoundTrips()
    {
        var config = new AppConfig
        {
            Port = 9000,
            MaxRecordingTasks = 3,
            RecordingTransport = "MP2T/RTP/TCP"
        };

        var json = JsonSerializer.Serialize(config, RtspJsonContext.Default.AppConfig);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(9000, root.GetProperty("port").GetInt32());
        Assert.Equal(3, root.GetProperty("maxRecordingTasks").GetInt32());
        Assert.Equal("MP2T/RTP/TCP", root.GetProperty("recordingTransport").GetString());
        Assert.True(root.GetProperty("writeRecordingLog").GetBoolean());
        Assert.True(root.TryGetProperty("epg", out _));
        Assert.False(root.TryGetProperty("Port", out _));

        var roundTrip = JsonSerializer.Deserialize(json, RtspJsonContext.Default.AppConfig);
        Assert.NotNull(roundTrip);
        Assert.Equal(9000, roundTrip!.Port);
        Assert.Equal(3, roundTrip.MaxRecordingTasks);
        Assert.Equal("MP2T/RTP/TCP", roundTrip.RecordingTransport);
    }

    [Fact]
    public void RecordingTaskDto_SerializesStatusAsNumber()
    {
        var dto = new RecordingTaskDto
        {
            Id = 7,
            ChannelSourceKey = "original-source-key",
            Status = RecordingStatus.Recording,
            IsLive = true,
            IsHls = true,
            BytesWritten = 12345,
            TaskName = "Playback_CCTV-1",
            TsCheck = new TsCheckSummary
            {
                Verdict = "pass",
                Video = "H.264",
                Audio = "AAC",
                PidCount = 3
            }
        };

        var json = JsonSerializer.Serialize(dto, RtspJsonContext.Default.RecordingTaskDto);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(7, root.GetProperty("id").GetInt64());
        Assert.Equal(1, root.GetProperty("status").GetInt32());
        Assert.Equal(dto.ChannelSourceKey, root.GetProperty("channelSourceKey").GetString());
        Assert.False(root.TryGetProperty("url", out _));
        Assert.False(root.TryGetProperty("rtspSourceUrl", out _));
        Assert.True(root.GetProperty("isLive").GetBoolean());
        Assert.True(root.GetProperty("isHls").GetBoolean());
        Assert.Equal(12345, root.GetProperty("bytesWritten").GetInt64());
        Assert.Equal("pass", root.GetProperty("tsCheck").GetProperty("verdict").GetString());
        Assert.Equal("H.264", root.GetProperty("tsCheck").GetProperty("video").GetString());
        Assert.False(root.TryGetProperty("Status", out _));
    }

    [Fact]
    public void TaskUpdateMessage_UsesExpectedTypeAndPayload()
    {
        var message = new TaskUpdateMessage
        {
            Task = new RecordingTaskDto
            {
                Id = 7,
                ChannelSourceKey = "original-source-key",
                Status = RecordingStatus.Completed
            }
        };

        var json = JsonSerializer.Serialize(message, RtspJsonContext.Default.TaskUpdateMessage);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("taskUpdated", root.GetProperty("type").GetString());
        Assert.Equal(7, root.GetProperty("task").GetProperty("id").GetInt64());
        Assert.Equal(2, root.GetProperty("task").GetProperty("status").GetInt32());
        Assert.Equal(message.Task.ChannelSourceKey, root.GetProperty("task").GetProperty("channelSourceKey").GetString());
    }

    [Fact]
    public void ChannelConfigList_RoundTrips()
    {
        var channels = new List<ChannelConfig>
        {
            new() { Id = 1, Name = "CCTV-1", Url = "rtsp://host/1" },
            new() { Id = 2, Name = "CCTV-2", Url = "rtsp://host/2" }
        };

        var json = JsonSerializer.Serialize(channels, RtspJsonContext.Default.ListChannelConfig);
        var roundTrip = JsonSerializer.Deserialize(json, RtspJsonContext.Default.ListChannelConfig);

        Assert.NotNull(roundTrip);
        Assert.Equal(2, roundTrip!.Count);
        Assert.Equal("CCTV-1", roundTrip[0].Name);
        Assert.Equal("rtsp://host/2", roundTrip[1].Url);
    }

    [Fact]
    public void ChannelSourceKey_IsComputedFromNameAndRawAddressIgnoringInputKey()
    {
        var channel = JsonSerializer.Deserialize(
            """{"id":7,"name":"频道","url":"rtsp://host/1?token=A","sourceKey":"injected"}""", RtspJsonContext.Default.ChannelConfig);
        Assert.NotNull(channel);
        Assert.NotEqual("injected", channel.SourceKey);
        Assert.Equal(channel.SourceKey, (channel with { Id = 8, Group = "新分组" }).SourceKey);
        Assert.NotEqual(channel.SourceKey, (channel with { Name = "更名" }).SourceKey);
        Assert.NotEqual(channel.SourceKey, (channel with { Url = "rtsp://host/1?token=a" }).SourceKey);

        var json = JsonSerializer.Serialize(channel, RtspJsonContext.Default.ChannelConfig);
        using var document = JsonDocument.Parse(json);
        Assert.Equal(channel.SourceKey, document.RootElement.GetProperty("sourceKey").GetString());

        var request = JsonSerializer.Deserialize($$"""{"channelId":7,"expectedChannelSourceKey":"{{channel.SourceKey}}"}""",
            RtspJsonContext.Default.RecordingTaskCreateRequest);
        Assert.Equal(channel.SourceKey, request!.ExpectedChannelSourceKey);
    }

    [Fact]
    public void TaskTimeUpdateRequests_SupportPartialEditsAndOptionalWindowChecks()
    {
        var rename = JsonSerializer.Deserialize("""{"displayName":"新名称"}""", RtspJsonContext.Default.RecordingTaskTimeUpdateRequest);
        Assert.NotNull(rename);
        Assert.Equal("新名称", rename.DisplayName);
        Assert.Null(rename.StartTime);
        Assert.Null(rename.EndTime);
        Assert.Null(rename.ExpectedStartTime);
        Assert.Null(rename.ExpectedEndTime);

        const string timePatch = """
            {"endTime":"2026-01-02T05:04:05+08:00","expectedStartTime":"2026-01-02T03:04:05.1234567+08:00","expectedEndTime":"2026-01-02T04:04:05+08:00"}
            """;
        var expectedStart = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)).AddTicks(1234567);
        var reschedule = JsonSerializer.Deserialize(timePatch, RtspJsonContext.Default.RecordingTaskTimeUpdateRequest);
        Assert.NotNull(reschedule);
        Assert.Null(reschedule.StartTime);
        Assert.Equal(expectedStart, reschedule.ExpectedStartTime);
        Assert.Equal(reschedule.EndTime!.Value.AddHours(-1), reschedule.ExpectedEndTime);

        var extend = JsonSerializer.Deserialize(timePatch, RtspJsonContext.Default.RecordingTaskEndTimeUpdateRequest);
        Assert.NotNull(extend);
        Assert.Equal(reschedule.EndTime, extend.EndTime);
        Assert.Equal(reschedule.ExpectedStartTime, extend.ExpectedStartTime);
        Assert.Equal(reschedule.ExpectedEndTime, extend.ExpectedEndTime);
    }

    [Fact]
    public void LookbackContracts_DefaultFalseAndRoundTripTrue()
    {
        AssertLookbackContract(new RecordingTask { IsLookback = true },
            RtspJsonContext.Default.RecordingTask, task => task.IsLookback);
        AssertLookbackContract(new RecordingTaskCreateRequest { IsLookback = true },
            RtspJsonContext.Default.RecordingTaskCreateRequest, request => request.IsLookback);
        AssertLookbackContract(new RecordingTaskDto { IsLookback = true },
            RtspJsonContext.Default.RecordingTaskDto, dto => dto.IsLookback);
    }

    private static void AssertLookbackContract<T>(T value, JsonTypeInfo<T> typeInfo, Func<T, bool> isLookback)
        where T : class
    {
        var legacy = JsonSerializer.Deserialize("{}", typeInfo);
        Assert.NotNull(legacy);
        Assert.False(isLookback(legacy));

        var json = JsonSerializer.Serialize(value, typeInfo);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement.GetProperty("isLookback").GetBoolean());
        Assert.False(document.RootElement.TryGetProperty("IsLookback", out _));
        var roundTrip = JsonSerializer.Deserialize(json, typeInfo);
        Assert.NotNull(roundTrip);
        Assert.True(isLookback(roundTrip));
    }

    [Fact]
    public void RecordingTask_RoundTripsStatusAndSourceIdentity()
    {
        var task = new RecordingTask
        {
            Id = 3,
            ChannelSourceKey = "original-source-key",
            Status = RecordingStatus.Stopped,
            StartTime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(8)),
            EndTime = new DateTimeOffset(2026, 1, 2, 4, 4, 5, TimeSpan.FromHours(8)),
            BytesWritten = 1024
        };

        var json = JsonSerializer.Serialize(task, RtspJsonContext.Default.RecordingTask);
        var roundTrip = JsonSerializer.Deserialize(json, RtspJsonContext.Default.RecordingTask);

        Assert.NotNull(roundTrip);
        Assert.Equal(RecordingStatus.Stopped, roundTrip!.Status);
        Assert.Equal(task.ChannelSourceKey, roundTrip.ChannelSourceKey);
        Assert.Equal(task.StartTime, roundTrip.StartTime);
        Assert.Equal(task.EndTime, roundTrip.EndTime);
        Assert.Equal(1024, roundTrip.BytesWritten);
    }
}
