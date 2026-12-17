using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Native;

// Files dragged over a lens of TaskbarMirror (DeckSettings.ForceTopmost, or a lifted taskbar) must reach the panel it shows (issue
// 361): the lens is registered as a drop target with WPF's own drop target for the panel's window (DropRelay).
internal static class DropRelayChecks
{
    public static void Run(Action<string, bool> check)
    {
        var target = new Border { Width = 120, Height = 80, Background = Brushes.Gray, AllowDrop = true };
        var window = new Window { Left = 100, Top = 100, Width = 300, Height = 200, ShowInTaskbar = false, ShowActivated = false, WindowStyle = WindowStyle.None, Content = target };
        IntPtr lens = IntPtr.Zero;
        try
        {
            window.Show();
            Settle();
            var panel = new WindowInteropHelper(window).Handle;
            // WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE; WS_POPUP, never shown.
            lens = CreateWindowEx(0x80 | 0x08000000, "STATIC", "lens", 0x80000000, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            bool registered = lens != IntPtr.Zero && DropRelay.Register(lens, panel) && !DropRelay.Register(lens, panel);
            check("drop relay: stand-in lens registers once with OLE", registered);
            if (lens == IntPtr.Zero) return;

            object? made = DropRelay.Make(panel);
            var calls = made?.GetType().GetInterfaces().FirstOrDefault(type => type.GUID == new Guid("00000122-0000-0000-C000-000000000046"));
            check("drop relay: WPF's drop target is made for the window", made is not null && calls is not null);
            if (made is null || calls is null) return;

            int entered = 0, dropped = 0;
            string[]? files = null;
            target.DragEnter += (_, e) => { entered++; e.Effects = DragDropEffects.Copy; e.Handled = true; };
            target.Drop += (_, e) => { dropped++; files = e.Data.GetData(DataFormats.FileDrop) as string[]; e.Handled = true; };
            var data = new DataObject(DataFormats.FileDrop, new[] { @"C:\nowhere\file.txt" });
            var screen = target.PointToScreen(new Point(target.ActualWidth / 2, target.ActualHeight / 2));
            long point = ((long)(int)Math.Round(screen.Y) << 32) | (uint)(int)Math.Round(screen.X);

            object[] enter = [data, 1, point, (int)DragDropEffects.Copy]; // MK_LBUTTON
            calls.GetMethod("OleDragEnter")!.Invoke(made, enter);
            object[] drop = [data, 0, point, (int)DragDropEffects.Copy];
            calls.GetMethod("OleDrop")!.Invoke(made, drop);
            DropRelay.Revoke(lens);
            check("drop relay: OLE enter/drop reach the target with effect and files, and revoke releases registration",
                entered == 1 && (int)enter[3] == (int)DragDropEffects.Copy && dropped == 1
                && files is [@"C:\nowhere\file.txt"] && DropRelay.Register(lens, panel));

            // The drop helper's drag (DropHelper), raised on the window by its point on screen (DropRelay.Forward).
            var forward = DropRelay.Forward.For(panel);
            check("drop relay: a drag from the drop helper can be raised on the window", forward is not null);
            if (forward is null) return;
            entered = 0; dropped = 0; files = null;
            int over = 0, left = 0;
            target.DragOver += (_, e) => { over++; e.Effects = DragDropEffects.Copy; e.Handled = true; };
            target.DragLeave += (_, _) => left++;
            var helped = new DataObject(DataFormats.FileDrop, new[] { @"C:\nowhere\序号" });
            bool enteredOk = forward.Enter(helped, 1, point, (int)DragDropEffects.Copy) == (int)DragDropEffects.Copy && entered == 1;
            bool overOk = forward.Over(1, point, (int)DragDropEffects.Copy) == (int)DragDropEffects.Copy && over == 1;
            forward.Leave();
            check("drop relay: helper enter, over and leave reach the element", enteredOk && overOk && left == 1);
            forward.Enter(helped, 1, point, (int)DragDropEffects.Copy);
            forward.Drop(helped, 0, point, (int)DragDropEffects.Copy);
            check("drop relay: helper drop delivers Unicode file paths to the element", dropped == 1 && files is [@"C:\nowhere\序号"]);
        }
        finally
        {
            if (lens != IntPtr.Zero) { DropRelay.Revoke(lens); DestroyWindow(lens); }
            window.Close();
        }
    }

    private static void Settle() { for (int i = 0; i < 3; i++) Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); }

    [DllImport("user32", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowExW")]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string title, uint style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32")] private static extern bool DestroyWindow(IntPtr window);
}
