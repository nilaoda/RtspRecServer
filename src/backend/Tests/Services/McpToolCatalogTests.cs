using System.Reflection;
using ModelContextProtocol.Server;
using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Mcp;

namespace RtspRecServer.Tests.Services;

public class McpToolCatalogTests
{
    [Fact]
    public void ControlToolCatalogMatchesDeclaredWriteTools()
    {
        var tools = typeof(McpToolCatalog).Assembly.GetTypes()
            .Where(type => type.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
            .Select(method => method.GetCustomAttribute<McpServerToolAttribute>())
            .Where(attribute => attribute is not null)
            .Select(attribute => attribute!)
            .ToList();

        Assert.NotEmpty(tools);
        Assert.All(tools, tool =>
        {
            var control = McpToolCatalog.IsControl(tool.Name);
            Assert.Equal(!tool.ReadOnly, control);
        });
    }

    [Fact]
    public void FormattingMasksCredentialsAndParsesBusinessTime()
    {
        Assert.Equal(
            "rtsp://example.com/stream?user=hidden",
            McpToolFormatting.SanitizeUrl("rtsp://admin:secret@example.com/stream?user=hidden"));
        Assert.Equal(
            "https://example.com/live?token=***&user=hidden",
            McpToolFormatting.SanitizeUrl("https://admin:secret@example.com/live?token=abc123&user=hidden"));
        Assert.Equal(
            "http://udpxy.example.com:5140/rtp/239.1.1.1:8000",
            McpToolFormatting.SanitizeUrl("http://udpxy.example.com:5140/rtp/239.1.1.1:8000"));
        var timeZone = ConfigurationService.ResolveTimeZone("Asia/Shanghai");
        Assert.True(McpToolFormatting.TryParseTime("2026-12-18T20:00:00", timeZone, out var time));
        Assert.Equal(DateTimeOffset.Parse("2026-12-18T12:00:00Z"), time);
    }
}
