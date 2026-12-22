using System.Net;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public class HttpServerSecurityTests
{
    private const string Token = "valid-session-token";

    [Fact]
    public void AuthorizesOnlyInternalLoopbackRequestsWithSessionToken()
    {
        Assert.True(HttpServerService.IsAuthorizedRequest(
            "127.0.0.1", 6767, IPAddress.Loopback, null, Token, Token));
    }

    [Theory]
    [InlineData("localhost", 6767, "127.0.0.1", null, "valid-session-token")]
    [InlineData("127.0.0.1", 6768, "127.0.0.1", null, "valid-session-token")]
    [InlineData("127.0.0.1", 6767, "192.168.1.10", null, "valid-session-token")]
    [InlineData("127.0.0.1", 6767, "127.0.0.1", "https://store.steampowered.com", "valid-session-token")]
    [InlineData("127.0.0.1", 6767, "127.0.0.1", null, "wrong-token")]
    public void RejectsUntrustedRequests(string host, int port, string remoteAddress, string? origin, string token)
    {
        Assert.False(HttpServerService.IsAuthorizedRequest(
            host, port, IPAddress.Parse(remoteAddress), origin, token, Token));
    }
}
