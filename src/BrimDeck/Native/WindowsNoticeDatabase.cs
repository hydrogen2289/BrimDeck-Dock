using System.IO;

namespace BrimDeck.Native;

// LastWrite can arrive before the writer commits. Retry candidate ids briefly and stop early on
// a hit. Ignore the shared-memory file: our own read-only SQLite connections can touch it.
internal sealed class WindowsNoticeDatabase : IDisposable
{
    private static readonly TimeSpan ProbeEvery = TimeSpan.FromMilliseconds(40), ProbeFor = TimeSpan.FromMilliseconds(520);
    private readonly FileSystemWatcher _watcher;
    private readonly Action _probe;
    private int _burst, _found;
    private volatile bool _closed;

    private WindowsNoticeDatabase(string folder, Action probe)
    {
        _probe = probe;
        _watcher = new FileSystemWatcher(folder, "wpndatabase.db*") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size, IncludeSubdirectories = false };
        _watcher.Changed += Changed;
    }

    // The watch, or null when the folder is missing or cannot be watched; the push notification log and the readings still work.
    public static WindowsNoticeDatabase? Start(Action probe)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Notifications");
            if (!Directory.Exists(folder)) return null;
            var watch = new WindowsNoticeDatabase(folder, probe);
            watch._watcher.EnableRaisingEvents = true;
            return watch;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException) { return null; }
    }

    public void Found() => Volatile.Write(ref _found, 1);

    private void Changed(object sender, FileSystemEventArgs e)
    {
        if (_closed || !(e.Name is { } name && (name.Equals("wpndatabase.db", StringComparison.OrdinalIgnoreCase) || name.Equals("wpndatabase.db-wal", StringComparison.OrdinalIgnoreCase)))) return;
        Volatile.Write(ref _found, 0);
        if (Interlocked.Exchange(ref _burst, 1) == 0) _ = Burst();
    }

    private async Task Burst()
    {
        try
        {
            var end = DateTime.UtcNow + ProbeFor;
            while (!_closed && Volatile.Read(ref _found) == 0 && DateTime.UtcNow < end)
            {
                _probe();
                await Task.Delay(ProbeEvery).ConfigureAwait(false);
            }
        }
        finally { Volatile.Write(ref _burst, 0); }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _watcher.Changed -= Changed;
        try { _watcher.EnableRaisingEvents = false; } catch (ObjectDisposedException) { }
        _watcher.Dispose();
    }
}
