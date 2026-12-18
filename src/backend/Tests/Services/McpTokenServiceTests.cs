using RtspRecServer.Server.Services;
using RtspRecServer.Server.Services.Mcp;
using RtspRecServer.Shared;

namespace RtspRecServer.Tests.Services;

public class McpTokenServiceTests
{
    [Fact]
    public void TokensAreScopedSignedAndRevokedByKeyResetOrCredentialChange()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-mcp-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var service = new McpTokenService(configuration);

            Assert.Throws<InvalidOperationException>(() =>
                service.Issue(new McpTokenRequest { Scope = "read" }));

            configuration.UpdateAppConfig(new AppConfigUpdateRequest { UseAuth = true, Password = "initial" });
            Assert.False(configuration.GetAppConfigView().HasMcpSigningKey);

            var read = service.Issue(new McpTokenRequest { Scope = "read", ExpiresInDays = 30 });
            Assert.Equal("read", read.Scope);
            Assert.NotNull(read.ExpiresAt);
            Assert.True(service.TryValidate(read.Token, out var readIdentity));
            Assert.Equal(McpTokenScope.Read, readIdentity.Scope);
            Assert.Equal(read.ExpiresAt, readIdentity.ExpiresAt);
            Assert.True(configuration.GetAppConfigView().HasMcpSigningKey);

            // 修改权限或有效期都会破坏签名。
            Assert.False(service.TryValidate(read.Token.Replace(".read.", ".control."), out _));
            var parts = read.Token.Split('.');
            Assert.False(service.TryValidate($"mcp1.read.0.{parts[3]}", out _));
            Assert.False(service.TryValidate(read.Token + "x", out _));
            Assert.False(service.TryValidate(null, out _));

            var control = service.Issue(new McpTokenRequest { Scope = "control", ExpiresInDays = 0 });
            Assert.Null(control.ExpiresAt);
            Assert.True(service.TryValidate(control.Token, out var controlIdentity));
            Assert.Equal(McpTokenScope.Control, controlIdentity.Scope);

            Assert.Throws<InvalidOperationException>(() =>
                service.Issue(new McpTokenRequest { Scope = "admin" }));
            Assert.Throws<InvalidOperationException>(() =>
                service.Issue(new McpTokenRequest { Scope = "read", ExpiresInDays = -1 }));

            configuration.RotateMcpSigningKey();
            Assert.False(service.TryValidate(read.Token, out _));
            Assert.False(service.TryValidate(control.Token, out _));

            var fresh = service.Issue(new McpTokenRequest { Scope = "read" });
            Assert.True(service.TryValidate(fresh.Token, out _));

            configuration.UpdateAppConfig(new AppConfigUpdateRequest { Password = "changed" });
            Assert.False(service.TryValidate(fresh.Token, out _));
            Assert.False(configuration.GetAppConfigView().HasMcpSigningKey);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExpiredTokenIsRejected()
    {
        var directory = Directory.CreateTempSubdirectory("rtsp-mcp-exp-");
        try
        {
            var configuration = new ConfigurationService(directory.FullName);
            var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var issuer = new McpTokenService(configuration, () => now);
            configuration.UpdateAppConfig(new AppConfigUpdateRequest { UseAuth = true });

            var issued = issuer.Issue(new McpTokenRequest { Scope = "read", ExpiresInDays = 1 });
            Assert.True(issuer.TryValidate(issued.Token, out _));

            var exactlyAtExpiry = new McpTokenService(configuration, () => issued.ExpiresAt!.Value);
            Assert.True(exactlyAtExpiry.TryValidate(issued.Token, out _));

            var afterExpiry = new McpTokenService(configuration, () => issued.ExpiresAt!.Value.AddSeconds(1));
            Assert.False(afterExpiry.TryValidate(issued.Token, out _));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
