using System.IO;
using System.Security.Cryptography;
using System.Windows.Media.Imaging;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The icons that coding agents' reports give their sessions (brim agent report --icon, brim hook --icon). A report names a
// picture file; it is read once, scaled down to at most Side pixels, and kept here as a PNG named after its contents. The
// session refers to that copy ("agent-icon:<name>"), and only the copy is read from then on: the file named may be moved,
// changed or deleted later without the session's icon changing. A report that names the same file, unchanged in size and time,
// reads nothing but the file's size and time.
//
// The folder is BrimDeck's own (%LOCALAPPDATA%\BrimDeck\agent-icons), not the notices' icons folder: that one exists only
// while the notices are kept, and lets its least recently written icons go. A copy no session refers to is deleted (Clean).
internal static class AgentIconCopies
{
    public const string Prefix = "agent-icon:";
    // The longer side of a copy at most: the largest an agent's icon shows (the settings' 26 pixels, the collapsed row's at
    // three times the scale) with room to spare. NoticeIcons decodes no icon larger than this either.
    public const int Side = 128;
    // A copy written or used this recently is kept even while no session refers to it yet: its report is still on the way.
    private static readonly TimeSpan Young = TimeSpan.FromMinutes(1);
    private const int NameLength = 24;

    private static string? s_folder;
    // Tests set their own folder.
    public static string Folder
    {
        get => s_folder ??= Path.Combine(Core.DataHome.Root, "agent-icons");
        set => s_folder = value;
    }

    // The file each path was last read from, as it was then, and the copy made of it.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, string Ref)> s_made = new(StringComparer.OrdinalIgnoreCase);

    // The copy's reference for a picture file; null when the file is no picture BrimDeck takes (NoticeIcons.ReadLocal: a full
    // path on a local drive, not through a link, PNG, ICO, JPEG or BMP, at most 2 MB and 1024 pixels a side). Reads the disk:
    // call it off the UI thread.
    public static string? Make(string path)
    {
        if (!NoticeIntake.IsLocalWindowsPath(path)) return null;
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
        if (s_made.TryGetValue(path, out var made) && made.Length == file.Length && made.Written == file.LastWriteTimeUtc && Touch(made.Ref)) return made.Ref;
        if (NoticeIcons.ReadLocal(path) is not { } bytes || Encode(bytes) is not { } encoded) return null;
        var png = Smaller(bytes, encoded);
        string name = Convert.ToHexString(SHA256.HashData(png))[..NameLength];
        if (!Write(Path.Combine(Folder, name + ".png"), png)) return null;
        string reference = Prefix + name;
        s_made[path] = (file.Length, file.LastWriteTimeUtc, reference);
        return reference;
    }

    // The picture decoded as NoticeIcons decodes an icon (at most Side pixels a side, its empty margin trimmed), as a PNG.
    internal static byte[]? Encode(byte[] bytes)
    {
        try
        {
            if (NoticeIcons.Decode(bytes) is not { } image) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        // A damaged or unsupported picture (WIC reports those as format, COM or overflow errors).
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or InvalidOperationException or FormatException
                                   or System.Runtime.InteropServices.COMException or OverflowException) { return null; }
    }

    // The file itself where it is a PNG no larger than Side pixels a side and takes fewer bytes than the picture encoded again
    // (an icon saved by an image editor is often packed tighter than WPF packs it); else the picture encoded again. Either
    // decodes to the same picture.
    internal static byte[] Smaller(byte[] file, byte[] encoded)
    {
        if (file.Length > encoded.Length || file is not [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, _, _, _, _, (byte)'I', (byte)'H', (byte)'D', (byte)'R', ..] || file.Length < 24)
            return encoded;
        uint width = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(16)), height = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(20));
        return width is > 0 and <= Side && height is > 0 and <= Side ? file : encoded;
    }

    // The copy a reference names, or null for another reference or a copy that is gone.
    public static byte[]? Read(string reference)
    {
        if (File(reference) is not { } path) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > 2_000_000 || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return System.IO.File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static bool IsCopy(string? reference) => File(reference) is not null;

    // The file of an "agent-icon:" reference: its name is the copy's hash, so the reference reaches no other file.
    private static string? File(string? reference)
    {
        if (reference is null || !reference.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        string name = reference[Prefix.Length..];
        return name.Length == NameLength && name.All(char.IsAsciiHexDigitUpper) ? Path.Combine(Folder, name + ".png") : null;
    }

    // Marks a copy as just used, so that Clean leaves it while its report is on the way; false when it is gone.
    private static bool Touch(string reference)
    {
        try
        {
            var info = new FileInfo(File(reference)!);
            if (!info.Exists) return false;
            info.LastWriteTimeUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // Written to a new file of a random name, then moved into place: a file or link someone placed at the name is replaced, never
    // written through. The folder is not used when it is a link. A copy that is there already only has its time moved on.
    private static bool Write(string path, byte[] png)
    {
        string? temporary = null;
        try
        {
            var folder = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(folder);
            if (NoticeHistory.Linked(folder)) return false;
            var existing = new FileInfo(path);
            if (existing.Exists && (existing.Attributes & FileAttributes.ReparsePoint) == 0 && existing.Length == png.Length)
            {
                existing.LastWriteTimeUtc = DateTime.UtcNow;
                return true;
            }
            temporary = Path.Combine(folder, ".icon." + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) stream.Write(png);
            System.IO.File.Move(temporary, path, overwrite: true);
            temporary = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            if (temporary is not null) try { System.IO.File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Deletes the copies none of keep refers to, except those written or used within the last minute; also temporary files a
    // write left behind. Only files named as copies are named are touched. Reads the disk: call it off the UI thread.
    public static void Clean(IReadOnlySet<string> keep)
    {
        try
        {
            var folder = new DirectoryInfo(Folder);
            if (!folder.Exists || NoticeHistory.Linked(folder.FullName)) return;
            var old = DateTime.UtcNow - Young;
            foreach (var file in folder.EnumerateFiles())
            {
                if (file.LastWriteTimeUtc > old) continue;
                if (file.Name.StartsWith(".icon.", StringComparison.Ordinal) && file.Extension == ".tmp") { file.Delete(); continue; }
                string reference = Prefix + Path.GetFileNameWithoutExtension(file.Name);
                if (file.Extension == ".png" && IsCopy(reference) && !keep.Contains(reference)) file.Delete();
            }
            foreach (var (path, made) in s_made)
                if (!keep.Contains(made.Ref)) s_made.TryRemove(path, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
