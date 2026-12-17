using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// Soft reads only this property. No real App startup, accounts or user settings are involved.
public sealed class App : Application
{
    public DeckSettings Settings { get; } = new();
}

public partial class MainWindow
{
    private DeckSettings Settings { get; } = new();
    // As the real panel: its own profile decides whether it animates (Soft.For, Soft.At).
    internal DeckSettings PanelSettings => Settings;
    private bool Animates => Soft.For(Settings);
    private DeckPage CurrentPage { get; set; }
    private readonly Button AIUsageButton = new() { Content = "Usage", Width = 60, Height = 24 };
    private readonly Button MusicPageButton = new() { Content = "Music", Width = 60, Height = 24 };
    private readonly Button MonitorPageButton = new() { Content = "Monitor", Width = 60, Height = 24 };
    private readonly Button ShelfPageButton = new() { Content = "Clipboard", Width = 60, Height = 24 };
    private readonly Button WeatherPageButton = new() { Content = "Weather", Width = 60, Height = 24 };
    private readonly Button DevicesPageButton = new() { Content = "Devices", Width = 60, Height = 24 };
    private readonly Button NoticesPageButton = new() { Content = "Notices", Width = 60, Height = 24 };
    private readonly Button AgendaPageButton = new() { Content = "Planner", Width = 60, Height = 24 };
    private readonly Grid PageSwitch = new();
    private readonly Border PageCapsule = new() { Width = 60, Height = 24 };
    private readonly TranslateTransform PageCapsuleShift = new();
    private readonly ScaleTransform PageCapsuleStretch = new();
    private bool _expanded = true, _preview = false;

    // Links the actual production method, including its retry branch and button reorder, rather than testing the helper alone.
    internal static void CheckPageCapsule(Action<string, bool> check)
    {
        var window = new MainWindow { Width = 260, Height = 100, Left = -20000, Top = -20000,
            ShowActivated = false, WindowStyle = WindowStyle.None };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(window.AIUsageButton); buttons.Children.Add(window.MonitorPageButton); buttons.Children.Add(window.MusicPageButton); buttons.Children.Add(window.ShelfPageButton);
        buttons.Children.Add(window.NoticesPageButton);
        window.PageCapsule.RenderTransform = new TransformGroup { Children = { window.PageCapsuleStretch, window.PageCapsuleShift } };
        window.PageSwitch.Children.Add(window.PageCapsule); window.PageSwitch.Children.Add(buttons);
        window.Content = window.PageSwitch;
        try
        {
            window.Show();
            bool pumpOk = PumpCapsule(() => window.PlacePageCapsule());
            bool startsMatched = window.PageCapsule.Width == window.AIUsageButton.ActualWidth;

            window.PageSwitch.Visibility = Visibility.Collapsed;
            window.AIUsageButton.Width = 80;
            pumpOk &= PumpCapsule(() => { for (int i = 0; i < 20; i++) window.PlacePageCapsule(); });
            bool waitsCollapsed = window._capsulePending;

            window.CurrentPage = DeckPage.Monitor;
            window.Settings.PageOrder = [DeckPage.Music, DeckPage.Usage, DeckPage.Monitor];
            window.OrderPageButtons();
            window.MonitorPageButton.Width = 90;
            window.PageSwitch.Visibility = Visibility.Visible;
            pumpOk &= PumpCapsule(() => window.PlacePageCapsule());
            var at = window.MonitorPageButton.TranslatePoint(new Point(), window.PageSwitch).X;
            bool reorderedMatched = !window._capsulePending
                && (double)window.PageCapsule.GetAnimationBaseValue(WidthProperty) == window.MonitorPageButton.ActualWidth
                && Math.Abs((double)window.PageCapsuleShift.GetAnimationBaseValue(TranslateTransform.XProperty) - at) < .5;

            window.Hide(); window.MonitorPageButton.Width = 95;
            pumpOk &= PumpCapsule(() => window.PlacePageCapsule());
            check("page capsule places on active page, waits without spinning when collapsed/hidden, and follows reordered pages",
                pumpOk && startsMatched && waitsCollapsed && reorderedMatched && window._capsulePending);
        }
        finally { window.Close(); }
    }

    // motion-review F8: width changes are drawn via ScaleTransform stretch rather than animating Width.
    internal static void CheckPageCapsuleStretch(Action<string, bool> check)
    {
        var window = new MainWindow { Width = 400, Height = 100, Left = -20000, Top = -20000, ShowActivated = false, WindowStyle = WindowStyle.None };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(window.AIUsageButton); buttons.Children.Add(window.MonitorPageButton); buttons.Children.Add(window.MusicPageButton); buttons.Children.Add(window.ShelfPageButton);
        window.PageCapsule.RenderTransform = new TransformGroup { Children = { window.PageCapsuleStretch, window.PageCapsuleShift } };
        window.PageSwitch.Children.Add(window.PageCapsule); window.PageSwitch.Children.Add(buttons);
        window.Content = window.PageSwitch;
        try
        {
            window.Show();
            window.MonitorPageButton.Width = 90;
            window.CurrentPage = DeckPage.Usage; window.UpdateLayout(); window.PlacePageCapsule();
            window.CurrentPage = DeckPage.Monitor; window.PlacePageCapsule();
            bool widthImmediate = window.PageCapsule.Width == window.MonitorPageButton.ActualWidth && window.MonitorPageButton.ActualWidth == 90;
            if (!BrimDeck.Soft.Enabled) { check("page capsule width updates immediately (stretch skipped with animations off)", widthImmediate); return; }
            bool stretchedNotWidth = !window.PageCapsule.HasAnimatedProperties && window.PageCapsuleStretch.HasAnimatedProperties;
            window.CurrentPage = DeckPage.Monitor; window.PlacePageCapsule();
            check("page capsule sets width immediately, glides via ScaleTransform stretch, and skips stretch when width is unchanged",
                widthImmediate && stretchedNotWidth && !window.PageCapsuleStretch.HasAnimatedProperties && window.PageCapsuleStretch.ScaleX == 1);
        }
        finally { window.Close(); }
    }

    // The header changes size tier: the capsule follows the buttons' new drawn height immediately even before the next layout pass.
    internal static void CheckPageCapsuleFit(Action<string, bool> check)
    {
        var window = new MainWindow { Width = 260, Height = 100, Left = -20000, Top = -20000, ShowActivated = false, WindowStyle = WindowStyle.None };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(window.AIUsageButton); buttons.Children.Add(window.MonitorPageButton); buttons.Children.Add(window.MusicPageButton); buttons.Children.Add(window.ShelfPageButton);
        window.PageCapsule.RenderTransform = new TransformGroup { Children = { window.PageCapsuleStretch, window.PageCapsuleShift } };
        window.PageSwitch.Children.Add(window.PageCapsule); window.PageSwitch.Children.Add(buttons);
        window.Content = window.PageSwitch;
        try
        {
            window.Show();
            var tall = PanelHeader.For(36, 20); var short_ = PanelHeader.For(30, 20);
            window.FitPageButtons(tall); window.UpdateLayout(); window.PlacePageCapsule();
            bool tallOk = window.PageCapsule.Height == tall.ButtonHeight && tall.ButtonHeight == 24;
            window.FitPageButtons(short_);
            bool immediateTier = window.PageCapsule.Height == short_.ButtonHeight && short_.ButtonHeight != tall.ButtonHeight && window.AIUsageButton.ActualHeight == tall.ButtonHeight;
            window.PlacePageCapsule();
            bool keptBeforeLayout = window.PageCapsule.Height == short_.ButtonHeight;
            window.UpdateLayout(); window.PlacePageCapsule();
            check("page capsule follows header tier height immediately, before and after layout",
                tallOk && immediateTier && keptBeforeLayout && window.PageCapsule.Height == window.AIUsageButton.ActualHeight);
        }
        finally { window.Close(); }
    }

    private static bool PumpCapsule(Action arrange)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        int loadedPosts = 0;
        bool inputRan = false, backgroundRan = false, stopped = false, timedOut = false;
        DispatcherHookEventHandler count = (_, e) =>
        {
            if (e.Operation.Priority != DispatcherPriority.Loaded || ++loadedPosts <= 32 || stopped) return;
            stopped = true;
            dispatcher.BeginInvoke(DispatcherPriority.Send, () => frame.Continue = false);
        };
        dispatcher.Hooks.OperationPosted += count;
        using var watchdog = new System.Threading.Timer(_ => dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        { timedOut = true; frame.Continue = false; }), null, TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        try
        {
            arrange();
            dispatcher.BeginInvoke(DispatcherPriority.Input, () => inputRan = true);
            dispatcher.BeginInvoke(DispatcherPriority.Background, () => backgroundRan = true);
            dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
        }
        finally { dispatcher.Hooks.OperationPosted -= count; }
        return !stopped && loadedPosts <= 32 && !timedOut && inputRan && backgroundRan;
    }
}
