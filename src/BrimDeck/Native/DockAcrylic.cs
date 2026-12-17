using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock's glass as real Windows acrylic (DWM system backdrop, DWMSBT_TRANSIENTWINDOW): what lies under the dock is
// blurred by the compositor and the themed surface draws over it. A layered WPF window (AllowsTransparency) cannot
// have a system backdrop, so the dock window is an ordinary one with WindowChrome's frame extended over its whole
// client area, and SetWindowRgn cuts it down to the shape of the glass - rounded island or the bottom strip - so
// everything outside the glass is neither seen nor clicked. Windows 11 22H2 and later only; elsewhere the dock keeps
// its layered, translucent window.
internal static class DockAcrylic
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmsbtTransientWindow = 3; // Acrylic
    private const int DwmwcpRound = 2;

    public static bool Supported => Environment.OSVersion.Version.Build >= 22621;

    // Turns the system backdrop on for the window. False when the compositor refuses, so the caller can keep the
    // layered window's translucency.
    public static bool TryEnable(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return false;
        int backdrop = DwmsbtTransientWindow;
        if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) != 0) return false;
        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        if (DwmExtendFrameIntoClientArea(hwnd, ref margins) != 0) return false;
        // The compositor's own acrylic fills the whole window rectangle and ignores SetWindowRgn, so the window is
        // sized to the glass itself (no transparent margin around it) and DWM rounds its corners (DWMWCP_ROUND).
        int round = DwmwcpRound, dark = 1;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        return true;
    }

    // Cuts the window to the glass (in window DIPs, scaled to physical pixels): a rounded rectangle of the given
    // radius. The system owns the region after SetWindowRgn, so it is not deleted here.
    public static void SetRegion(Window window, Rect glassDip, double scale, double radiusDip)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        scale = scale > 0 ? scale : 1;
        int left = (int)Math.Round(glassDip.Left * scale), top = (int)Math.Round(glassDip.Top * scale);
        int width = Math.Max(1, (int)Math.Round(glassDip.Width * scale)), height = Math.Max(1, (int)Math.Round(glassDip.Height * scale));
        int diameter = Math.Max(0, (int)Math.Round(2 * Math.Max(0, radiusDip) * scale));
        IntPtr region = CreateRoundRectRgn(left, top, left + width + 1, top + height + 1, diameter, diameter);
        if (region != IntPtr.Zero) SetWindowRgn(hwnd, region, true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int ellipseWidth, int ellipseHeight);
    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);
}