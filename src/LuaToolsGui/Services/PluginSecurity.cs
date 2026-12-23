using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace LuaToolsGui.Services;

/// <summary>Read-only checks. Hash matches identify specific builds, not their safety.</summary>
internal static class PluginSecurity
{
    // LTSP v2.2 and BetterSteamTools v1.1.1. Never learn trusted values from the installation.
    private const string Frontend = "ABAA848120A48CD63AA7B5C82C476D6A98080A910F66AD7253C50B8B2E275795";
    private const string Loader = "DC1594774D3003F7C82FBCDAAC4CC9BBC81D7EE2AB82DD5F47C4F04CC3BD8236";
    private static readonly Dictionary<string, string> Bst = new()
    {
        ["OpenSteamTool.dll"] = "BA1175F6750B15AE4E2F62234910FA004CC07A0A82A0DD71F95A35AF460357D4",
        ["xinput1_4.dll"] = "DBEEEEA0B080F743A47FB902F03FF1B623493AA31668DA049995E2DCC52B69F6",
        ["dwmapi.dll"] = "EC2667397B85D4215A2BE45A5B0709501879FCC17F6B9C2E527C6BD7C3FAB8BA"
    };

    internal static byte[] ReadLimited(string path, int limit)
    {
        using var input = File.OpenRead(path);
        if (input.Length > limit) throw new IOException("File too large");
        var bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw new IOException("File changed");
        return bytes;
    }

    internal static bool IsKnownFrontend(byte[] data) => Digest(data) == Frontend;
    private static string Digest(byte[] data) => Convert.ToHexString(SHA256.HashData(data));
    private static string? FileDigest(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return stream.Length <= 32 * 1024 * 1024 ? Convert.ToHexString(SHA256.HashData(stream)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Recognize only the simple personal profile. Ambiguous, duplicate, multiline or
    // additional settings get a warning, never an automatic edit to the TOML.
    internal static bool PersonalProfile(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (text.Contains('\r') || text.Contains('\0') || text.StartsWith("\uFEFF\uFEFF", StringComparison.Ordinal)) return false;
        var sections = new HashSet<string>();
        var values = new HashSet<string>();
        string section = "";
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.Trim(' ', '\t', '\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line is "[donate]" or "[update]" or "[lua]")
            {
                if (!sections.Add(line)) return false;
                section = line;
                continue;
            }
            int pos = line.IndexOf('=');
            if (pos < 1 || !values.Add(section)) return false;
            string key = line[..pos].TrimEnd(' ', '\t'), value = line[(pos+1)..].TrimStart(' ', '\t');
            if (section == "[lua]")
            {
                if (key != "paths" || value != "[\"config/stplug-in\"]") return false;
            }
            else if (section == "" || key != "enabled" || value != "false") return false;
        }
        return values.Contains("[donate]") && values.Contains("[update]") && values.SetEquals(sections);
    }

    // Specific message for common forms. PersonalProfile rejects *all* other
    // keys and tables, including escaped or inline variants of injection.
    internal static string ConfigurationRisk(string text)
    {
        if (PersonalProfile(text)) return "";
        if (text.Split('\n').Any(line => !line.TrimStart().StartsWith('#') &&
            line.Split('#')[0].Contains("inject", StringComparison.OrdinalIgnoreCase)))
            return "Peringatan DLL tambahan. Periksa bagian inject di opensteamtool.toml. Jika Steam sedang berjalan, segera keluar.";
        return "Pengaturan BetterSteamTools berbeda. Periksa DLL tambahan, donasi, pembaruan otomatis dan jalur Lua.";
    }

    internal readonly record struct Result(string Failure, string Notice)
    {
        internal bool Blocked => Failure.Length != 0;
        internal string Summary => Blocked ? "Peluncuran Steam dari LuaTools ditahan. " + Failure : Notice;
    }

    internal static Result Review(string? steam, string plugin, bool bstSelected, string? handler)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(steam) || !Directory.Exists(steam))
                return new("Folder Steam tidak terjangkau.", "");
            var root = Path.GetFullPath(steam);
            var names = new HashSet<string>(
                Directory.EnumerateFileSystemEntries(root).Select(f => Path.GetFileName(f)),
                StringComparer.OrdinalIgnoreCase);
            bool dllPresent = Bst.Keys.Any(names.Contains);
            string InRoot(string name) => Path.Combine(root, name);
            foreach (var name in Bst.Keys.Concat(new[] { "winmm.dll", "winmm_real.dll", "opensteamtool.toml" }))
            {
                if (names.Contains(name) && (File.GetAttributes(InRoot(name)) &
                    (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    return new($"Periksa lokasi {name}.", "");
            }
            if (names.Contains("cloud_redirect.dll"))
                return new("DLL tambahan cloud_redirect.dll belum diverifikasi.", "");
            var errors = new List<string>();
            var integrity = Inspect(root, plugin, bstSelected || dllPresent);
            if (integrity.Length != 0) errors.Add(integrity);
            var lua = LuaGuard.CheckFolder(Path.Combine(root, "config", "stplug-in"));
            if (lua != null) errors.Add(lua);
            var notice = new List<string>();
            if (dllPresent)
                notice.Add("DLL pihak ketiga terdeteksi di folder Steam. Mode Custom tidak menonaktifkan DLL.");
            if (!string.IsNullOrWhiteSpace(handler))
            {
                string expected = "rundll32.exe \"" + InRoot("OpenSteamTool.dll") + "\",TokeerUri \"%1\"";
                if (!dllPresent || !string.Equals(expected, handler, StringComparison.OrdinalIgnoreCase))
                    errors.Add("Tujuan tautan bst:// tidak sesuai.");
                else notice.Add("Tautan bst:// terdaftar di Windows.");
            }
            return new(string.Join(" ", errors), string.Join(" ", notice));
        }
        catch (Exception) { return new("Pemeriksaan file tidak selesai.", ""); }
    }

    internal static string? RegisteredHandler()
    {
        using var key = Registry.ClassesRoot.OpenSubKey(@"bst\shell\open\command");
        return key?.GetValue("") as string;
    }

    internal static string Inspect(string? steam, string plugin, bool bstSelected)
    {
        if (string.IsNullOrWhiteSpace(steam) || !Directory.Exists(steam))
            return "Folder Steam tidak terjangkau. Pemeriksaan plugin belum selesai.";

        string InSteam(string name) => Path.Combine(steam, name);
        var mismatches = new List<string>();
        var notes = new List<string>();
        string js = Path.Combine(plugin, "public", "luatools.js");
        if (!File.Exists(js)) js = Path.Combine(plugin, "luatools.js");
        if (File.Exists(InSteam("winmm.dll")) || File.Exists(InSteam("winmm_real.dll"))
            || File.Exists(js) || File.Exists(Path.Combine(plugin, "installed.json")))
        {
            if (FileDigest(InSteam("winmm.dll")) != Loader) mismatches.Add("winmm.dll");
            if (FileDigest(InSteam("winmm_real.dll")) is not string real ||
                real != FileDigest(Path.Combine(Environment.SystemDirectory, "winmm.dll")))
                mismatches.Add("winmm_real.dll");
            if (FileDigest(js) != Frontend) notes.Add("luatools.js tidak dikenali atau hilang. Pemuatan baru diblokir.");
        }

        string config = InSteam("opensteamtool.toml");
        if (bstSelected || Bst.Keys.Any(name => File.Exists(InSteam(name))) || File.Exists(config))
        {
            foreach (var (name, digest) in Bst)
                if (FileDigest(InSteam(name)) != digest) mismatches.Add(name);
            try
            {
                var toml = new UTF8Encoding(false, true).GetString(ReadLimited(config, 65536));
                string risk = ConfigurationRisk(toml);
                if (risk.Length != 0) notes.Add(risk);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                notes.Add("opensteamtool.toml hilang atau tidak terbaca. Status donasi dan pembaruan otomatis tidak diketahui.");
            }
        }
        if (mismatches.Count != 0)
            notes.Add("DLL berbeda, hilang atau tidak terbaca: " + string.Join(", ", mismatches) + ". Periksa versi sebelum memakai Steam.");
        return string.Join(" ", notes);
    }
}
