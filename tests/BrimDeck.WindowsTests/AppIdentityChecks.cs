using System.Diagnostics;
using System.Runtime.InteropServices;
using BrimDeck.Core;
using BrimDeck.Native;

// Local-only Windows shell AUMID resolution, parent-process media matching (Soda Music), and handle-based process naming.
internal static class AppIdentityChecks
{
    public static void Run(Action<string, bool> check)
    {
        const string id = "BrimDeck.Tests.IdentityProbe";
        int hr = SetCurrentProcessExplicitAppUserModelID(id);
        var self = AppIdentity.Describe(Environment.ProcessId);
        using var process = Process.GetCurrentProcess();
        check("app identity: process AUMID resolves, matches its media target only, and unregistered id has no name",
            hr == 0 && self.AppId == id && string.Equals(self.ProcessName, process.ProcessName, StringComparison.OrdinalIgnoreCase) && self.PackageFamily is null
            && MediaAppTarget.Plays(new(null, MediaAppTarget.ProcessName(id), id), self)
            && !MediaAppTarget.Plays(new(null, MediaAppTarget.ProcessName("BrimDeck.Tests.Other"), "BrimDeck.Tests.Other"), self)
            && AppIdentity.RegisteredName(id) is null);

        using (var child = Process.Start(new ProcessStartInfo(System.IO.Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            try
            {
                var started = AppIdentity.Describe(child.Id);
                check($"app identity: child process without parent AUMID (\"{started.AppId}\") matches parent's media session via Parent",
                    started.AppId != id && AppIdentity.Parent(child.Id) == Environment.ProcessId
                    && !MediaAppTarget.Plays(new(null, MediaAppTarget.ProcessName(id), id), started)
                    && AppIdentity.Plays(new(null, MediaAppTarget.ProcessName(id), id), child.Id)
                    && !AppIdentity.Plays(new(null, MediaAppTarget.ProcessName("BrimDeck.Tests.Other"), "BrimDeck.Tests.Other"), child.Id));
            }
            finally { try { child.Kill(); } catch (InvalidOperationException) { } }
        }

        int compared = 0;
        var different = new List<string>();
        foreach (var other in Process.GetProcesses())
            using (other)
            {
                string expected;
                try { expected = other.ProcessName; } catch (InvalidOperationException) { continue; }
                var (name, path) = AppIdentity.NameAndPath(other.Id);
                if (path.Length == 0 || !Comparable(path)) continue;
                compared++;
                if (name != expected) different.Add($"{expected} / {name}");
            }
        check($"app identity: handle-based NameAndPath matches ProcessName across running processes ({compared} checked{(different.Count > 0 ? "; differs: " + string.Join(", ", different.Take(5)) : "")}) and own path",
            compared > 0 && different.Count == 0
            && string.Equals(AppIdentity.NameAndPath(Environment.ProcessId).Path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase));

        check("app identity: Comparable skips renamed temporary executables and accepts plain .exe paths",
            !Comparable(@"C:\Users\x\AppData\Local\Tracing.EventSource.check.exe~RF253479.TMP") && !Comparable(@"C:\a\b.exe.bak")
            && Comparable(@"C:\a\b.exe") && Comparable(@"C:\a\B.EXE"));
    }

    internal static bool Comparable(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SetCurrentProcessExplicitAppUserModelID(string id);
}
