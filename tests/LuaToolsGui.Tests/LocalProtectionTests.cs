using System.IO;
using System.Security.AccessControl;
using LuaToolsGui.Services;
using Xunit;

namespace LuaToolsGui.Tests;

public sealed class LocalProtectionTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("LuaProtection-").FullName;
    private string Folder => Path.Combine(root, "config", "stplug-in");
    private string Script => Path.Combine(Folder, "42.lua");
    private string Config => Path.Combine(root, LocalProtection.Config);
    private const string Profile = "[lua]\npaths = [\"config/stplug-in\"]\n[donate]\nenabled = false\n[update]\nenabled = false";
    public LocalProtectionTests()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Script, "addappid(42)");
        File.WriteAllText(Config, Profile);
    }
    public void Dispose()
    {
        foreach (var f in Directory.GetFiles(Folder).Where(f => !f.EndsWith(".lua"))) File.Delete(f);
        LocalProtection.Set(root, false, () => false);
        Directory.Delete(root, true);
    }
    private string[] Permissions() => new [] {
        new DirectoryInfo(Folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access),
        new FileInfo(Script).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access),
        new FileInfo(Config).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access)
    };
    [Fact]
    public void LockThenUnlockPreservesReadAndRestoresPermissions()
    {
        var original = Permissions();
        LocalProtection.Set(root,true,()=>false);
        LocalProtection.Set(root,true,()=>false);
        Assert.Equal(LocalProtection.Mode.Locked, LocalProtection.Status(root));
        Assert.Equal(Profile,File.ReadAllText(Config));
        Assert.Equal("addappid(42)",LuaGuard.Read(Script));
        Assert.Throws<UnauthorizedAccessException>(()=>File.WriteAllText(Path.Combine(Folder,"other.lua"),"data"));
        Assert.Throws<UnauthorizedAccessException>(()=>File.AppendAllText(Script,"changed"));
        Assert.Throws<UnauthorizedAccessException>(()=>File.WriteAllText(Config,"changed"));
        Assert.Throws<UnauthorizedAccessException>(()=>File.Delete(Script));
        Assert.Throws<IOException>(()=>LocalProtection.Set(root,false,()=>true));
        Assert.Equal(LocalProtection.Mode.Locked, LocalProtection.Status(root));
        int calls = 0;
        Assert.Throws<IOException>(()=>LocalProtection.Set(root,false,()=>++calls>1));
        Assert.Equal(LocalProtection.Mode.Locked, LocalProtection.Status(root));
        LocalProtection.Set(root,false,()=>false);
        Assert.Equal(original,Permissions());
        LuaGuard.Publish(Path.Combine(Folder,"43.lua"),"addappid(43)");
        Assert.Equal(LocalProtection.Mode.Open, LocalProtection.Status(root));
    }
    [Theory]
    [InlineData("[[inject]]")]
    [InlineData("[[ \"inject\" ]]")]
    [InlineData("inject = []")]
    [InlineData("[inject]")]
    public void AdditionalDllSettingDetected(string change)
    {
        File.AppendAllText(Config,"\n"+change);
        Assert.Contains("DLL tambahan",PluginSecurity.ConfigurationRisk(File.ReadAllText(Config)));
        Assert.Throws<InvalidDataException>(()=>LocalProtection.Set(root,true,()=>false));
        Assert.Equal(LocalProtection.Mode.Open, LocalProtection.Status(root));
    }
    [Fact]
    public void UnsafeFileRejected()
    {
        File.WriteAllText(Script,"unknown()");
        Assert.Throws<InvalidDataException>(()=>LocalProtection.Set(root,true,()=>false));
        Assert.Equal(LocalProtection.Mode.Open,LocalProtection.Status(root));
        Assert.Equal("unknown()",File.ReadAllText(Script));
    }

    [Fact]
    public void ConfigReplacementAndChangeAreChecked()
    {
        using var file = File.OpenRead(Config);
        Assert.False(LocalProtection.MatchesReviewedConfig(file));
        Assert.False(LocalProtection.MatchesReviewedConfig(file));
        Assert.Throws<UnauthorizedAccessException>(()=>File.Move(Script, Config, overwrite:true));
        Assert.Equal(Profile, File.ReadAllText(Config));
    }

    [Fact]
    public void PartialLockIsDetectedAndCanBeCompleted()
    {
        LocalProtection.Set(root,true,()=>false);
        var f = new FileInfo(Script);
        var acl = f.GetAccessControl();
        foreach(FileSystemAccessRule rule in acl.GetAccessRules(true,false,typeof(System.Security.Principal.SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Deny) acl.RemoveAccessRuleSpecific(rule);
        f.SetAccessControl(acl);
        Assert.Equal(LocalProtection.Mode.Partial,LocalProtection.Status(root));
        LocalProtection.Set(root,true,()=>false);
        Assert.Equal(LocalProtection.Mode.Locked,LocalProtection.Status(root));
    }
}

