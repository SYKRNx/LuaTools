using System.IO;
using System.Text.Json;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class PersonalSecurityTests
{
    private const string Profile = "[lua]\npaths = [\"config/stplug-in\"]\n[donate]\nenabled = false\n[update]\nenabled = false";
    private const string Store = "https://store.steampowered.com/app/123?l=english#reviews";
    private const string Socket = "ws://127.0.0.1:8080/devtools/page/AB12";
    private static bool Accepted(string? url, string? socket = Socket, string type = "page") =>
        CefInjectorService.AcceptTarget(new CefTabInfo { Type = type, Url = url, WebSocketDebuggerUrl = socket, Id = "AB12" });

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"DonateKeys\":true}")]
    [InlineData("{\"DonateKeys\":null}")]
    public void NoDonationEvenAfterLoadingOldPreferences(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
        Assert.False(settings.DonateKeys);
        Assert.Contains("\"DonateKeys\":false", JsonSerializer.Serialize(settings));
        Assert.Null(typeof(AppSettings).Assembly.GetType("LuaToolsGui.Services.AnalyticsService"));
        Assert.Null(typeof(AppSettings).Assembly.GetType("LuaToolsGui.Services.DonateKeysService"));
    }

    [Fact]
    public void StoreAndLocalDebugOnly()
    {
        Assert.True(Accepted(Store));
        Assert.True(Accepted("https://STORE.steampowered.com:443/", Socket.Replace("127.0.0.1", "localhost")));
        Assert.False(Accepted(Store, Socket, "iframe"));
        using var policy = CefInjectorService.LocalHandler();
        Assert.False(policy.AllowAutoRedirect);
        Assert.False(policy.UseProxy);
        Assert.False(policy.UseCookies);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://store.steampowered.com.example.org")]
    [InlineData("https://example.org/?store.steampowered.com")]
    [InlineData("http://store.steampowered.com")]
    [InlineData("https://store.steampowered.com:444/")]
    [InlineData("https://store.steampowered.com@elsewhere.example")]
    [InlineData("https://elsewhere.example@store.steampowered.com/")]
    [InlineData("https://@store.steampowered.com/")]
    [InlineData("https://store.steampowered.com\\other")]
    [InlineData("https://store.steampowered.com./")]
    public void RejectUntrustedOrigin(string? url) => Assert.False(Accepted(url));

    [Theory]
    [InlineData(null)]
    [InlineData("ws://example.org:8080/devtools/page/AB12")]
    [InlineData("ws://127.0.0.1:6767/devtools/page/AB12")]
    [InlineData("ws://127.0.0.1:8080/devtools/page/AB13")]
    [InlineData("ws://localhost:8080/devtools/page/AB12?extra")]
    [InlineData("ws://127.0.0.1:8080/devtools/browser/AB12")]
    public void RejectUnexpectedDebugger(string? url) => Assert.False(Accepted(Store, url));

    [Fact]
    public void AcceptPersonalProfile() =>
        Assert.True(PluginSecurity.PersonalProfile("# personal\r\n" + Profile.Replace("\n", "\r\n")));

    [Theory]
    [InlineData("")]
    [InlineData("[donate]\nenabled = false")]
    [InlineData("[update]\nenabled = false")]
    [InlineData("[donate]\nenabled=true\n[update]\nenabled=false")]
    [InlineData("[donate]\nenabled=false\n[update]\nenabled=true")]
    [InlineData(Profile + "\n[donate]\nenabled=true")]
    [InlineData(Profile + "\nenabled=true")]
    [InlineData(Profile + "\n[inject]")]
    [InlineData(Profile + "\ninvalid")]
    public void RejectChangedOrAmbiguousProfile(string toml) => Assert.False(PluginSecurity.PersonalProfile(toml));

    [Fact]
    public void CheckEvenInCustomModeWithoutModifyingFiles()
    {
        var dir = Directory.CreateTempSubdirectory("LuaTools-security-");
        try
        {
            string path = dir.FullName;
            string Inspect() => PluginSecurity.Inspect(path, path, false);
            Assert.Empty(Inspect());
            Assert.Contains("opensteamtool.toml", PluginSecurity.Inspect(path, path, true));
            File.WriteAllText(Path.Combine(path, "winmm.dll"), "unknown");
            Assert.Contains("winmm.dll", Inspect());
            Assert.Contains("winmm_real.dll", Inspect());
            Assert.Contains("luatools.js", Inspect());
            Assert.False(PluginSecurity.IsKnownFrontend([0,1,2]));
            var config = Path.Combine(path, "opensteamtool.toml");
            File.WriteAllText(config, Profile);
            Assert.Contains("OpenSteamTool.dll", Inspect());
            Assert.DoesNotContain("Pengaturan", Inspect());
            File.AppendAllText(config, "\n[update]");
            Assert.Contains("Pengaturan", Inspect());
            Assert.Equal(Profile + "\n[update]", File.ReadAllText(config));
            File.WriteAllBytes(config, new byte[65537]);
            Assert.Contains("tidak terbaca", Inspect());
        }
        finally { dir.Delete(true); }
    }
}
