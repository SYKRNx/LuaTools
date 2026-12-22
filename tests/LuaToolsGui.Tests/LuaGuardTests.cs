using System.IO;
using System.IO.Compression;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class LuaGuardTests : IDisposable
{
    private const string Original = "addappid(42)\r\n-- original";
    private const string Invalid = "addappid(42)\nunknown()";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("LuaGuardTests-");
    private readonly string dir, live, source;
    private readonly LuaInstaller installer;
    private readonly LuaVault vault;
    private int installed;

    public LuaGuardTests()
    {
        var settings = new SettingsService(new AppSettings { SteamPathOverride = root.FullName });
        var steam = new SteamService(settings);
        dir = steam.StPlugInDir!;
        Assert.StartsWith(root.FullName, dir);
        Directory.CreateDirectory(dir);
        live = Path.Combine(dir, "42.lua");
        File.WriteAllText(live, Original);
        source = Path.Combine(root.FullName, "incoming.lua");
        vault = new LuaVault(() => dir, Path.Combine(root.FullName, "vault"));
        installer = new LuaInstaller(steam,settings,new CacheService(Path.Combine(root.FullName,"cache")),vault);
        installer.Installed += _ => installed++;
    }

    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("unknown()")]
    [InlineData("addappid(42); another()")]
    [InlineData("other();addappid(42)")]
    [InlineData("addappid(f())")]
    [InlineData("addappid(42)\n--[=[x]=] other()")]
    [InlineData("addappid(42) -- note\rhidden()")]
    [InlineData("addappid(42)\0")]
    [InlineData("addappid(42)\u001a")]
    [InlineData("addappid(42)\nreturn 1")]
    [InlineData("setManifestid(42,\"1\"); extra()")]
    [InlineData("addtoken(42,\"xyz\")")]
    [InlineData("-- only comment")]
    [InlineData("")]
    public void BlockUnexpectedText(string text)
    {
        Assert.Throws<InvalidDataException>(() => LuaGuard.Validate(text));
    }

    [Fact]
    public void StrictBytes()
    {
        File.WriteAllBytes(source,[0xff,0xfe,0x00]);
        Assert.Throws<InvalidDataException>(() => LuaGuard.Read(source));
        File.WriteAllBytes(source,new byte[LuaGuard.MaxBytes+1]);
        Assert.Throws<InvalidDataException>(() => LuaGuard.Read(source));
        Assert.Throws<InvalidDataException>(() => LuaGuard.Validate("addappid(42) --"+new string('x',4096)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectBeforeReplacing(bool locked)
    {
        File.WriteAllText(source, Invalid);
        var result=installer.InstallLua(source,42,locked);
        Assert.Contains("baris 2",result.Error);
        Assert.Equal(Original,File.ReadAllText(live));
        Assert.Equal(0,installed);
        Assert.Single(Directory.GetFiles(dir));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ZipRejectedBeforeAnyWrite(bool duplicate)
    {
        using (var zip=ZipFile.Open(source,ZipArchiveMode.Create))
        {
            zip.CreateEntry("a.manifest");
            if (duplicate) Add(zip,"a.lua",Original);
            Add(zip,"sub/42.LUA",Invalid);
        }
        Assert.StartsWith("Lua diblokir",installer.InstallZip(source,42).Error);
        Assert.False(File.Exists(Path.Combine(root.FullName,"depotcache","a.manifest")));
        Assert.Equal(Original,File.ReadAllText(live));
        Assert.Equal(0,installed);
    }

    private static void Add(ZipArchive zip,string name,string text)
    {
        using var writer=new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandardDataSurvives(bool zipped)
    {
        const string text="-- Café\r\naddappid(42, 1, \"aabb\") -- test\r\naddtoken(42,\"123\")\nsetManifestid(42, \"11\", 1)";
        if (zipped)
        {
            using var zip=ZipFile.Open(source,ZipArchiveMode.Create);
            Add(zip,"42.lua",text);
        }
        else File.WriteAllText(source,text);
        var result=zipped?installer.InstallZip(source,42):installer.InstallLua(source,42);
        Assert.True(result.LuaInstalled,result.Error);
        Assert.Equal(text.Replace("setManifestid","-- setManifestid"),File.ReadAllText(live));
        Assert.Equal(1,installed);
        Assert.Single(Directory.GetFiles(dir));
    }

    [Fact]
    public void RejectEditorAndStoredVersion()
    {
        Assert.False(vault.WriteLive(42,Invalid,out var problem));
        Assert.StartsWith("Lua diblokir",problem);
        File.WriteAllText(source,Invalid);
        var variant=vault.Capture(42,source,LuaVariantKind.Preset);
        Assert.NotNull(variant);
        Assert.False(vault.Apply(42,variant,out var blocked));
        Assert.StartsWith("Lua diblokir",blocked);
        Assert.Equal(Original,File.ReadAllText(live));
    }

    [Fact]
    public void ExistingFileReportedOnly()
    {
        Assert.Null(LuaGuard.CheckFolder(dir));
        File.WriteAllText(live,Invalid);
        Assert.Contains("42.lua",LuaGuard.CheckFolder(dir));
        Assert.Equal(Invalid,File.ReadAllText(live));
    }
}
