using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BrimDeck.Native;

namespace BrimDeck;

// Issue 326's diagnostic log, planner-trace.log in the data folder (at 1 MB it moves to planner-trace.1.log): why a box of the planner
// would not take typing, and what closes the panel and the planner's editor. Each line has the time, the event, the foreground window
// (process and class, never a title), where this thread's keyboard focus is (ThreadFocus) and the pointer; a closing also has the
// calls that led to it. What is typed is never written, only what kind of key arrived and how long the words are.
//
// Only in a test build made for a report (PLANNER_TRACE, BrimDeck.csproj: -p:PlannerTrace=true), where it writes from the start. In
// every other build the calls to it, and the words built for them, are not compiled in (Conditional), and Watching is false.
internal static class PlannerTrace
{
#if PLANNER_TRACE
    private const long Limit = 1048576;
    private static bool _headed;

    public static bool Watching => true;
#else
    public static bool Watching => false;
#endif

    [Conditional("PLANNER_TRACE")]
    public static void FormOpened(string what) => Note("editor opened: " + what);

    // why: who closed it; the calls behind it are written too.
    [Conditional("PLANNER_TRACE")]
    public static void FormClosed(string why) => Note("editor closed: " + why, stack: true);

    [Conditional("PLANNER_TRACE")]
    public static void Note(string what, bool stack = false)
    {
#if PLANNER_TRACE
        try
        {
            var line = new StringBuilder();
            line.Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ").Append(what);
            var foreground = GetForegroundWindow();
            line.Append(" | fg=").Append(Window(foreground));
            var focus = ThreadFocus.Current;
            line.Append(" | focus=").Append(focus == IntPtr.Zero ? "none" : focus == foreground ? "foreground" : Window(focus));
            var cursor = WindowsHost.Cursor();
            line.Append(" | cursor=").Append((int)cursor.X).Append(',').Append((int)cursor.Y);
            if (stack) line.Append(" | by ").Append(Calls());
            Write(line.ToString());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
#endif
    }

#if PLANNER_TRACE
    // A window as the log names it: its process and class, its handle where it is one of BrimDeck's (there is one panel per display),
    // and whether it is maximized. Never its title.
    public static string Window(IntPtr window)
    {
        if (window == IntPtr.Zero) return "none";
        GetWindowThreadProcessId(window, out var pid);
        bool own = pid == Environment.ProcessId;
        string name = own ? "BrimDeck" : AppIdentity.NameAndPath((int)pid).Name is { Length: > 0 } found ? found : "pid " + pid;
        var type = new StringBuilder(64);
        GetClassName(window, type, type.Capacity);
        return $"{name} ({type})" + (own ? $" 0x{window.ToInt64():x}" : "") + (IsZoomed(window) ? " maximized" : "");
    }

    // BrimDeck's own calls that led here, nearest first.
    private static string Calls()
    {
        var frames = new StackTrace(2, false).GetFrames();
        var names = new List<string>();
        foreach (var frame in frames)
        {
            if (frame.GetMethod() is not { DeclaringType: { } type } method || type.Namespace?.StartsWith("BrimDeck", StringComparison.Ordinal) != true) continue;
            if (type == typeof(PlannerTrace)) continue;
            names.Add(type.Name + "." + method.Name);
            if (names.Count == 14) break;
        }
        return string.Join(" < ", names);
    }

    private static void Write(string line)
    {
        var folder = Core.DataHome.Root;
        var file = Path.Combine(folder, "planner-trace.log");
        try
        {
            Directory.CreateDirectory(folder);
            if (File.Exists(file) && new FileInfo(file).Length >= Limit) File.Move(file, Path.Combine(folder, "planner-trace.1.log"), true);
            if (!_headed)
            {
                _headed = true;
                var version = typeof(PlannerTrace).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
                File.AppendAllText(file, $"---- BrimDeck {version}, Windows {Environment.OSVersion.Version}, {DateTime.Now:yyyy-MM-dd} ----" + Environment.NewLine);
            }
            File.AppendAllText(file, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("user32")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
#endif
}
