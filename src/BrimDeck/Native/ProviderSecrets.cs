using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Native;

public sealed class ProviderSecrets(string directory) : IProviderSecrets
{
    private readonly object _gate = new();
    private Dictionary<Guid, string>? _cached;
    private (bool Exists, long Length, long WriteTicks) _stamp;
    private string FilePath => Path.Combine(directory, "secrets.dat");

    private (bool Exists, long Length, long WriteTicks) Stamp()
    {
        var info = new FileInfo(FilePath);
        return info.Exists ? (true, info.Length, info.LastWriteTimeUtc.Ticks) : (false, 0, 0);
    }

    private Dictionary<Guid, string> Load()
    {
        var stamp = Stamp();
        if (_cached is not null && stamp == _stamp) return _cached;
        var loaded = stamp.Exists
            ? JsonSerializer.Deserialize<Dictionary<Guid, string>>(File.ReadAllBytes(FilePath)) ?? [] : [];
        _cached = loaded;
        _stamp = stamp;
        return loaded;
    }

    public string Read(Guid instanceId)
    {
        lock (_gate)
        {
            if (!Load().TryGetValue(instanceId, out var encrypted)) return "";
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(encrypted), null, DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(plain); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
    }

    public void Write(Guid instanceId, string secret)
    {
        lock (_gate)
        {
            var values = new Dictionary<Guid, string>(LoadForWrite());
            if (secret.Length == 0) values.Remove(instanceId);
            else
            {
                var plain = Encoding.UTF8.GetBytes(secret);
                try { values[instanceId] = Convert.ToBase64String(ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser)); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            Directory.CreateDirectory(directory);
            var temp = FilePath + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(values)); File.Move(temp, FilePath, true);
            _cached = values;
            _stamp = Stamp();
        }
    }

    public void Delete(Guid instanceId) => Write(instanceId, "");
    // A file that no longer reads as the store's JSON (cut short, written over by another program) would refuse every change
    // and leave the user no way to save a key again. Its keys cannot be read either way, so a copy is kept beside the store
    // and the change starts from an empty store.
    private Dictionary<Guid, string> LoadForWrite()
    {
        try { return Load(); }
        catch (JsonException) { _cached = null; KeepBroken(); return []; }
    }
    // Each unreadable file gets a name of its own ("secrets.broken-20261202-213000.dat", then "-2", "-3" within the same
    // second), so a file that breaks again never writes over the one kept before it, as AgendaStore keeps its own.
    private void KeepBroken()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var kept = Path.Combine(directory, $"secrets.broken-{stamp}.dat");
        for (int i = 2; File.Exists(kept); i++) kept = Path.Combine(directory, $"secrets.broken-{stamp}-{i}.dat");
        File.Copy(FilePath, kept);
    }
}

// Atomic DPAPI-protected UTF-8 file store shared by browser-session account stores.
internal static class ProtectedFile
{
    public static string? ReadText(string path)
    {
        byte[]? plain = null;
        try
        {
            if (!File.Exists(path)) return null;
            plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { return null; }
        finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
    }

    public static void WriteText(string path, string text)
    {
        var plain = Encoding.UTF8.GetBytes(text);
        try
        {
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
            var temp = path + ".tmp";
            File.WriteAllBytes(temp, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
