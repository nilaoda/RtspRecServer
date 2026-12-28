using System.Net;
using RtspRecServer.Server.Services;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class MulticastScanTargetParserTests
{
    [Fact]
    public void Template_ExpandsThirdAndFourthOctetRangesAndPorts()
    {
        var request = new MulticastScanRequest
        {
            AddressMode = "template",
            AddressTemplate = "239.1.{1-3}.1",
            Ports = "5000,5002-5003",
            DurationSeconds = 1,
            Concurrency = 2
        };

        Assert.True(MulticastScanTargetParser.TryParse(request, out var targets, out var error), error);
        Assert.Equal(9, targets.Count);
        Assert.Contains(targets, target => target.GroupAddress.Equals(IPAddress.Parse("239.1.2.1")) && target.Port == 5003);
        Assert.Equal("239.1.3.1-5003", targets[^1].Id);
    }

    [Fact]
    public void Range_ExpandsInclusiveAddresses()
    {
        var request = new MulticastScanRequest
        {
            AddressMode = "range",
            StartAddress = "239.1.1.1",
            EndAddress = "239.1.1.3",
            Ports = "5000",
            DurationSeconds = 1,
            Concurrency = 1
        };

        Assert.True(MulticastScanTargetParser.TryParse(request, out var targets, out var error), error);
        Assert.Equal(["239.1.1.1", "239.1.1.2", "239.1.1.3"], targets.Select(target => target.GroupAddress.ToString()));
    }

    [Theory]
    [InlineData("template", "192.168.{1-2}.1", "5000")]
    [InlineData("template", "239.1.{1-254}.{1-254}", "5000")]
    [InlineData("range", "239.1.1.3", "5000")]
    [InlineData("template", "239.1.1.1", "0")]
    [InlineData("template", "239.1.1.1", "8000-7000")]
    public void RejectsInvalidAddressOrPort(string mode, string address, string ports)
    {
        var request = new MulticastScanRequest
        {
            AddressMode = mode,
            AddressTemplate = address,
            StartAddress = address,
            EndAddress = "239.1.1.1",
            Ports = ports,
            DurationSeconds = 1,
            Concurrency = 1
        };

        Assert.False(MulticastScanTargetParser.TryParse(request, out _, out var error));
        Assert.NotEmpty(error);
    }

    [Fact]
    public void BuildUrl_IncludesProtocolAndLocalAddress()
    {
        var group = IPAddress.Parse("239.1.2.1");
        var local = IPAddress.Parse("192.0.2.10");

        Assert.Equal("rtp://239.1.2.1:5003?localaddr=192.0.2.10",
            MulticastScanTargetParser.BuildUrl(group, 5003, isRtp: true, local));
        Assert.Equal("udp://@239.1.2.1:5003",
            MulticastScanTargetParser.BuildUrl(group, 5003, isRtp: false, localAddress: null));
    }
}
