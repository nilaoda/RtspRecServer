using RtspRecServer.Server.Services;

namespace RtspRecServer.Tests.Services;

public class UpdateCheckServiceTests
{
    [Theory]
    [InlineData("https://github.com/nilaoda/RtspRecServer/releases/tag/v0.0.13", "0.0.13")]
    [InlineData("https://github.com/nilaoda/RtspRecServer/releases/tag/0.0.13", "0.0.13")]
    [InlineData("https://github.com/nilaoda/RtspRecServer/releases/tag/v0.0.13-beta", "0.0.13")]
    [InlineData("v1.2.3", "1.2.3")]
    public void ParseVersion_ExtractsTagVersion(string value, string expected)
    {
        Assert.Equal(Version.Parse(expected), UpdateCheckService.ParseVersion(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://github.com/nilaoda/RtspRecServer/releases/latest")]
    [InlineData("https://github.com/nilaoda/RtspRecServer/releases/tag/not-a-version")]
    public void ParseVersion_ReturnsNullForInvalidValue(string? value)
    {
        Assert.Null(UpdateCheckService.ParseVersion(value));
    }
}
