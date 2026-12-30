using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class ConfigurationServiceTests
{
    [Fact]
    public void AddChannels_AddsAllWithSequentialIds()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var first = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1"
            });

            var result = service.AddChannels(new List<ChannelImportItem>
            {
                new() { Name = " CCTV-2 ", Url = " http://udpxy.example.com:5140/rtp/239.1.1.2:8000 ", Group = " 央视 " },
                new() { Name = "CCTV-3", Url = "http://udpxy.example.com:5140/rtp/239.1.1.3:8000" }
            });

            Assert.Equal(2, result.AddedCount);
            Assert.Equal(2, result.Channels.Count);
            Assert.Equal(first.Id + 1, result.Channels[0].Id);
            Assert.Equal(first.Id + 2, result.Channels[1].Id);
            Assert.Equal("CCTV-2", result.Channels[0].Name);
            Assert.Equal("央视", result.Channels[0].Group);
            Assert.Null(result.Channels[1].Group);
            Assert.Equal("http://udpxy.example.com:5140/rtp/239.1.1.2:8000", result.Channels[0].Url);

            var reloaded = new ConfigurationService(directory).GetChannels();
            Assert.Equal(3, reloaded.Count);
            Assert.Equal("央视", reloaded[1].Group);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AddAndUpdateChannel_NormalizesGroup()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var channel = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1",
                Group = "  央视  "
            });

            Assert.Equal("央视", channel.Group);
            Assert.Equal("央视", new ConfigurationService(directory).GetChannels().Single().Group);

            var updated = service.UpdateChannel(channel.Id, channel with { Group = "   " });

            Assert.NotNull(updated);
            Assert.Null(updated!.Group);
            Assert.Null(new ConfigurationService(directory).GetChannels().Single().Group);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void BulkUpdateChannels_UpdatesProvidedFieldsOnly()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var first = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1",
                Group = "央视"
            });
            var second = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-2",
                Url = "rtsp://example.com/2",
                Group = "央视"
            });

            var result = service.BulkUpdateChannels(
            [
                new ChannelBulkEditItem { Id = first.Id, Url = "rtsp://example.com/new1" },
                new ChannelBulkEditItem { Id = second.Id, Name = " 新名称 ", Group = " 卫视 " }
            ]);

            Assert.Equal(2, result.Succeeded);
            Assert.Equal(0, result.Failed);

            var reloaded = new ConfigurationService(directory).GetChannels().ToDictionary(channel => channel.Id);
            Assert.Equal("CCTV-1", reloaded[first.Id].Name);
            Assert.Equal("rtsp://example.com/new1", reloaded[first.Id].Url);
            Assert.Equal("央视", reloaded[first.Id].Group);
            Assert.Equal("新名称", reloaded[second.Id].Name);
            Assert.Equal("rtsp://example.com/2", reloaded[second.Id].Url);
            Assert.Equal("卫视", reloaded[second.Id].Group);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void BulkUpdateChannels_ClearsGroup()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var channel = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1",
                Group = "央视"
            });

            var result = service.BulkUpdateChannels(
            [
                new ChannelBulkEditItem { Id = channel.Id, ClearGroup = true }
            ]);

            Assert.Equal(1, result.Succeeded);
            Assert.Null(new ConfigurationService(directory).GetChannels().Single().Group);

            service.UpdateChannel(channel.Id, channel with { Group = "卫视" });
            service.BulkUpdateChannels(
            [
                new ChannelBulkEditItem { Id = channel.Id, Group = "" }
            ]);
            Assert.Null(new ConfigurationService(directory).GetChannels().Single().Group);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void BulkUpdateChannels_ReportsInvalidAndDuplicateItems()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var first = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1"
            });
            var second = service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-2",
                Url = "rtsp://example.com/2"
            });

            var result = service.BulkUpdateChannels(
            [
                new ChannelBulkEditItem { Id = 999, Url = "rtsp://example.com/9" },
                new ChannelBulkEditItem { Id = first.Id, Name = "  " },
                new ChannelBulkEditItem { Id = first.Id, Name = "重复项" },
                new ChannelBulkEditItem { Id = second.Id }
            ]);

            Assert.Equal(0, result.Succeeded);
            Assert.Equal(4, result.Failed);
            Assert.Contains(result.FailedItems, failure => failure.Id == 999 && failure.Message == "频道不存在");
            Assert.Contains(result.FailedItems, failure => failure.Id == first.Id && failure.Message == "频道名称不能为空");
            Assert.Contains(result.FailedItems, failure => failure.Id == first.Id && failure.Message == "频道 ID 重复");
            Assert.Contains(result.FailedItems, failure => failure.Id == second.Id && failure.Message == "没有要更新的字段");
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void GetAppConfig_MissingWriteRecordingLog_DefaultsToTrue()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "recsettings.json"), "{\"maxRecordingTasks\":2}");
            var service = new ConfigurationService(directory);

            Assert.True(service.GetAppConfig().WriteRecordingLog);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"maxRecordingTasks\":2}")]
    public void RtspOptions_DefaultToFalseAndPersistTrue(string? existingConfig)
    {
        var directory = CreateTempDirectory();
        try
        {
            if (existingConfig is not null)
            {
                File.WriteAllText(Path.Combine(directory, "recsettings.json"), existingConfig);
            }
            var service = new ConfigurationService(directory);
            Assert.False(service.GetAppConfigView().PreferRtspLiveRecording);
            Assert.False(service.GetAppConfigView().AllowRtspPlaybackExtension);
            service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                PreferRtspLiveRecording = true, AllowRtspPlaybackExtension = true
            });
            var reloaded = new ConfigurationService(directory);
            Assert.True(reloaded.GetAppConfigView().PreferRtspLiveRecording);
            Assert.True(reloaded.GetAppConfigView().AllowRtspPlaybackExtension);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void HlsPlaybackConcurrency_DefaultsForLegacyConfigAndPersists()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "recsettings.json"), "{\"maxRecordingTasks\":2}");
            var service = new ConfigurationService(directory);
            Assert.Equal(2, service.GetAppConfigView().HlsPlaybackConcurrency);
            service.UpdateAppConfig(new AppConfigUpdateRequest { HlsPlaybackConcurrency = 1 });
            Assert.Equal(1, new ConfigurationService(directory).GetAppConfig().HlsPlaybackConcurrency);
            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest { HlsPlaybackConcurrency = 9 }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_PersistsRecordingLogSwitch()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var updated = service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                MaxRecordingTasks = 2,
                RecordingTransport = "MP2T/RTP/TCP",
                WriteRecordingLog = false
            });

            Assert.False(updated.WriteRecordingLog);
            Assert.False(new ConfigurationService(directory).GetAppConfig().WriteRecordingLog);

            var preserved = service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                MaxRecordingTasks = 3,
                RecordingTransport = "MP2T/TCP"
            });
            Assert.False(preserved.WriteRecordingLog);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AddChannels_RejectsEmptyBatch()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);

            Assert.Throws<InvalidOperationException>(
                () => service.AddChannels(Array.Empty<ChannelImportItem>()));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void AddChannels_RejectsInvalidItemWithoutWriting()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            service.AddChannel(new ChannelConfig
            {
                Name = "CCTV-1",
                Url = "rtsp://example.com/1"
            });

            Assert.Throws<InvalidOperationException>(() => service.AddChannels(new List<ChannelImportItem>
            {
                new() { Name = "CCTV-2", Url = "http://udpxy.example.com:5140/rtp/239.1.1.2:8000" },
                new() { Name = " ", Url = "http://udpxy.example.com:5140/rtp/239.1.1.3:8000" }
            }));

            Assert.Single(service.GetChannels());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void DeleteChannels_DeletesExistingChannelsAndReportsMissingIds()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var first = service.AddChannel(new ChannelConfig { Name = "CCTV-1", Url = "rtsp://example.com/1" });
            var second = service.AddChannel(new ChannelConfig { Name = "CCTV-2", Url = "rtsp://example.com/2" });

            var result = service.DeleteChannels([first.Id, second.Id, 9999]);

            Assert.Equal(2, result.Succeeded);
            Assert.Equal(1, result.Failed);
            Assert.Equal([first.Id, second.Id], result.SucceededIds);
            Assert.Equal([9999], result.FailedIds);
            Assert.Empty(new ConfigurationService(directory).GetChannels());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_AppliesAllFieldsAndKeepsPasswordWhenEmpty()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);

            var updated = service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                Port = 9090,
                RecordPath = " D:/records ",
                Host = ["0.0.0.0", " 192.0.2.10 "],
                HuaweiTimeOffsetHours = 6,
                ZteTimeOffsetHours = -3,
                UseAuth = true,
                Username = " viewer ",
                Password = null,
                MaxRecordingTasks = 4,
                MaxAutoRetries = 5,
                RecordingTransport = "MP2T/RTP/TCP",
                WriteRecordingLog = false,
                TaskErrorLogMaxEntries = 5000,
                Epg = new EpgConfigUpdate
                {
                    Url = " http://epg.example.com/e.xml.gz ",
                    UpdateTime = "06:30",
                    RefreshIntervalHours = 1,
                    CacheDurationHours = 6
                }
            });

            Assert.Equal(9090, updated.Port);
            Assert.Equal("D:/records", updated.RecordPath);
            Assert.Equal(["0.0.0.0", "192.0.2.10"], updated.Host);
            Assert.Equal(6, updated.HuaweiTimeOffsetHours);
            Assert.Equal(-3, updated.ZteTimeOffsetHours);
            Assert.Equal(6, service.GetAppConfigView().HuaweiTimeOffsetHours);
            Assert.True(updated.UseAuth);
            Assert.Equal("viewer", updated.Username);
            Assert.Equal("admin", updated.Password); // 空密码保持原值
            Assert.Equal(4, updated.MaxRecordingTasks);
            Assert.Equal(5, updated.MaxAutoRetries);
            Assert.Equal(5, service.GetAppConfigView().MaxAutoRetries);
            Assert.Equal("MP2T/RTP/TCP", updated.RecordingTransport);
            Assert.False(updated.WriteRecordingLog);
            Assert.Equal(5000, updated.TaskErrorLogMaxEntries);
            Assert.Equal("http://epg.example.com/e.xml.gz", updated.Epg.Url);
            Assert.Equal("06:30", updated.Epg.UpdateTime);
            Assert.Equal(1, updated.Epg.RefreshIntervalHours);
            Assert.Equal(6, updated.Epg.CacheDurationHours);

            var reloaded = new ConfigurationService(directory).GetAppConfig();
            Assert.Equal(9090, reloaded.Port);
            Assert.Equal(5, reloaded.MaxAutoRetries);
            Assert.Equal(6, reloaded.HuaweiTimeOffsetHours);
            Assert.Equal(-3, reloaded.ZteTimeOffsetHours);
            Assert.Equal("viewer", reloaded.Username);
            Assert.Equal(1, reloaded.Epg.RefreshIntervalHours);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(6)]
    public void MaxAutoRetries_InvalidFileValueDisablesRetriesAndInvalidUpdateKeepsCurrentValue(int invalid)
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "recsettings.json"), $$"""{"maxAutoRetries":{{invalid}}}""");
            var service = new ConfigurationService(directory);
            Assert.Equal(0, service.GetAppConfigView().MaxAutoRetries);

            service.UpdateAppConfig(new AppConfigUpdateRequest { MaxAutoRetries = 2 });
            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest { MaxAutoRetries = invalid }));
            Assert.Equal(2, service.UpdateAppConfig(new AppConfigUpdateRequest()).MaxAutoRetries);
            Assert.Equal(0, service.UpdateAppConfig(new AppConfigUpdateRequest { MaxAutoRetries = 0 }).MaxAutoRetries);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_NormalizesSiteName()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            Assert.Equal("RTSP Hub", service.GetAppConfig().SiteName);

            var updated = service.UpdateAppConfig(new AppConfigUpdateRequest { SiteName = "  家庭直播  " });
            Assert.Equal("家庭直播", updated.SiteName);
            Assert.Equal("家庭直播", new ConfigurationService(directory).GetAppConfig().SiteName);

            var reset = service.UpdateAppConfig(new AppConfigUpdateRequest { SiteName = "   " });
            Assert.Equal("RTSP Hub", reset.SiteName);

            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { SiteName = new string('a', 41) }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_NormalizesTimeZone()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            Assert.Equal("Asia/Shanghai", service.GetAppConfig().TimeZone);

            var updated = service.UpdateAppConfig(new AppConfigUpdateRequest { TimeZone = " UTC " });
            Assert.Equal("UTC", updated.TimeZone);

            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { TimeZone = "Not/AZone" }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(-15)]
    [InlineData(15)]
    public void UpdateAppConfig_RejectsInvalidPlatformTimeOffsets(int offsetHours)
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);

            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest { HuaweiTimeOffsetHours = offsetHours }));
            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest { ZteTimeOffsetHours = offsetHours }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_ReportsOnlyStartupBoundFieldsAsRestartRequired()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);

            var view = service.GetAppConfigView();
            Assert.Empty(view.RestartRequiredFields);

            service.UpdateAppConfig(new AppConfigUpdateRequest { Port = 9090, RecordPath = "./other" });
            view = service.GetAppConfigView();
            Assert.Equal(["port"], view.RestartRequiredFields);

            service.UpdateAppConfig(new AppConfigUpdateRequest { Port = 8080, Host = ["127.0.0.1"] });
            view = service.GetAppConfigView();
            Assert.Equal(["host"], view.RestartRequiredFields);

            service.UpdateAppConfig(new AppConfigUpdateRequest { Host = ["0.0.0.0"] });
            view = service.GetAppConfigView();
            Assert.Empty(view.RestartRequiredFields);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_HandlesHttpsSettingsAndRestartRequirement()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            var view = service.GetAppConfigView();
            Assert.False(view.Https.Enabled);
            Assert.Equal(8443, view.Https.Port);

            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Https = new HttpsConfigUpdate { Enabled = true, Port = 8080 }
                }));
            Assert.Throws<InvalidOperationException>(() =>
                service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Https = new HttpsConfigUpdate { Port = 0 }
                }));

            service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                Https = new HttpsConfigUpdate { Enabled = true, Port = 9443 }
            });
            view = service.GetAppConfigView();
            Assert.True(view.Https.Enabled);
            Assert.Equal(9443, view.Https.Port);
            Assert.Equal(["https"], view.RestartRequiredFields);

            service.UpdateAppConfig(new AppConfigUpdateRequest
            {
                Https = new HttpsConfigUpdate { Enabled = false, Port = 8443 }
            });
            Assert.Empty(service.GetAppConfigView().RestartRequiredFields);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(70000)]
    public void UpdateAppConfig_RejectsInvalidPort(int port)
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { Port = port }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void UpdateAppConfig_RejectsInvalidTransportHostUpdateTimeAndRefreshInterval()
    {
        var directory = CreateTempDirectory();
        try
        {
            var service = new ConfigurationService(directory);

            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { RecordingTransport = "UDP" }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { Host = [" "] }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Epg = new EpgConfigUpdate { UpdateTime = "8:00" }
                }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Epg = new EpgConfigUpdate { RefreshIntervalHours = 0 }
                }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Epg = new EpgConfigUpdate { RefreshIntervalHours = 25 }
                }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest
                {
                    Epg = new EpgConfigUpdate { CacheDurationHours = 0 }
                }));
            Assert.Throws<InvalidOperationException>(
                () => service.UpdateAppConfig(new AppConfigUpdateRequest { TaskErrorLogMaxEntries = 10 }));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void GetAppConfig_DefaultMaxRecordingTasksIsFive()
    {
        var directory = CreateTempDirectory();
        try
        {
            var config = new ConfigurationService(directory).GetAppConfig();
            Assert.Equal(5, config.MaxRecordingTasks);
            Assert.Equal(0, config.MaxAutoRetries);
            Assert.Equal(8, config.HuaweiTimeOffsetHours);
            Assert.Equal(0, config.ZteTimeOffsetHours);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void GetAppConfig_NormalizesLegacyMissingFields()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "recsettings.json"), """
            {
              "port": 8080,
              "recordPath": "./records",
              "host": ["0.0.0.0"],
              "useAuth": false,
              "username": "admin",
              "password": "admin",
              "maxRecordingTasks": 1,
              "epg": { "url": "http://epg.example.com/e.xml" }
            }
            """);

            var config = new ConfigurationService(directory).GetAppConfig();

            Assert.Equal("MP2T/TCP", config.RecordingTransport);
            Assert.Equal(8, config.HuaweiTimeOffsetHours);
            Assert.Equal(0, config.ZteTimeOffsetHours);
            Assert.True(config.WriteRecordingLog);
            Assert.Equal(0, config.MaxAutoRetries);
            Assert.Equal(10_000, config.TaskErrorLogMaxEntries);
            Assert.Equal("08:00", config.Epg.UpdateTime);
            Assert.Equal(24, config.Epg.RefreshIntervalHours);
            Assert.Equal(24, config.Epg.CacheDurationHours);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void GetAppConfig_NormalizesInvalidEpgRefreshInterval()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "recsettings.json"), """
            {
              "epg": { "refreshIntervalHours": 0 }
            }
            """);

            var config = new ConfigurationService(directory).GetAppConfig();

            Assert.Equal(24, config.Epg.RefreshIntervalHours);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"rtsp-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
