using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace LuaToolsGui.Services;

// Local-only. Operate solely on the reviewed Steam folder and on the interactive user's rights.
internal static class LocalProtection
{
    internal const string Home = @"C:\Program Files (x86)\Steam";
    internal const string Config = "opensteamtool.toml";
    internal static bool Applies(string? root) =>
        string.Equals(Home, root?.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    internal static bool MatchesReviewedConfig(Stream input)
    {
        if (input.Length > 65536) return false;
        input.Position = 0;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input)) ==
            "BEC586180EE2F1B54D4263CFBFBA193325FDF3E20619E5DECC761C4E15950E94";
    }

    private static readonly object Gate = new();
    private static readonly SecurityIdentifier User = WindowsIdentity.GetCurrent().User!;
    private const FileSystemRights Deny = FileSystemRights.WriteData |
        FileSystemRights.AppendData | FileSystemRights.Delete;
    private static FileSystemAccessRule Rule(bool folder) =>
        new(User, Deny | (folder ? FileSystemRights.DeleteSubdirectoriesAndFiles : 0),
            AccessControlType.Deny);

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint Links;
        public byte DeletePending, Directory;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int kind,
        out StandardInfo info, int size);

    private static void Plain(string path, bool dir)
    {
        var flags = File.GetAttributes(path);
        if (flags.HasFlag(FileAttributes.ReparsePoint) || flags.HasFlag(FileAttributes.Directory) != dir)
            throw new IOException("Lokasi tidak biasa atau tautan. Periksa " + Path.GetFileName(path));
    }

    private static IEnumerable<FileSystemInfo> Targets(string root)
    {
        string config = Path.Combine(root, "config");
        string lua = Path.Combine(config, "stplug-in");
        Plain(root, true);
        Plain(config, true);
        Plain(lua, true);
        yield return new DirectoryInfo(lua);
        yield return new FileInfo(Path.Combine(root, Config));
        foreach (var item in new DirectoryInfo(lua).EnumerateFileSystemInfos())
        {
            if (item is not FileInfo f || !f.Extension.Equals(".lua", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Folder Lua berisi item lain. Periksa sebelum mengunci.");
            yield return f;
        }
    }

    private static FileSystemSecurity Access(FileSystemInfo item) =>
        item is DirectoryInfo dir ? dir.GetAccessControl(AccessControlSections.Access)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);

    private static bool HasLock(FileSystemSecurity acl, bool folder)
    {
        var rule = Rule(folder);
        bool present = false;
        foreach (FileSystemAccessRule entry in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
        {
            if (!entry.IdentityReference.Equals(User) || entry.AccessControlType != AccessControlType.Deny) continue;
            if (entry.FileSystemRights != rule.FileSystemRights || entry.InheritanceFlags != InheritanceFlags.None ||
                entry.PropagationFlags != PropagationFlags.None || present)
                throw new IOException("Ada izin khusus lain. Izin tersebut tidak diubah.");
            present = true;
        }
        return present;
    }

    private static void Change(FileSystemInfo item, bool locked)
    {
        bool folder = item is DirectoryInfo;
        Plain(item.FullName, folder);
        var acl = Access(item);
        if (HasLock(acl, folder) == locked) return;
        if (locked) acl.AddAccessRule(Rule(folder));
        else acl.RemoveAccessRuleSpecific(Rule(folder));
        if (item is DirectoryInfo dir) dir.SetAccessControl((DirectorySecurity)acl);
        else ((FileInfo)item).SetAccessControl((FileSecurity)acl);
    }

    internal enum Mode { Open, Partial, Locked }
    internal static Mode Status(string root)
    {
        lock (Gate)
        {
            var states = Targets(root).Select(i => {
                Plain(i.FullName, i is DirectoryInfo);
                return HasLock(Access(i), i is DirectoryInfo);
            }).Distinct().ToArray();
            return states.Length != 1 ? Mode.Partial : states[0] ? Mode.Locked : Mode.Open;
        }
    }

    internal static void Set(string root, bool locked, Func<bool> running)
    {
        lock (Gate)
        {
            if (!locked && running()) throw new IOException("Keluar dari Steam terlebih dahulu.");
            var handles = new List<FileStream>();
            var changed = new Stack<FileSystemInfo>();
            try
            {
                var targets = Targets(root).ToArray();
                // Keep the checked files readable but deny replacement throughout the transaction.
                foreach (var file in targets.OfType<FileInfo>())
                {
                    Plain(file.FullName, false);
                    var input = File.OpenRead(file.FullName);
                    handles.Add(input);
                    if (!GetFileInformationByHandleEx(input.SafeFileHandle, 1, out var info,
                        Marshal.SizeOf<StandardInfo>()) || info.Links != 1)
                        throw new IOException("Tidak dapat memastikan file tunggal. Periksa " + file.Name);
                    if (!locked) continue;
                    if (file.Name.Equals(Config, StringComparison.OrdinalIgnoreCase))
                    {
                        string text = new System.Text.UTF8Encoding(false, true)
                            .GetString(PluginSecurity.ReadLimited(file.FullName, 65536));
                        string risk = PluginSecurity.ConfigurationRisk(text);
                        if (risk.Length > 0) throw new InvalidDataException(risk);
                    }
                    else LuaGuard.Read(file.FullName);
                }
                foreach (var item in locked ? targets.AsEnumerable() : targets.Reverse())
                {
                    if (HasLock(Access(item), item is DirectoryInfo) == locked) continue;
                    Change(item, locked);
                    changed.Push(item);
                }
                if (!locked && running()) throw new IOException("Steam dibuka. Buka kunci dibatalkan.");
                if (Status(root) != (locked ? Mode.Locked : Mode.Open)
                    || !Targets(root).Select(t => t.FullName).ToHashSet().SetEquals(targets.Select(t => t.FullName)))
                    throw new IOException("Isi atau izin folder berubah. Periksa kembali.");
            }
            catch
            {
                bool failed = false;
                while (changed.TryPop(out var item))
                    try { Change(item, !locked); } catch { failed = true; }
                if (failed) throw new IOException("Izin belum pulih seluruhnya. Periksa kunci sebelum membuka Steam.");
                throw;
            }
            finally { foreach (var h in handles) h.Dispose(); }
        }
    }

    internal static PluginSecurity.Result WithLock(string? path, PluginSecurity.Result scan)
    {
        if (!Applies(path) || scan.Blocked) return scan;
        return Status(Home) == Mode.Locked ? scan :
            new("Kunci Lua dan konfigurasi belum lengkap. Pilih Periksa & kunci sebelum membuka Steam.", "");
    }
}

