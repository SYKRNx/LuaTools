using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace LuaToolsGui.Services;

// Only data declarations are accepted. Never interpret Lua, even when checking a preview.
internal static class LuaGuard
{
    internal const int MaxBytes = 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex Declaration = new(
        """\A(?:addappid[ \t]*\([ \t]*[0-9]+[ \t]*(?:,[ \t]*[01][ \t]*(?:,[ \t]*"[0-9a-f]+"[ \t]*)?)?\)|addtoken[ \t]*\([ \t]*[0-9]+[ \t]*,[ \t]*"[0-9]+"[ \t]*\)|setmanifestid[ \t]*\([ \t]*[0-9]+[ \t]*,[ \t]*"[0-9]+"[ \t]*(?:,[ \t]*[0-9]+[ \t]*)?\))[ \t]*;?\z""",
        RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static InvalidDataException Block(string why) => new($"Lua diblokir. {why}");

    internal static string Read(string path)
    {
        using var stream = File.OpenRead(path);
        return Read(stream, stream.Length);
    }

    internal static string Read(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return Read(stream, entry.Length);
    }

    private static string Read(Stream input, long length)
    {
        if (length is < 1 or > MaxBytes) throw Block("File kosong atau lebih dari 1 MB.");
        var bytes = new byte[(int)length];
        input.ReadExactly(bytes);
        if (input.ReadByte() != -1) throw Block("Ukuran file tidak sesuai.");
        string text;
        try { text = Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw Block("File bukan teks UTF-8 yang valid."); }
        Validate(text);
        return text;
    }

    internal static void Validate(string text)
    {
        if (text.Length > MaxBytes || Utf8.GetByteCount(text) > MaxBytes)
            throw Block("Ukuran melebihi 1 MB.");
        int number = 0;
        bool found = false;
        ReadOnlySpan<char> remaining = text.AsSpan();
        if (remaining.StartsWith("\uFEFF")) remaining = remaining[1..];
        while (!remaining.IsEmpty)
        {
            number++;
            int nl = remaining.IndexOf('\n');
            var line = nl < 0 ? remaining : remaining[..nl];
            remaining = nl < 0 ? [] : remaining[(nl + 1)..];
            if (nl >= 0 && line.EndsWith("\r")) line = line[..^1];
            if (line.Length > 4096) throw Block($"Baris {number} terlalu panjang.");
            foreach (char c in line)
                if ((char.IsControl(c) && c != '\t') || c is '\u2028' or '\u2029')
                    throw Block($"Karakter kontrol pada baris {number}.");
            int comment = line.IndexOf("--");
            if (comment >= 0)
            {
                if (line[(comment + 2)..].StartsWith("["))
                    throw Block($"Komentar blok pada baris {number} tidak didukung.");
                line = line[..comment];
            }
            line = line.Trim(" \t");
            if (line.IsEmpty) continue;
            if (!System.Text.Ascii.IsValid(line) || !Declaration.IsMatch(line))
                throw Block($"Perintah atau format tidak diizinkan pada baris {number}.");
            found = true;
        }
        if (!found) throw Block("Tidak ada deklarasi data.");
    }

    // A pre-existing file may already be open in Steam. Report it without changing it.
    internal static string? CheckFolder(string? directory)
    {
        if (directory is null) return "Lokasi Steam tidak ditemukan.";
        try
        {
            var config = Path.GetDirectoryName(directory);
            if ((config != null && File.GetAttributes(config).HasFlag(FileAttributes.ReparsePoint))
                || File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
                return "Folder Lua merupakan tautan. Periksa lokasi aslinya.";
            int failed = 0;
            string? first = null;
            foreach (string path in Directory.EnumerateFiles(directory, "*.lua"))
            {
                try
                {
                    if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                        throw Block("Tautan file tidak diizinkan.");
                    Read(path);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
                {
                    failed++;
                    first ??= Path.GetFileName(path);
                }
            }
            return failed == 0 ? null : $"{failed} file Lua lama perlu ditinjau, termasuk {first}. File ini tetap berada di folder Steam dan dapat dimuat oleh Steam.";
        }
        catch (DirectoryNotFoundException) { return null; }
        catch (FileNotFoundException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return "Folder Lua tidak dapat dibaca. Pemeriksaan file lama tidak selesai."; }
    }

    // The watcher sees only the complete checked content. Never reopen the untrusted source.
    internal static void Publish(string dest, string text)
    {
        Validate(text);
        string temp = Path.Combine(Path.GetDirectoryName(dest)!, $".lt-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(Utf8.GetBytes(text));
            File.Move(temp, dest, overwrite: true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }
}
