using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using BrimDeck.Core;

namespace BrimDeck;

// Moves the data while BrimDeck is closed: BrimDeck writes the request, starts itself with Switch and exits; this process waits
// for it to end, copies the files, checks every copy, switches to the new place, deletes the old files (unless kept) and opens
// BrimDeck again, which then says how it went. Anything that fails before the switch is taken back, and BrimDeck opens on the
// data where it was. Moving with BrimDeck closed means nothing writes while the files are copied.
internal static class DataMover
{
    public const string Switch = "--move-data";
    private static string MutexName => "Local\\BrimDeck.Moving." + Environment.UserName;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static string ResultPath => Path.Combine(DataHome.Default, DataHome.MoveResultFile);

    private static void WriteResult(DataMoveResult result)
    {
        string path = ResultPath;
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(result, Json));
        File.Move(path + ".tmp", path, true);
    }

    // A move is under way: BrimDeck does not open meanwhile.
    public static bool StartupBlocked(out Exception? error)
    {
        error = null;
        try
        {
            if (!Mutex.TryOpenExisting(MutexName, out var mutex)) return false;
            mutex.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { error = ex; return true; }
    }

    // Writes the request and starts the move; the caller exits BrimDeck once this returns true.
    public static bool Start(DataMoveRequest request)
    {
        string path = Path.Combine(DataHome.Default, DataHome.MoveRequestFile);
        try
        {
            Directory.CreateDirectory(DataHome.Default);
            File.WriteAllText(path, JsonSerializer.Serialize(request with { Pid = Environment.ProcessId }, Json));
            // Until the helper finishes, the saved location is the commit point. A crash on
            // either side of the switch must never replay the copy or delete either folder.
            WriteResult(DataMoveJob.Failed(request, "interrupted", ""));
            using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, Switch) { UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory });
            if (process is null) throw new IOException();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            try { File.Delete(path); File.Delete(ResultPath); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    // The result of the last move, taken once: the file goes as it is read.
    public static DataMoveResult? TakeResult()
    {
        string path = ResultPath;
        try
        {
            if (!File.Exists(path)) return null;
            var result = JsonSerializer.Deserialize<DataMoveResult>(File.ReadAllText(path), Json);
            File.Delete(path);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    // The move's own process (Program): returns its exit code.
    public static int Run()
    {
        // While this mutex exists BrimDeck does not open (StartupBlocked).
        var mutex = new Mutex(true, MutexName, out bool first);
        if (!first) { mutex.Dispose(); return 1; }
        DataMoveResult? result = null;
        try
        {
            string requestPath = Path.Combine(DataHome.Default, DataHome.MoveRequestFile);
            DataMoveRequest? request;
            try { request = JsonSerializer.Deserialize<DataMoveRequest>(File.ReadAllText(requestPath), Json); File.Delete(requestPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { request = null; }
            if (request is null) return 1;
            Loc.Use(request.Language);
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            var window = new DataMoveWindow(Enum.TryParse<SettingsTheme>(request.Theme, out var theme) ? theme : SettingsTheme.System);
            var stop = new CancellationTokenSource();
            window.CancelRequested += stop.Cancel;
            app.Startup += (_, _) =>
            {
                window.Show();
                Task.Run(() => DataMoveJob.Run(request, window, Native.DiskSpace.FreeFor, WaitForExit, stop.Token)).ContinueWith(task =>
                {
                    // An unexpected failure can happen after the switch. Keep the interruption
                    // notice instead of claiming the original folder is still in use.
                    result = task.IsCompletedSuccessfully ? task.Result : null;
                    app.Dispatcher.BeginInvoke(() => { window.Close(); app.Shutdown(); });
                }, TaskScheduler.Default);
            };
            app.Run();
            try { if (result is not null) WriteResult(result); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return result?.Ok == true ? 0 : 1;
        }
        finally
        {
            mutex.ReleaseMutex(); mutex.Dispose();
            if (result?.Reason == "busy")
                MessageBox.Show(Loc.T("BrimDeck 在 60 秒内未能退出，迁移已停止。数据仍在原位置。请等待原进程退出后重新打开 BrimDeck。",
                    "BrimDeck did not exit within 60 seconds. The move stopped and your data is still in its original folder. Reopen BrimDeck after the previous process exits."),
                    "BrimDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
            else Reopen();
        }
    }

    // BrimDeck closes first; nothing is touched before it has.
    private static bool WaitForExit(int pid)
    {
        try { using var app = Process.GetProcessById(pid); return app.WaitForExit(TimeSpan.FromSeconds(60)); }
        catch (ArgumentException) { return true; }
        catch (InvalidOperationException) { return true; }
    }

    private static void Reopen()
    {
        try { Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, WorkingDirectory = AppContext.BaseDirectory })?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }
}
