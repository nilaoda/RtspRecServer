using RtspRecServer.Server.Services;

namespace RtspRecServer.Tests.Services;

public class StartupOptionsTests
{
    [Fact]
    public void Parse_NoHttpsArgs_LeavesRemainingUntouched()
    {
        var options = StartupOptions.Parse(["--urls", "http://localhost:5000"]);

        Assert.Null(options.HttpsEnabled);
        Assert.Null(options.HttpsPort);
        Assert.Equal(["--urls", "http://localhost:5000"], options.RemainingArgs);
    }

    [Fact]
    public void Parse_HttpsFlags_RemovesThemFromRemainingArgs()
    {
        var options = StartupOptions.Parse(["--https", "--https-port", "9443", "--urls", "http://0.0.0.0:8080"]);

        Assert.True(options.HttpsEnabled);
        Assert.Equal(9443, options.HttpsPort);
        Assert.Equal(["--urls", "http://0.0.0.0:8080"], options.RemainingArgs);
    }

    [Fact]
    public void Parse_HttpsPortAloneEnablesHttps()
    {
        var options = StartupOptions.Parse(["--https-port=8443"]);

        Assert.True(options.HttpsEnabled);
        Assert.Equal(8443, options.HttpsPort);
        Assert.Empty(options.RemainingArgs);
    }

    [Fact]
    public void Parse_RejectsInvalidValues()
    {
        Assert.Throws<InvalidOperationException>(() => StartupOptions.Parse(["--https-port"]));
        Assert.Throws<InvalidOperationException>(() => StartupOptions.Parse(["--https-port=70000"]));
        Assert.Throws<InvalidOperationException>(() => StartupOptions.Parse(["--https=maybe"]));
    }
}
