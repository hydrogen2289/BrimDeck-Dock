using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock's native side: which windows the taskbar would show, what a pinned target resolves to, its icon, and
// the handful of window actions a dock cell performs. Nothing here touches Explorer's taskbar: no hiding it, no
// tray hosting, no appbar or work-area reservation. The dock coexists with the taskbar, over it or above it.
internal static class DockWindows
{
    // The windows as found, and whether the foreground window is maximized on the primary display (the
    // DockAutoHide.Maximized rule tucks the dock only then, when it would cover that window's bottom edge).
    internal sealed record Snapshot(IReadOnlyList<DockWindowInfo> Windows, bool ForegroundMaximized);

    // The applications that have a taskbar button, in Z-order. The eligibility rules are the taskbar's own, as far
    // as they can be read from outside: a visible top-level window with a title, not owned (unless it asks for a
    // button with WS_EX_APPWINDOW), not a tool window, not cloaked, and not the shell's own furniture (the desktop,
    // the taskbars, Start, Search and the other shell hosts, which are not applications to switch to). BrimDeck's
    // own windows are left out: the panel and the dock are not applications in the dock.
    // A window cloaked because it is on another virtual desktop is left out with the rest of the cloaked windows;
    // the taskbar shows those, but telling them from a suspended packaged app's frame needs the virtual-desktop
    // manager per window, which is more than this poll should pay every 750 ms.
    public static Snapshot Read()
    {
        var foreground = GetForegroundWindow();
        bool foregroundMaximized = foreground != IntPtr.Zero && IsZoomed(foreground)
            && MonitorFromWindow(foreground, MonitorDefaultToNearest) == WindowsHost.PrimaryMonitor()
            && !IsShellWindow(foreground);
        var windows = new List<DockWindowInfo>();
        var processes = new Dictionary<uint, (string Name, string Path, string AppId)>();
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || GetWindowTextLength(handle) == 0) return true;
            long style = (long)GetWindowLongPtr(handle, GwlExStyle);
            bool appWindow = (style & WsExAppWindow) != 0;
            if ((style & WsExToolWindow) != 0 && !appWindow) return true;
            if (GetWindow(handle, GwOwner) != IntPtr.Zero && !appWindow) return true;
            GetWindowThreadProcessId(handle, out uint pid);
            if (pid == 0 || pid == Environment.ProcessId) return true;
            if (!processes.TryGetValue(pid, out var process))
            {
                var (name, path) = AppIdentity.NameAndPath((int)pid);
                // The id Windows resolves for the process; a window's own id below wins over it, which is how a
                // packaged application's frame window names its application (MediaAppWindows does the same).
                // Resolving it asks the shell, so it is kept per process while its executable stays the same.
                if (!ProcessAppIds.TryGetValue(pid, out var known) || known.Path != path)
                {
                    if (ProcessAppIds.Count > 512) ProcessAppIds.Clear();
                    ProcessAppIds[pid] = known = (path, AppIdentity.Describe((int)pid).AppId);
                }
                processes[pid] = process = (name, path, known.AppId);
            }
            if (ShellHosts.Contains(process.Name) || IsShellWindow(handle)) return true;
            DwmGetWindowAttribute(handle, DwmCloaked, out int cloaked, sizeof(int));
            if (cloaked != 0) return true;
            var title = new StringBuilder(512);
            GetWindowText(handle, title, title.Capacity);
            if (title.Length == 0) return true;
            // A window's own id does not change while it lives; kept per window and process, as handles are reused.
            if (!WindowAppIds.TryGetValue(handle, out var own) || own.Pid != pid)
            {
                if (WindowAppIds.Count > 512) WindowAppIds.Clear();
                WindowAppIds[handle] = own = (pid, AppIdOf(handle));
            }
            string appId = own.AppId.Length > 0 ? own.AppId : process.AppId;
            windows.Add(new DockWindowInfo(handle, title.ToString(), process.Name, process.Path, appId,
                handle == foreground, IsIconic(handle)));
            return true;
        }, IntPtr.Zero);
        return new Snapshot(windows, foregroundMaximized);
    }

    private static readonly ConcurrentDictionary<uint, (string Path, string AppId)> ProcessAppIds = new();
    private static readonly ConcurrentDictionary<IntPtr, (uint Pid, string AppId)> WindowAppIds = new();

    // Shell hosts whose windows are the shell's furniture, not applications: Start, Search, the notification and
    // quick-settings surfaces, the text input host and the lock screen.
    private static readonly HashSet<string> ShellHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "StartMenuExperienceHost", "SearchHost", "ShellExperienceHost", "TextInputHost", "LockApp"
    };

    private static bool IsShellWindow(IntPtr handle)
    {
        var name = new StringBuilder(64);
        GetClassName(handle, name, name.Capacity);
        return name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    // The AppUserModelID set on the window itself (System.AppUserModel.ID), "" when it has none.
    private static string AppIdOf(IntPtr handle)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(handle, ref iid, out var store) != 0 || store is null) return "";
        try { return ReadAppId(store); }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static string ReadAppId(IPropertyStore store)
    {
        var key = new PropertyKey { Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
        if (store.GetValue(ref key, out var value) != 0) return "";
        try { return value.Type == VtLpwstr ? Marshal.PtrToStringUni(value.Pointer) ?? "" : ""; }
        finally { PropVariantClear(ref value); }
    }

    // ---- Pinned targets ----

    private static readonly ConcurrentDictionary<string, DockPinnedApp> Described = new(StringComparer.OrdinalIgnoreCase);

    // A pinned target resolved for matching and naming, read once and kept: a shortcut's target executable and the
    // AppUserModelID stored in it, an executable's own name, a packaged application's registered name. A target
    // that cannot be resolved still describes itself, so it can be shown, launched and unpinned.
    public static DockPinnedApp DescribePinned(string target) => Described.GetOrAdd(target, Describe);

    private static DockPinnedApp Describe(string target)
    {
        try
        {
            if (target.StartsWith(DockModel.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string appId = target[DockModel.AppsFolderPrefix.Length..];
                return new DockPinnedApp(target, AppId: appId, Name: AppIdentity.RegisteredName(appId) ?? FriendlyId(appId));
            }
            if (target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                string exe = ShortcutTarget(target);
                return new DockPinnedApp(target, exe, ShortcutAppId(target), Path.GetFileNameWithoutExtension(target));
            }
            return new DockPinnedApp(target, target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : "",
                Name: FileDescription(target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or COMException)
        {
            return new DockPinnedApp(target, Name: Path.GetFileNameWithoutExtension(target));
        }
    }

    // The last readable part of an AppUserModelID ("Contoso.App_1!App" reads as "App" only as a last resort;
    // the registered name above is the usual answer).
    private static string FriendlyId(string appId)
    {
        string tail = appId.Split('!')[^1];
        return tail.Length > 0 ? tail : appId;
    }

    private static readonly ConcurrentDictionary<string, string> Descriptions = new(StringComparer.OrdinalIgnoreCase);

    // An executable's file description ("Microsoft Edge"), else its file name. Kept, as reading version
    // information touches the file.
    public static string FileDescription(string path) => Descriptions.GetOrAdd(path, static file =>
    {
        try
        {
            if (FileVersionInfo.GetVersionInfo(file).FileDescription is { Length: > 0 } description) return description.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return Path.GetFileNameWithoutExtension(file);
    });

    // What a dock cell is called: the pinned name, else the name Windows lists the application under, else the
    // executable's description, else the process name.
    public static string NameFor(DockItem item)
    {
        if (item.IsPinned && item.Name.Length > 0) return item.Name;
        if (item.AppId.Length > 0 && AppIdentity.RegisteredName(item.AppId) is { Length: > 0 } registered) return registered;
        if (item.ExePath.Length > 0) return FileDescription(item.ExePath);
        return item.Name.Length > 0 ? item.Name : Loc.T("应用", "App");
    }

    // A shortcut's target executable, "" when the shortcut cannot be read or points at no file (a packaged
    // application's shortcut points at the shell; its id, below, is what names it).
    private static string ShortcutTarget(string shortcut)
    {
        try
        {
            var link = (IShellLinkW)Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClass, true)!)!;
            try
            {
                if (((IPersistFile)link).Load(shortcut, 0) != 0) return "";
                var path = new StringBuilder(1024);
                return link.GetPath(path, path.Capacity, IntPtr.Zero, 0) == 0 ? path.ToString() : "";
            }
            finally { Marshal.ReleaseComObject(link); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return ""; }
    }

    // The AppUserModelID stored in a shortcut, which is how the taskbar knows a pinned packaged application.
    private static string ShortcutAppId(string shortcut)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreFromParsingName(shortcut, IntPtr.Zero, 0, ref iid, out var store) != 0 || store is null) return "";
        try { return ReadAppId(store); }
        finally { Marshal.ReleaseComObject(store); }
    }

    // The pins a first enable starts with: the applications pinned to the Windows taskbar, whose shortcuts live in
    // one folder, in name order. Without any, a few that every Windows has, each only if it is really there.
    public static List<string> SeedPins()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        try
        {
            if (Directory.Exists(folder))
            {
                var shortcuts = Directory.GetFiles(folder, "*.lnk")
                    .OrderBy(path => Path.GetFileName(path), StringComparer.CurrentCultureIgnoreCase).ToList();
                if (shortcuts.Count > 0) return DockModel.NormalizePinned(shortcuts);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var seeds = new List<string>();
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        void Add(string path) { if (File.Exists(path)) seeds.Add(path); }
        Add(Path.Combine(windows, "explorer.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"Microsoft\Edge\Application\msedge.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"Microsoft\Edge\Application\msedge.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"Google\Chrome\Application\chrome.exe"));
        Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            @"Google\Chrome\Application\chrome.exe"));
        return DockModel.NormalizePinned(seeds);
    }

    // ---- Icons ----

    private static readonly ConcurrentDictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);

    // The shell's icon for a cell at the given pixel size, read once and kept (frozen, so any thread may show
    // it). Null when the shell has none; the cell then shows the application's initial instead.
    public static ImageSource? IconFor(DockItem item, int pixels)
    {
        string target = item.Target.Length > 0 ? item.Target
            : item.ExePath.Length > 0 ? item.ExePath
            : item.AppId.Length > 0 ? DockModel.AppsFolderPrefix + item.AppId : "";
        return target.Length == 0 ? null : Icon(target, pixels);
    }

    public static ImageSource? Icon(string target, int pixels)
    {
        string key = target + "|" + pixels;
        if (Icons.TryGetValue(key, out var known)) return known;
        var icon = ShellImage(target, pixels) ?? FileIcon(target);
        if (Icons.Count > 256) Icons.Clear();
        Icons[key] = icon;
        return icon;
    }

    // The icon through IShellItemImageFactory, which is the only route that knows a packaged application's icon
    // (through its applications-folder name) and a shortcut's chosen icon, at the size asked for.
    private static ImageSource? ShellImage(string target, int pixels)
    {
        IntPtr bitmap = IntPtr.Zero, screen = IntPtr.Zero;
        try
        {
            var id = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(target, IntPtr.Zero, ref id, out var factory) != 0 || factory is null) return null;
            // SIIGBF_ICONONLY (4): the icon, never a thumbnail.
            try { if (factory.GetImage(new ImageSize { Width = pixels, Height = pixels }, 4, out bitmap) != 0 || bitmap == IntPtr.Zero) return null; }
            finally { Marshal.ReleaseComObject(factory); }
            if (GetObjectW(bitmap, Marshal.SizeOf<BitmapShape>(), out var shape) == 0 || shape.Width <= 0 || shape.Height <= 0) return null;
            int width = shape.Width, height = shape.Height, stride = width * 4;
            var bits = new byte[stride * height];
            // Top to bottom, 32 bits a pixel, colors not multiplied by alpha (ShelfFiles measured the same).
            var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            screen = GetDC(IntPtr.Zero);
            if (GetDIBits(screen, bitmap, 0, (uint)height, bits, ref header, 0) == 0) return null;
            // An icon without an alpha channel comes with every alpha at zero: it is opaque.
            bool clear = true;
            for (int i = 3; i < bits.Length && clear; i += 4) clear = bits[i] == 0;
            if (clear) for (int i = 3; i < bits.Length; i += 4) bits[i] = 255;
            var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bits, stride);
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or InvalidCastException) { return null; }
        finally
        {
            if (screen != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screen);
            if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
        }
    }

    // The plainer route for a file the shell item route refused: SHGetFileInfo's large icon.
    private static ImageSource? FileIcon(string target)
    {
        if (target.StartsWith(DockModel.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase)) return null;
        var info = new ShellFileInfo();
        // SHGFI_ICON (0x100); a missing file still gets the icon of its type (SHGFI_USEFILEATTRIBUTES, 0x10).
        uint flags = 0x100u | (File.Exists(target) ? 0u : 0x10u);
        if (SHGetFileInfoW(target, 0x80, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), flags) == IntPtr.Zero || info.Icon == IntPtr.Zero)
            return null;
        try
        {
            var made = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            int stride = made.PixelWidth * 4;
            var bits = new byte[stride * made.PixelHeight];
            new FormatConvertedBitmap(made, PixelFormats.Pbgra32, null, 0).CopyPixels(bits, stride, 0);
            var source = BitmapSource.Create(made.PixelWidth, made.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, bits, stride);
            source.Freeze();
            return source;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException) { return null; }
        finally { DestroyIcon(info.Icon); }
    }

    // ---- Actions ----

    // Starts the pinned target (or another instance of a running application): a packaged application through the
    // shell's applications folder, everything else as the shell would open it, so shortcuts keep their arguments
    // and working directory. False when Windows refuses; the caller says so rather than failing silently.
    public static bool Launch(string target)
    {
        if (target.Length == 0) return false;
        try
        {
            var start = target.StartsWith(DockModel.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase)
                ? new ProcessStartInfo("explorer.exe", "\"" + target + "\"")
                : new ProcessStartInfo(target);
            start.UseShellExecute = true;
            if (target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && Path.GetDirectoryName(target) is { Length: > 0 } folder)
                start.WorkingDirectory = folder;
            // Null is not failure here: the shell returns no process for a shortcut it handed to a running app.
            Process.Start(start);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    // Brings a window forward, restoring it first when minimized. Must run inside the click that asked: the
    // non-activating dock may only hand the foreground to another window while it holds that click
    // (ProcessWindows.Activate relies on the same).
    public static bool Activate(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return false;
        if (IsIconic(handle)) ShowWindow(handle, SwRestore);
        return SetForegroundWindow(handle);
    }

    // The window in front has the keyboard now, for NumKeys and the badges' seen-marking.
    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    // Whether the window in front belongs to a shell panel (Start, Search, the quick settings), matched by window
    // class or by the owning process's executable, as PixelPerch's panel_of_exe does.
    public static bool PanelInFront(string className, string? exeName)
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero) return false;
        if (className.Length > 0)
        {
            var name = new StringBuilder(64);
            GetClassName(front, name, name.Capacity);
            if (name.ToString() == className) return true;
        }
        if (exeName is { Length: > 0 })
        {
            GetWindowThreadProcessId(front, out var pid);
            if (pid != 0)
            {
                var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
                if (process != IntPtr.Zero)
                {
                    try
                    {
                        var buffer = new StringBuilder(512);
                        uint size = (uint)buffer.Capacity;
                        if (QueryFullProcessImageName(process, 0, buffer, ref size))
                            return buffer.ToString().EndsWith(exeName, StringComparison.OrdinalIgnoreCase);
                    }
                    finally { CloseHandle(process); }
                }
            }
        }
        return false;
    }

    // The panel's bounds, for moving it.
    public static bool PanelRect(IntPtr window, out RectI rect)
    {
        rect = new RectI();
        if (!GetWindowRect(window, out var native)) return false;
        rect = new RectI(native.Left, native.Top, native.Right, native.Bottom);
        return true;
    }

    // Moves a window keeping its size (a shell panel just clear of the dock); Windows remembers the spot.
    public static void MoveWindow(IntPtr window, int x, int y) =>
        SetWindowPos(window, IntPtr.Zero, x, y, 0, 0, SwpNoSize | SwpNoZorder | SwpNoActivate);

    internal readonly record struct RectI(int Left, int Top, int Right, int Bottom);


    public static void Minimize(IntPtr handle)
    {
        if (handle != IntPtr.Zero && IsWindow(handle)) ShowWindow(handle, SwMinimize);
    }

    // Asks a window to close, as its own close button does; the application may still ask about unsaved work.
    public static void Close(IntPtr handle)
    {
        if (handle != IntPtr.Zero && IsWindow(handle)) PostMessage(handle, WmClose, IntPtr.Zero, IntPtr.Zero);
    }

    // The Start menu, Search and the notification centre with its calendar, asked for with the same keys the
    // keyboard uses: the dock has no shell surface of its own to open, and these are the shell's.
    public static void OpenStart() => SendKeys(VkLWin);
    public static void OpenSearch() => SendKeys(VkLWin, VkS);
    public static void OpenCalendar() => SendKeys(VkLWin, VkN);
    // Windows' quick settings (network, battery, volume), as quick.rs opens them with Win+A.
    public static void OpenQuickSettings() => SendKeys(VkLWin, VkA);
    // The "Quick Link" menu (Win+X): the power-user list a right-click on Windows' own Start button opens.
    public static void OpenQuickLinkMenu() => SendKeys(VkLWin, VkX);
    // Windows' "Show desktop" (Win+D), which the thin strip at the dock's end toggles.
    public static void ShowDesktop() => SendKeys(VkLWin, VkD);
    // Esc, as the keyboard's own key: closes Search when the dock's search button is pressed again.
    public static void Escape() => SendKeys(VkEscape);

    // Ends the application behind a window, as Task Manager's End task does (PixelPerch's EndTask): only the
    // process is terminated, its windows go with it. Explorer, the shell, and BrimDeck itself are never ended.
    public static bool EndTask(IntPtr handle)
    {
        if (handle == IntPtr.Zero || !IsWindow(handle)) return false;
        GetWindowThreadProcessId(handle, out uint pid);
        if (pid == 0 || pid == Environment.ProcessId) return false;
        var process = OpenProcess(ProcessTerminateAndQuery, false, pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            var buffer = new StringBuilder(512);
            uint size = (uint)buffer.Capacity;
            if (QueryFullProcessImageName(process, 0, buffer, ref size)
                && Path.GetFileName(buffer.ToString()).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return false;
            return TerminateProcess(process, 1);
        }
        finally { CloseHandle(process); }
    }

    private static void SendKeys(params ushort[] keys)
    {
        var inputs = new List<INPUT>();
        foreach (ushort key in keys) inputs.Add(Key(key, key == VkLWin ? KeyEventExtended : 0));
        for (int i = keys.Length - 1; i >= 0; i--)
            inputs.Add(Key(keys[i], KeyEventKeyUp | (keys[i] == VkLWin ? KeyEventExtended : 0)));
        SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<INPUT>());
        static INPUT Key(ushort key, uint flags) =>
            new() { Type = 1, Data = new INPUTUNION { Keyboard = new KEYBDINPUT { Key = key, Flags = flags } } };
    }

    private const int GwlExStyle = -20, DwmCloaked = 14, SwRestore = 9, SwMinimize = 6;
    private const uint GwOwner = 4, MonitorDefaultToNearest = 2, WmClose = 0x0010;
    private const long WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
    private const ushort VtLpwstr = 31, VkLWin = 0x5B, VkS = 0x53, VkN = 0x4E, VkA = 0x41, VkX = 0x58, VkD = 0x44, VkEscape = 0x1B;
    private const uint KeyEventExtended = 0x0001, KeyEventKeyUp = 0x0002;
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");

    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }
    [StructLayout(LayoutKind.Sequential)] private struct ImageSize { public int Width, Height; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapShape { public int Type, Width, Height, WidthBytes; public ushort Planes, BitsPixel; public IntPtr Bits; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapHeader { public int Size, Width, Height; public ushort Planes, BitCount; public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }
    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint Type; public INPUTUNION Data; }
    [StructLayout(LayoutKind.Explicit)] private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT Mouse; [FieldOffset(0)] public KEYBDINPUT Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int X, Y; public uint MouseData, Flags, Time; public UIntPtr ExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort Key, Scan; public uint Flags, Time; public UIntPtr ExtraInfo; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig] int GetImage(ImageSize size, int flags, out IntPtr bitmap);
    }
    // Only the methods up to the one used are declared, in their vtable order.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, IntPtr findData, uint flags);
    }
    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        [PreserveSig] int GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
    }

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr handle, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(IntPtr handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder text, int capacity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr handle, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminateAndQuery = 0x0001 | ProcessQueryLimitedInformation;
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    private const uint SwpNoSize = 0x1, SwpNoZorder = 0x4, SwpNoActivate = 0x10;
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr context);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);
    [DllImport("shell32.dll")] private static extern int SHGetPropertyStoreForWindow(IntPtr handle, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, int flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string target, IntPtr context, ref Guid id, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfoW(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(IntPtr handle, int size, out BitmapShape shape);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr context, IntPtr bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapHeader header, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
}
