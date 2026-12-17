using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace BrimDeck;

// The linked IslandBorder.cs asks the panel's row layer to hand its drawing back to WPF before the island moves. This test window
// has no row layer, so there is nothing to hand back.
internal static class RowLayer
{
    public static void Check(MainWindow window) { }
}

// A minimal window for the linked production MainWindow.Shadow.cs. No App, settings or account data is loaded.
public partial class MainWindow : Window
{
    private readonly Grid ShadowHost = new() { Opacity = 0 };
    private readonly CompactShadowView IslandShadow = new();
    private readonly IslandBorder Island = new();

    public MainWindow()
    {
        ShowInTaskbar = false;
        var root = new Grid();
        root.Children.Add(ShadowHost);
        root.Children.Add(Island);
        ShadowHost.Children.Add(IslandShadow);
        Content = root;
        InitializeShadow();
    }

    internal static void CheckShadowLifetime()
    {
        var references = CreateAndClose();
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
        for (int i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Check("closed shadow window and elements can be collected", references.All(reference => !reference.IsAlive));
    }

    // What the shadow last took from the island (CompactShadowView keeps it private: it only draws with it).
    private static T Shadow<T>(CompactShadowView shadow, string field)
        => (T)typeof(CompactShadowView).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shadow)!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference[] CreateAndClose()
    {
        var window = new MainWindow();
        try
        {
            new WindowInteropHelper(window).EnsureHandle();
            window.Island.CornerRadius = new CornerRadius(8);
            window.Island.ShoulderRadius = 10;
            Check("corner and shoulder radius changes reach the shadow",
                Shadow<CornerRadius>(window.IslandShadow, "_corners") == new CornerRadius(8) && Shadow<double>(window.IslandShadow, "_shoulder") == 10);
            window.Island.Background = new SolidColorBrush(Colors.Black);
            window.Island.SurfaceOpacity = 0.5;
            bool seeThrough = !Shadow<bool>(window.IslandShadow, "_occludeInterior");
            window.Island.SurfaceOpacity = 1;
            Check("the shadow leaves out its middle only under an opaque surface",
                seeThrough && Shadow<bool>(window.IslandShadow, "_occludeInterior"));
        }
        finally { window.Close(); }

        window.Island.CornerRadius = new CornerRadius(3);
        window.Island.ShoulderRadius = 2;
        Check("closed window no longer handles shadow property changes",
            Shadow<CornerRadius>(window.IslandShadow, "_corners") == new CornerRadius(8) && Shadow<double>(window.IslandShadow, "_shoulder") == 10);
        return [new(window), new(window.Island), new(window.IslandShadow)];
    }

    private static void Check(string name, bool condition)
    {
        if (!condition) throw new InvalidOperationException("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }
}
