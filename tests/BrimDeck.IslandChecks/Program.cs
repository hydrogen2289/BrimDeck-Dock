using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using BrimDeck;
using BrimDeck.Core;
using BrimDeck.Native;

// The notice window's warm-up on the real IslandNotice (IslandNotice.Prepare shows the window once, far off screen and transparent,
// a few seconds after the panel starts, before any island has been laid out). The App and the MainWindow are not started (their
// constructors read the user's settings, accounts and monitors); the window needs only the App's settings and notice icons and the
// MainWindow's default collapsed shape, so those are stood in for.
//   exit code 0: the warm-up neither throws nor leaves the window shown; 1: it does (the first failure is printed).
internal static class Checks
{
    [STAThread]
    private static int Main(string[] args)
    {
        // "line [folder]": the collapsed row's midline and baseline, measured on its parts drawn offscreen (CompactLineChecks).
        if (args is ["line", ..]) return CompactLineChecks.Run(args.Length > 1 ? args[1] : null);
        if (args is ["toasts"]) { WindowsToastChecks.Run(); return 0; }
        if (args is ["clipboard"]) return ClipboardChecks.Run();
        if (args is ["picker"]) return PickerMarkChecks.Run();
        // "rings": the round marks' circles and faces at their middles (RoundMarkChecks).
        if (args is ["rings", ..]) return RoundMarkChecks.Run(args.Length > 1 ? args[1] : null);
        if (args is ["weather-preview", ..]) return WeatherPreviewChecks.Run(args.Length > 1 ? args[1] : null);
        // "placement": a DirectWrite text is drawn again when a parent moves it to a new device-pixel phase (TextPlacementChecks).
        if (args is ["placement"]) return TextPlacementChecks.Run();
        if (args is ["settings-lines"]) return SettingsLineChecks.Run();
        // "agent-icons": the copies of the icons coding agents' reports name (AgentIconChecks).
        if (args is ["agent-icons"]) return AgentIconChecks.Run();
        if (args is ["music-launchers"]) return MusicLauncherChecks.Run();
        try
        {
            CheckMoveContext();
            if (MainWindow.CompactHostWidth(1000, 1920, 1920, false, 0) != 1120 ||
                MainWindow.CompactHostWidth(1056, 1920, 1120, true, 0) != 1120 ||
                MainWindow.CompactHostWidth(1056.1, 1920, 1120, true, 0) != 1177 ||
                MainWindow.CompactHostWidth(920, 1920, 1120, true, 0) != 1120 ||
                MainWindow.CompactHostWidth(910, 1920, 1120, true, 0) != 1030 ||
                MainWindow.CompactHostWidth(1910, 1920, 1120, true, 0) != 1920 ||
                MainWindow.CompactHostWidth(900, 1920, 1120, true, 1) != 1920)
                return Fail("lyric changes should reuse the host without clipping the island or its shadow");
            var quotaApp = new AppEntry { QuotaSource = ProviderId.Codex };
            var metric = new UsageMetric(MetricKind.Percent, "week") { Percent = 20 };
            var prior = new ProviderSnapshot(ProviderId.Codex) { Metrics = [metric] };
            var fresh = new ProviderSnapshot(ProviderId.Codex) { Metrics = [metric with { }], UsageNote = "updated" };
            if (MainWindow.CompactQuotasChanged([quotaApp], [prior], [fresh]))
                return Fail("a usage-only refresh should keep the compact row");
            fresh.Metrics = [metric with { Percent = 25 }];
            if (!MainWindow.CompactQuotasChanged([quotaApp], [prior], [fresh]))
                return Fail("a changed quota should redraw the compact row");
            fresh.Metrics = [metric];
            prior.LastSeenAt = DateTimeOffset.UtcNow;
            if (!MainWindow.CompactQuotasChanged([quotaApp], [prior], [fresh]))
                return Fail("an identical fresh reading should replace a dimmed restored quota");
            var shift = new TranslateTransform { X = 4 };
            if (!MainWindow.AtAnimationTarget(shift, TranslateTransform.XProperty, 4d) || shift.HasAnimatedProperties)
                return Fail("a settled surface should need no animation clock");
            if (MainWindow.AtAnimationTarget(shift, TranslateTransform.XProperty, 12d))
                return Fail("a changed surface should animate");
            var delayed = new DoubleAnimation(4, 12, TimeSpan.FromSeconds(1)) { BeginTime = TimeSpan.FromSeconds(1) };
            shift.BeginAnimation(TranslateTransform.XProperty, delayed);
            if (!MainWindow.AtAnimationTarget(shift, TranslateTransform.XProperty, 4d) || shift.HasAnimatedProperties || shift.X != 4)
                return Fail("reversing before an animation starts should detach the old clock at the requested position");
            Console.WriteLine("PASS: settled, changed and reversing animation targets");

            var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
            Set(app, "Settings", new DeckSettings());
            var center = (NoticeCenter)RuntimeHelpers.GetUninitializedObject(typeof(NoticeCenter));
            Set(center, "Icons", new NoticeIcons(Dispatcher.CurrentDispatcher, _ => Task.FromResult<byte[]?>(null), _ => false));
            Set(app, "Notices", center);
            var deck = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
            const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(MainWindow).GetField("_app", instance)!.SetValue(deck, app);
            var window = new IslandNotice(deck, app);
            try { window.Prepare(); }
            catch (Exception ex) { return Fail($"warm-up threw {ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}"); }
            Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.ApplicationIdle, () => { });
            if (window.IsVisible) return Fail("warm-up left the notice window shown");
            if (window.Covering) return Fail("warm-up left the notice window covering the island");
            Console.WriteLine("PASS: the notice window warms up without throwing and ends hidden");
            // Prepare skips effects until the first layout has supplied a shape.
            var monitor = new DipRect(0, 0, 1920, 1080);
            var shape = CollapsedGeometry.Resolve(app.Settings, CompactStyle.Capsule, monitor, monitor);
            typeof(IslandNotice).GetField("_shape", instance)!.SetValue(window, shape);
            var rest = new System.Windows.Rect(0, 0, shape.Surface.Width, shape.Surface.Height);
            typeof(IslandNotice).GetField("_island", instance)!.SetValue(window, rest);
            var scale = typeof(IslandNotice).GetField("_k", instance)!;
            scale.SetValue(window, 1d);
            window.Prepare();
            var lights = ((System.Windows.Controls.Panel)window.Content).Children.OfType<System.Windows.Controls.Canvas>()
                .SelectMany(layer => layer.Children.OfType<System.Windows.FrameworkElement>())
                .Where(layer => layer.Effect is System.Windows.Media.Effects.BlurEffect).ToArray();
            if (lights.Length != 5) return Fail("expected five notification light and shade effects");
            var effects = lights.Select(layer => layer.Effect).ToArray();
            window.Prepare();
            if (!lights.Select(layer => layer.Effect).SequenceEqual(effects))
                return Fail("preparing the same surface replaced its blur effects");
            scale.SetValue(window, (double)scale.GetValue(window)! + 1);
            window.Prepare();
            if (lights.Where((layer, i) => ReferenceEquals(layer.Effect, effects[i])).Any())
                return Fail("changing the notification design scale retained an old blur radius");
            Console.WriteLine("PASS: the notice window reuses its effects until the surface scale changes");
            // The spring steps the clip before the first nonzero opacity. The returning row must
            // already fit the moving edges on that frame and keep its natural width throughout.
            typeof(IslandNotice).GetField("_restIsland", instance)!.SetValue(window, rest);
            typeof(IslandNotice).GetField("_cx", instance)!.SetValue(window, rest.Width / 2);
            var picture = new System.Windows.Media.Imaging.RenderTargetBitmap((int)rest.Width, (int)rest.Height, 96, 96, PixelFormats.Pbgra32);
            typeof(IslandNotice).GetMethod("ShowIslandPicture", instance)!.Invoke(window, [picture]);
            var row = (System.Windows.Controls.Image)typeof(IslandNotice).GetField("_returnImage", instance)!.GetValue(window)!;
            row.Opacity = 0;
            var clip = typeof(IslandNotice).GetMethod("UpdateReboundClips", instance)!;
            clip.Invoke(window, [rest.Width / 2]);
            if (row.Clip is not RectangleGeometry cut || cut.Rect.Width > rest.Width / 2 || cut.Rect.Width <= 0
                || Math.Abs(cut.Rect.Left + cut.Rect.Right - rest.Width) > .001 || row.Width != rest.Width)
                return Fail("the first visible return frame must clip the centred row without scaling it");
            row.Opacity = 1;
            clip.Invoke(window, [rest.Width]);
            if (row.Clip is not null || row.Width != rest.Width) return Fail("the settled row must be fully visible");
            Console.WriteLine("PASS: the returning row keeps its width and is clipped from the first fade frame until it fits");
            CheckNoticeGap(window, deck, shape);
            NoticeRenderingChecks.CheckBackdrop(window, deck, shape);
            window.Close();
            CheckMotionHandoff();
            WindowsToastChecks.Run();
            NoticeRenderingChecks.Run();
            CheckBinaryRows();
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static void CheckMoveContext()
    {
        bool moving = true;
        int reads = 0, orders = 0;
        // No real window belongs to monitor zero. After the move, the first poll must see the desktop.
        using var host = new WindowsHost(() => IntPtr.Zero, () => IntPtr.Zero, () => null,
            backgroundWindows: () => false, occupiedArea: () => { reads++; return null; })
        { HoldContext = () => moving };
        host.OrderChecked += () => orders++;
        foreach (var context in new[] { ScreenContext.Occupied, ScreenContext.Borderless })
        {
            Set(host, "Current", context);
            host.Poll();
            if (host.DetectNow() != context || reads != 0)
                throw new InvalidOperationException("a timer or dock change rechecked window rules during a move");
        }
        if (orders != 2) throw new InvalidOperationException("a move stopped the window order watch");
        moving = false;
        host.Poll();
        if (host.Current != ScreenContext.Desktop || reads != 1)
            throw new InvalidOperationException("the final position was not checked after a move");
        Console.WriteLine("PASS: moves hold overlap and full-screen rules until the final position");
    }

    private static void CheckBinaryRows()
    {
        // An empty SQLite file is enough for a read-only SELECT of literal values.
        var path = System.IO.Path.GetTempFileName();
        try
        {
            var desktop = new BrimDeck.Native.DesktopSources();
            var rows = new List<string>();
            bool read = desktop.ReadBlobs(path, "SELECT X'00FF01' UNION ALL SELECT X'' UNION ALL SELECT X'FE00'",
                bytes => rows.Add(Convert.ToHexString(bytes)));
            if (!read || !rows.SequenceEqual(["00FF01", "", "FE00"]) ||
                desktop.ReadBlobs(path, "SELECT missing FROM missing_table", _ => throw new InvalidOperationException()))
                throw new InvalidOperationException("Binary usage metadata did not survive the SQLite row boundary.");
            Console.WriteLine("PASS: SQLite delivers binary usage rows intact and reports failed reads");
        }
        finally { System.IO.File.Delete(path); }
    }

    private static void CheckNoticeGap(IslandNotice window, MainWindow deck, CollapsedShape shape)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        void SetField(string name, object value) => typeof(IslandNotice).GetField(name, flags)!.SetValue(window, value);
        var gap = typeof(IslandNotice).GetMethod("InHoverGap", flags)!;
        bool Inside(double x, double y) => (bool)gap.Invoke(window, [new System.Windows.Point(x, y)])!;
        void Place(double top)
        {
            var capsule = shape with { Surface = new DipRect(100, top, 400, 32) };
            Set(deck, "Collapsed", capsule);
            SetField("_shape", capsule);
            SetField("_stageRect", new System.Windows.Rect(80, 0, 440, 64));
            SetField("_restIsland", new System.Windows.Rect(20, top, 400, 32));
            SetField("_island", new System.Windows.Rect(20, top, 400, 32));
        }
        Place(5);
        if (!Inside(40, 0) || !Inside(220, 4) || Inside(220, 5) || Inside(220, -1))
            throw new InvalidOperationException("the notice should bridge exactly the capsule's gap");
        SetField("_reboundUsed", true);
        SetField("_cx", 220d);
        SetField("_drawnWidth", 120d);
        if (Inside(40, 0) || !Inside(160, 0) || !Inside(279, 4) || Inside(280, 0))
            throw new InvalidOperationException("the hover gap must follow the live rebound width");
        Place(CollapsedHover.BridgeMaxGap + 1);
        if (Inside(220, 4)) throw new InvalidOperationException("a lowered notice should leave the gap alone");
        Console.WriteLine("PASS: the notice bridges the capsule gap only across its current width");
    }

    private static void CheckMotionHandoff()
    {
        // Resizing any of the notice windows can raise Rendering in the middle of a step.
        var tick = typeof(Motion).GetMethod("Tick", BindingFlags.Static | BindingFlags.NonPublic)!;
        void Frame() => tick.Invoke(null, [null, EventArgs.Empty]);
        int outgoing = 0, incoming = 0;
        Motion.Start(new System.Windows.Controls.Border(), _ =>
        {
            if (++outgoing == 1)
            {
                Motion.Start(new System.Windows.Controls.Border(), _ => { incoming++; return false; });
                Frame();
            }
            return false;
        });
        Frame();
        if (outgoing != 1 || incoming != 0) throw new InvalidOperationException("nested rendering advanced a motion twice");
        Frame();
        if (incoming != 1) throw new InvalidOperationException("the new motion was lost on handoff");
        Console.WriteLine("PASS: a nested render cannot remove the next notice's motion");
    }

    private static void Set(object target, string property, object value)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            var field = type.GetField($"<{property}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field is not null) { field.SetValue(target, value); return; }
        }
        throw new InvalidOperationException("no backing field for " + property);
    }

    private static int Fail(string message) { Console.Error.WriteLine("FAIL: " + message); return 1; }
}
