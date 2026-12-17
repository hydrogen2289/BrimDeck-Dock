using System.Runtime.InteropServices;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock registered with the shell as an app bar (PixelPerch's taskbar/appbar.rs): SHAppBarMessage ABM_NEW once,
// ABM_SETPOS whenever the strip changes, ABM_REMOVE when the dock hides or leaves. Windows keeps the strip out of the
// work area for us; if it does not (a hidden Windows taskbar can still be holding the same bottom strip), the work
// area is set directly (SPI_SETWORKAREA) and the windows that filled the old work area are moved along, as
// PixelPerch's workarea.rs does. Nothing is broadcast, so Explorer does not argue with it.
internal sealed class DockAppBar : IDisposable
{
    private const uint AbmNew = 0x0000, AbmRemove = 0x0001, AbmSetPos = 0x0003;
    private const uint AbeBottom = 3;
    private const uint WmAppBar = 0x8000 + 0x51;
    private const uint SpiGetWorkArea = 0x0030, SpiSetWorkArea = 0x002F;
    private const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010, SwpAsyncWindowPos = 0x4000;
    private const uint MonitorDefaultToNearest = 2;

    private PxRect? _held;
    private PxRect _monitor;
    private PxRect _workBefore;
    private bool _workChanged;

    public PxRect? Held => _held;

    // Makes the strip Windows holds for the window `hwnd` be `want` (null: hold nothing). An unchanged strip sends
    // nothing, so a reply from the shell cannot loop.
    public void Update(IntPtr hwnd, PxRect monitor, PxRect? want)
    {
        if (hwnd == IntPtr.Zero || monitor.Width <= 0 || monitor.Height <= 0)
        {
            if (_held is not null) Release();
            return;
        }
        _monitor = monitor;
        if (want == _held) return;
        if (want is null)
        {
            Release();
            return;
        }
        var strip = want.Value;
        if (_held is null)
        {
            var data = Data(hwnd, strip);
            // Refused (the shell already has too many bars): hold nothing and leave the work area alone.
            if (SHAppBarMessage(AbmNew, ref data) == UIntPtr.Zero) return;
        }
        var set = Data(hwnd, strip);
        SHAppBarMessage(AbmSetPos, ref set);
        _held = strip;
        // Windows normally applies the strip to the work area with ABM_SETPOS. If the work area still reaches below
        // the strip's top, take it out here and carry the maximised windows along.
        if (ReadWork(out var work) && DockWorkArea.Taken(work, monitor, strip) is { } next) SetWork(next);
    }

    public void Dispose() => Release();

    private void Release()
    {
        if (_held is not null)
        {
            var data = Data(IntPtr.Zero, _held.Value);
            SHAppBarMessage(AbmRemove, ref data);
            _held = null;
        }
        if (_workChanged)
        {
            _workChanged = false;
            if (ReadWork(out var work))
            {
                // Give back what was there before the dock held its strip.
                var back = work with
                {
                    Left = Math.Min(work.Left, _workBefore.Left), Top = Math.Min(work.Top, _workBefore.Top),
                    Right = Math.Max(work.Right, _workBefore.Right), Bottom = Math.Max(work.Bottom, _workBefore.Bottom)
                };
                if (back != work)
                {
                    var rect = ToRect(back);
                    if (SystemParametersInfo(SpiSetWorkArea, 0, ref rect, 0)) MoveWindows(work, back);
                }
            }
        }
    }

    private void SetWork(PxRect next)
    {
        if (!ReadWork(out var old) || old == next) return;
        var rect = ToRect(next);
        if (SystemParametersInfo(SpiSetWorkArea, 0, ref rect, 0))
        {
            if (!_workChanged) { _workBefore = old; _workChanged = true; }
            MoveWindows(old, next);
        }
    }

    // Moves the visible maximised and snapped windows of this monitor whose edges lay on the old work area so they
    // fill the new one instead (asynchronously, so a hung window cannot hold up the dock).
    private void MoveWindows(PxRect oldWork, PxRect newWork)
    {
        var anchor = ToRect(oldWork);
        IntPtr monitor = MonitorFromRect(ref anchor, MonitorDefaultToNearest);
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || !(IsZoomed(hwnd) || IsWindowArranged(hwnd))) return true;
            if (MonitorFromWindow(hwnd, MonitorDefaultToNearest) != monitor) return true;
            if (!GetWindowRect(hwnd, out var r)) return true;
            if (DockWorkArea.Followed(new PxRect(r.Left, r.Top, r.Right, r.Bottom), oldWork, newWork) is not { } to) return true;
            SetWindowPos(hwnd, IntPtr.Zero, to.Left, to.Top, to.Width, to.Height, SwpNoZOrder | SwpNoActivate | SwpAsyncWindowPos);
            return true;
        }, IntPtr.Zero);
    }

    private static bool ReadWork(out PxRect work)
    {
        var rect = default(RECT);
        if (SystemParametersInfo(SpiGetWorkArea, 0, ref rect, 0))
        {
            work = new PxRect(rect.Left, rect.Top, rect.Right, rect.Bottom);
            return true;
        }
        work = default;
        return false;
    }

    private static RECT ToRect(PxRect r) => new() { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };

    private static APPBARDATA Data(IntPtr hwnd, PxRect strip) => new()
    {
        cbSize = (uint)Marshal.SizeOf<APPBARDATA>(), hWnd = hwnd, uCallbackMessage = WmAppBar, uEdge = AbeBottom,
        rc = ToRect(strip), lParam = IntPtr.Zero
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage, uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("shell32.dll")] private static extern UIntPtr SHAppBarMessage(uint message, ref APPBARDATA data);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfo(uint action, uint param, ref RECT rect, uint flags);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowArranged(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref RECT rect, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
}