using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// Previews of an application's windows beside its dock button, following PixelPerch's peek.rs: live pictures Windows
// itself draws (DWM thumbnails) on our glass, each with its title and a close button. The popup never takes focus;
// the dock opens it when the pointer rests on a button and closes it once the pointer has left both.
internal sealed class DockPeek
{
    private sealed class Preview(DockWindowInfo window, Border plate, Border frame, TextBlock title)
    {
        public DockWindowInfo Window = window;
        public Border Plate = plate;
        public Border Frame = frame;
        public TextBlock Title = title;
        public IntPtr Thumb;
    }

    private Window? _host;
    private IntPtr _hostHwnd;
    private readonly StackPanel _column = new() { Orientation = Orientation.Horizontal };
    private readonly List<Preview> _previews = [];
    private DockItem? _item;
    private bool _shown;

    private const double PlateWidth = 168, PlateHeight = 104, Gap = 8;

    // Shows the windows of `item` above `anchorRectPx` (device px, the dock cell's bounds on screen).
    public void Show(DockItem item, Rect anchorRectPx)
    {
        _item = item;
        var host = _host ??= BuildHost();
        // Thumbnails are re-registered for every show: a source window that is gone must not linger.
        Clear();
        var sources = item.Windows.Where(w => !w.IsMinimized).Take(4).ToList();
        if (sources.Count == 0) return;
        foreach (var source in sources)
        {
            var title = new TextBlock
            {
                FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(6, 4, 6, 2), MaxWidth = PlateWidth - 26
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "PanelPrimary");
            var close = new TextBlock
            {
                Text = "✕", FontSize = 10.5, Margin = new Thickness(0, 4, 8, 2),
                HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand
            };
            close.SetResourceReference(TextBlock.ForegroundProperty, "PanelSecondary");
            var head = new Grid();
            head.Children.Add(title);
            head.Children.Add(close);
            var headHost = new Border
            {
                Child = head, Margin = new Thickness(6, 4, 6, 4)
            };
            headHost.SetResourceReference(Border.BackgroundProperty, "PanelInset");
            // The frame the DWM thumbnail draws into; RegisterThumbnails locates it after the host is laid out.
            var frame = new Border { Height = PlateHeight - 34, Margin = new Thickness(6, 0, 6, 6) };
            var plate = new Border
            {
                Width = PlateWidth, Margin = new Thickness(0, 0, sources.Count > 1 ? Gap : 0, 0),
                CornerRadius = new CornerRadius(PanelTheme.Corner(8)),
                Child = new StackPanel { Children = { headHost, frame } }
            };
            plate.SetResourceReference(Border.BackgroundProperty, "PanelSurface");
            var window = source.Handle;
            close.MouseLeftButtonUp += (_, _) => { DockWindows.Close(window); Hide(); };
            headHost.MouseDown += (_, _) => { DockWindows.Activate(window); Hide(); };
            _column.Children.Add(plate);
            _previews.Add(new Preview(source, plate, frame, title));
        }
        // Layout: above the cell, horizontally inside the screen, never over the dock's own top edge.
        host.Width = _previews.Count * (PlateWidth + Gap);
        host.Height = PlateHeight;
        host.Left = (anchorRectPx.Left + anchorRectPx.Width / 2) / SystemScale() - host.Width / 2;
        host.Left = Math.Max(4, host.Left);
        host.Top = anchorRectPx.Top / SystemScale() - PlateHeight - 6;
        if (!host.IsVisible) { host.Show(); }
        _shown = true;
        _hostHwnd = new WindowInteropHelper(host).EnsureHandle();
        // The thumbnails draw into the frames' screen positions, which only exist once the host has been arranged;
        // registration waits for that layout pass.
        host.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, RegisterThumbnails);
        foreach (var preview in _previews) preview.Title.Text = preview.Window.Title;
    }

    public void Hide()
    {
        if (!_shown) return;
        _shown = false;
        Clear();
        _host?.Hide();
    }

    public void Dispose()
    {
        Clear();
        _host?.Close();
        _host = null;
        _shown = false;
    }

    private Window BuildHost()
    {
        var host = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, Topmost = true, ShowActivated = false, ShowInTaskbar = false,
            SizeToContent = SizeToContent.Manual, Content = _column,
            Title = Loc.T("程序坞预览", "Dock previews")
        };
        host.SourceInitialized += (_, _) => WindowsHost.ConfigureOverlay(host, capturable: false);
        host.Closed += (_, _) => { _host = null; };
        host.Deactivated += (_, _) => { };
        return host;
    }

    private void RegisterThumbnails()
    {
        if (_hostHwnd == IntPtr.Zero || !_shown) return;
        foreach (var preview in _previews)
        {
            // The frame the thumbnail draws into; its screen position comes from the finished layout.
            var frame = preview.Frame;
            if (PresentationSource.FromVisual(frame) is not HwndSource source) continue;
            var point = frame.PointToScreen(new Point(0, 0));
            double scale = VisualTreeHelper.GetDpi(frame).DpiScaleX;
            if (scale <= 0) scale = 1;
            var props = new ThumbProps
            {
                Flags = RectDestination | Opacity | Visible | SourceClientAreaOnly,
                Destination = new RectI
                {
                    Left = (int)Math.Round(point.X), Top = (int)Math.Round(point.Y),
                    Right = (int)Math.Round(point.X + frame.ActualWidth * scale),
                    Bottom = (int)Math.Round(point.Y + frame.ActualHeight * scale)
                },
                Opacity = 255, Visible = true, SourceClientAreaOnly = true
            };
            if (DwmRegisterThumbnail(_hostHwnd, preview.Window.Handle, out var thumb) == 0)
            {
                DwmUpdateThumbnailProperties(thumb, ref props);
                preview.Thumb = thumb;
            }
        }
    }

    private void Clear()
    {
        foreach (var preview in _previews)
            if (preview.Thumb != IntPtr.Zero) DwmUnregisterThumbnail(preview.Thumb);
        _previews.Clear();
        _column.Children.Clear();
    }

    private double SystemScale() =>
        PresentationSource.FromVisual(_host) is { } source && source.CompositionTarget is { } target && target.TransformToDevice.M11 > 0
            ? target.TransformToDevice.M11 : 1;

    private const uint RectDestination = 0x1, Opacity = 0x4, Visible = 0x8, SourceClientAreaOnly = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct ThumbProps
    {
        public uint Flags;
        public RectI Destination;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool SourceClientAreaOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectI { public int Left, Top, Right, Bottom; }

    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(IntPtr thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref ThumbProps properties);
}
