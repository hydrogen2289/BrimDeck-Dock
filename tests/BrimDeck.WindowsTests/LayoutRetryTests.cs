using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using BrimDeck;

// The 2026-10-28 hang: a retry that posted itself to the dispatcher while its button sat under a collapsed parent spun the UI thread.
internal static class LayoutRetryTests
{
    public static void Run(Action<string, bool> check)
    {
        var button = new Button { Content = "Usage", Width = 60, Height = 20 };
        var parent = new Border { Child = button };
        var window = new Window { Width = 200, Height = 100, ShowInTaskbar = false, ShowActivated = false, Content = parent, WindowStyle = WindowStyle.None, Left = -20000, Top = -20000 };
        try
        {
            window.Show();
            Pump(DispatcherPriority.ApplicationIdle);
            parent.Visibility = Visibility.Collapsed;
            button.Width = 80;
            Pump(DispatcherPriority.ApplicationIdle);
            bool ready() => LayoutRetry.Laid(button);
            bool notReadyCollapsed = !ready() && button.ActualWidth > 0;

            int ran = 0, posted = 0;
            var hooks = Dispatcher.CurrentDispatcher.Hooks;
            DispatcherHookEventHandler count = (_, e) => { if (e.Operation.Priority == DispatcherPriority.Loaded) posted++; };
            hooks.OperationPosted += count;
            LayoutRetry.WhenReady(window, ready, () => ran++);
            var wait = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            timer.Tick += (_, _) => { timer.Stop(); wait.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(wait);
            hooks.OperationPosted -= count;
            check($"waiting under a collapsed parent does not spin dispatcher (posted {posted}) or fire early",
                notReadyCollapsed && posted < 5 && ran == 0);

            parent.Visibility = Visibility.Visible;
            Pump(DispatcherPriority.ApplicationIdle);
            bool ranOnce = ran == 1;
            parent.InvalidateMeasure(); Pump(DispatcherPriority.ApplicationIdle);
            check("LayoutRetry runs once when the button is laid out and does not fire again", ranOnce && ran == 1);
        }
        finally { window.Close(); }
    }

    private static void Pump(DispatcherPriority priority)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(priority, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
