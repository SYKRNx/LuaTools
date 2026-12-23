using System.IO;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class GuardSessionTests
{
    [Fact]
    public void LaunchBeforeSteamDoesNotExit()
    {
        var session = new SteamSession();
        Assert.Null(session.Observe(false, 0));
        Assert.Null(session.Observe(false, 300_000));
        Assert.False(session.SeenSteam);
    }

    [Fact]
    public void LivingSteamIncludingTrayDoesNotExit()
    {
        var session = new SteamSession();
        Assert.Null(session.Observe(true, 1));
        Assert.Null(session.Observe(true, 600_000));
        Assert.True(session.SeenSteam);
    }

    [Fact]
    public void ExitAfterContinuousAbsence()
    {
        var session = new SteamSession();
        session.Observe(true, 0);
        Assert.Equal(30, session.Observe(false, 1000));
        Assert.Equal(1, session.Observe(false, 30_999));
        Assert.Equal(0, session.Observe(false, 31_000));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(null, false)]
    [InlineData(false, true)]
    public void RestartFailedProbeOrInstallCancelsPendingExit(bool? running, bool installing)
    {
        var session = new SteamSession();
        session.Observe(true, 1);
        session.Observe(false, 2);
        Assert.Null(session.Observe(running, 30_002, installing));
        Assert.Equal(30, session.Observe(false, 30_003));
        Assert.Equal(0, session.Observe(false, 60_003));
    }

    [Theory]
    [InlineData("cloud_redirect.dll")]
    [InlineData("OpenSteamTool.dll")]
    [InlineData("winmm.dll")]
    [InlineData("xinput1_4.dll")]
    [InlineData("dwmapi.dll")]
    [InlineData("opensteamtool.toml")]
    [InlineData("winmm_real.dll")]
    public void UnexpectedComponentsBlockEvenInCustomMode(string filename)
    {
        var dir = Directory.CreateTempSubdirectory("GuardTest");
        try
        {
            var path = Path.Combine(dir.FullName, filename);
            File.WriteAllText(path, "unexpected");
            var result = PluginSecurity.Review(dir.FullName, dir.FullName, false, null);
            Assert.True(result.Blocked);
            Assert.Equal("unexpected", File.ReadAllText(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void RescanTracksChangesWithoutRunningOrRemovingLua()
    {
        var dir = Directory.CreateTempSubdirectory("GuardTest");
        try
        {
            PluginSecurity.Result Scan() => PluginSecurity.Review(dir.FullName, dir.FullName, false, null);
            Assert.False(Scan().Blocked);
            var folder = dir.CreateSubdirectory("config/stplug-in");
            var path = Path.Combine(folder.FullName, "test.lua");
            File.WriteAllText(path, "addappid(42)");
            Assert.False(Scan().Blocked);
            File.WriteAllText(path, "unknown()");
            Assert.True(Scan().Blocked);
            Assert.Equal("unknown()", File.ReadAllText(path));
            File.WriteAllText(path, "addappid(42)");
            Assert.False(Scan().Blocked);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void StaleProtocolIsBlocked()
    {
        var dir = Directory.CreateTempSubdirectory("GuardTest");
        try
        {
            Assert.True(PluginSecurity.Review(dir.FullName, dir.FullName, false, "unrecognized").Blocked);
            Assert.True(PluginSecurity.Review(null, dir.FullName, false, null).Blocked);
            Assert.False(new PluginSecurity.Result("", "DLL terdeteksi").Blocked);
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("\r")]
    [InlineData("\uFEFF\uFEFF")]
    public void RejectAmbiguousConfig(string prefix) =>
        Assert.False(PluginSecurity.PersonalProfile(prefix + "[donate]\nenabled=false\n[update]\nenabled=false"));
}
