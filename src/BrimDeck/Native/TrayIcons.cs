using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BrimDeck.Native;

// The tray icons the dock can reach, read out of Explorer's overflow toolbar (NotifyIconOverflowWindow's
// ToolbarWindow32). Windows 11 draws the visible tray itself in XAML and a dock that merely coexists with Explorer
// never sees Shell_NotifyIcon's messages (PixelPerch intercepts them as the taskbar replacement, which a coexisting
// dock cannot), so the icons the dock hosts are the overflowed ones: read across the process boundary once per
// refresh, shown on the dock, clicked through to their applications with the callback message the icon asked for.
//
// Buttons are read with TBBUTTON into a buffer allocated in Explorer's address space; the icon comes from the
// toolbar's image list, whose handle works across processes with the ImageList API. Icons whose tooltip or callback
// cannot be read are skipped rather than shown broken.
internal static class TrayIcons
{
    internal sealed record Icon(nint Source, uint Uid, uint Callback, ImageSource? Image, string Tip);

    private const uint TbButtonCount = 0x0418, TbGetButton = 0x0417, TbGetButtonText = 0x0445, TbGetImageList = 0x0449;
    private const uint ProcessVmOperation = 0x0008, ProcessVmRead = 0x0010;
    private const uint MemCommit = 0x1000, MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const int ToolbarClassNameLength = 64;

    // The toolbar windows that can hold tray icons: the overflow window's toolbar, and (on Windows 10) the visible
    // tray's own toolbar.
    private static List<nint> Toolbars()
    {
        var bars = new List<nint>();
        var overflow = FindWindow("NotifyIconOverflowWindow", null);
        if (overflow != nint.Zero)
        {
            var toolbar = FindWindowEx(overflow, nint.Zero, "ToolbarWindow32", null);
            if (toolbar != nint.Zero) bars.Add(toolbar);
        }
        var tray = FindWindow("Shell_TrayWnd", null);
        if (tray != nint.Zero)
        {
            var notify = FindWindowEx(tray, nint.Zero, "TrayNotifyWnd", null);
            var pager = notify != nint.Zero ? FindWindowEx(notify, nint.Zero, "SysPager", null) : nint.Zero;
            var toolbar = pager != nint.Zero ? FindWindowEx(pager, nint.Zero, "ToolbarWindow32", null) : nint.Zero;
            if (toolbar != nint.Zero) bars.Add(toolbar);
        }
        return bars;
    }

    // Every tray icon the toolbars hold, in toolbar order. Costly (a buffer per toolbar in Explorer's address
    // space); called from the dock's periodic refresh, not from a hot path.
    internal static List<Icon> Read()
    {
        var icons = new List<Icon>();
        foreach (var toolbar in Toolbars())
        {
            int count = (int)SendMessage(toolbar, TbButtonCount, nint.Zero, nint.Zero);
            if (count <= 0 || count > 512) continue;
            uint pid = GetWindowThreadProcessId(toolbar, out uint process);
            if (process == 0 || process == (uint)Environment.ProcessId) continue;
            var access = ProcessVmOperation | ProcessVmRead;
            var processHandle = OpenProcess(access, false, process);
            if (processHandle == nint.Zero) continue;
            try
            {
                int buttonSize = Marshal.SizeOf<TbButton>();
                var remote = VirtualAllocEx(processHandle, nint.Zero, (nuint)(buttonSize + 512), MemCommit, PageReadWrite);
                if (remote == nint.Zero) continue;
                try
                {
                    // The image list once per toolbar: its handle works across processes.
                    var imageList = SendMessage(toolbar, TbGetImageList, nint.Zero, nint.Zero);
                    for (int index = 0; index < count; index++)
                    {
                        if (SendMessage(toolbar, TbGetButton, (nint)index, remote) == nint.Zero) continue;
                        var bytes = new byte[buttonSize];
                        if (!ReadProcessMemory(processHandle, remote, bytes, buttonSize, out _)) continue;
                        var button = MemoryMarshal.Read<TbButton>(bytes);
                        if (button.DwData == nint.Zero) continue;
                        // The icon's own data: source window, id, callback message (the 64-bit tray layout).
                        var data = new byte[64];
                        if (!ReadProcessMemory(processHandle, button.DwData, data, data.Length, out _)) continue;
                        var source = (nint)BitConverter.ToInt64(data, 0);
                        uint uid = BitConverter.ToUInt32(data, 8);
                        uint callback = BitConverter.ToUInt32(data, 12);
                        if (source == nint.Zero || callback == 0) continue;
                        string tip = ReadTip(toolbar, index, remote + buttonSize, processHandle);
                        icons.Add(new Icon(source, uid, callback, ImageOf(imageList, button.IBitmap), tip));
                    }
                }
                finally { VirtualFreeEx(processHandle, remote, 0, MemRelease); }
            }
            finally { CloseHandle(processHandle); }
        }
        return icons;
    }

    // The button's tooltip: its string pointer, else TB_GETBUTTONTEXT into the remote buffer.
    private static string ReadTip(nint toolbar, int index, nint remoteString, nint process)
    {
        try
        {
            var text = SendMessage(toolbar, TbGetButtonText, (nint)index, remoteString);
            if (text > 1)
            {
                var bytes = new byte[256];
                if (ReadProcessMemory(process, remoteString, bytes, bytes.Length, out _))
                    return Encoding.Unicode.GetString(bytes).TrimEnd('\0');
            }
        }
        catch (Exception ex) when (ex is OverflowException or InvalidOperationException) { }
        return "";
    }

    private static ImageSource? ImageOf(nint imageList, int index)
    {
        if (imageList == nint.Zero || index < 0) return null;
        try
        {
            var handle = ImageList_GetIcon(imageList, index, 0);
            if (handle == nint.Zero) return null;
            try
            {
                var made = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                made.Freeze();
                return made;
            }
            finally { DestroyIcon(handle); }
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException) { return null; }
    }

    // A click on the dock's copy of the icon, sent the way Windows' taskbar sends it: the callback message with the
    // icon's id and the pointer position.
    internal static void Click(Icon icon, uint message, int x, int y) =>
        PostMessage(icon.Source, icon.Callback, (nint)icon.Uid, (nuint)((y << 16) | (x & 0xFFFF)));

    internal static void LeftClick(Icon icon) { Click(icon, WmLButtonDown, 0, 0); Click(icon, WmLButtonUp, 0, 0); }
    internal static void RightClick(Icon icon) { Click(icon, WmRButtonDown, 0, 0); Click(icon, WmRButtonUp, 0, 0); }

    private const uint WmLButtonDown = 0x201, WmLButtonUp = 0x202, WmRButtonDown = 0x204, WmRButtonUp = 0x205;

    [StructLayout(LayoutKind.Sequential)]
    private struct TbButton
    {
        public int IBitmap;
        public int IdCommand;
        public byte FsState;
        public byte FsStyle;
        public byte Reserved1;
        public byte Reserved2;
        public nint DwData;
        public nint IString;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint after, string className, string? windowName);
    [DllImport("user32.dll")] private static extern nint SendMessage(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint window, uint message, nint wParam, nuint lParam);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern nint VirtualAllocEx(nint process, nint address, nuint size, uint type, uint protect);
    [DllImport("kernel32.dll")] private static extern bool VirtualFreeEx(nint process, nint address, nuint size, uint type);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, byte[] buffer, int size, out int read);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("comctl32.dll")] private static extern nint ImageList_GetIcon(nint imageList, int index, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
