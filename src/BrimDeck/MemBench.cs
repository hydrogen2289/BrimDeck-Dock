#if MEM_BENCH
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

internal static class MemBench
{
    private static App? _app;
    private static HwndSource? _hwnd;
    private static string? _logPath;
    private static uint _msg;

    internal static long TotalRasters;
    internal static double TotalRasterMs;
    internal static long TotalLabelRefreshes;
    internal static double TotalLabelMs;
    internal static long TotalDirectLayouts;

    private static bool _tracking;
    private static string _trackName = "";
    private static long _trackStart;
    private static long _r0, _l0, _dl0;
    private static double _rms0, _lms0;
    private static int _gc0, _gc1, _gc2;

    internal static void Install(App app)
    {
        AllocTrace.Start();
        var log = Environment.GetEnvironmentVariable("BRIMDECK_MEM_BENCH_LOG");
        if (string.IsNullOrWhiteSpace(log)) return;
        _app = app;
        _logPath = log;
        _msg = RegisterWindowMessage("BrimDeck.MemBench.Cmd");
        _hwnd = new HwndSource(new HwndSourceParameters("BrimDeck.MemBench")
        {
            WindowStyle = unchecked((int)0x80000000),
            ExtendedWindowStyle = 0x80 | 0x08000000,
            Width = 0, Height = 0
        });
        _hwnd.AddHook(WndProc);
        Log(new { ev = "installed", pid = Environment.ProcessId, mode = app.Settings.MemoryMode.ToString(), hwnd = $"0x{_hwnd.Handle:X}", msg = _msg });
    }

    internal static void Uninstall()
    {
        _hwnd?.Dispose();
        _hwnd = null;
        _app = null;
    }

    internal static void RecordRaster(double ms)
    {
        Interlocked.Increment(ref TotalRasters);
        TotalRasterMs += ms;
    }

    internal static void RecordLabel(double ms)
    {
        Interlocked.Increment(ref TotalLabelRefreshes);
        TotalLabelMs += ms;
    }

    internal static void RecordLayout() => Interlocked.Increment(ref TotalDirectLayouts);

    internal static void BeginExpand(string page)
    {
        if (_logPath is null) return;
        _tracking = true;
        _trackName = page;
        _trackStart = Stopwatch.GetTimestamp();
        _r0 = Volatile.Read(ref TotalRasters);
        _rms0 = TotalRasterMs;
        _l0 = Volatile.Read(ref TotalLabelRefreshes);
        _lms0 = TotalLabelMs;
        _dl0 = Volatile.Read(ref TotalDirectLayouts);
        _gc0 = GC.CollectionCount(0);
        _gc1 = GC.CollectionCount(1);
        _gc2 = GC.CollectionCount(2);
    }

    internal static void EndExpandSync(Dispatcher dispatcher, string page)
    {
        if (!_tracking || _logPath is null) return;
        long start = _trackStart;
        double syncMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        long r0 = _r0, l0 = _l0, dl0 = _dl0;
        double rms0 = _rms0, lms0 = _lms0;
        int gc0 = _gc0, gc1 = _gc1, gc2 = _gc2;
        long rSync = Volatile.Read(ref TotalRasters) - r0;
        double rmsSync = TotalRasterMs - rms0;
        long lSync = Volatile.Read(ref TotalLabelRefreshes) - l0;
        double lmsSync = TotalLabelMs - lms0;
        _tracking = false;

        double renderMs = -1;
        long rRender = 0, lRender = 0;
        double rmsRender = 0, lmsRender = 0;

        dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            renderMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            rRender = Volatile.Read(ref TotalRasters) - r0;
            rmsRender = TotalRasterMs - rms0;
            lRender = Volatile.Read(ref TotalLabelRefreshes) - l0;
            lmsRender = TotalLabelMs - lms0;
        });

        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            double bgMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Log(new
            {
                ev = "expand",
                page,
                syncMs = Math.Round(syncMs, 2),
                renderMs = Math.Round(renderMs, 2),
                bgMs = Math.Round(bgMs, 2),
                rastersSync = rSync,
                rasterMsSync = Math.Round(rmsSync, 2),
                rastersRender = rRender,
                rasterMsRender = Math.Round(rmsRender, 2),
                rastersBg = Volatile.Read(ref TotalRasters) - r0,
                rasterMsBg = Math.Round(TotalRasterMs - rms0, 2),
                labelsSync = lSync,
                labelMsSync = Math.Round(lmsSync, 2),
                labelsRender = lRender,
                labelMsRender = Math.Round(lmsRender, 2),
                labelsBg = Volatile.Read(ref TotalLabelRefreshes) - l0,
                labelMsBg = Math.Round(TotalLabelMs - lms0, 2),
                layoutsBg = Volatile.Read(ref TotalDirectLayouts) - dl0,
                gc0 = GC.CollectionCount(0) - gc0,
                gc1 = GC.CollectionCount(1) - gc1,
                gc2 = GC.CollectionCount(2) - gc2
            });
        });
    }

    internal static int Hold;
    private static int Sizes, Moves, Styles, Paints, Erases, Frames;
    private static uint LastPosFlags;
    private static string TakeMessages()
    {
        string text = $"size {Sizes} pos {Moves} framechanged {Frames} lastflags 0x{LastPosFlags:X} style {Styles} paint {Paints} erase {Erases}";
        Sizes = Moves = Styles = Paints = Erases = Frames = 0;
        return text;
    }
    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case 0x0005: Sizes++; break;
            case 0x0047: Moves++; LastPosFlags = lParam == IntPtr.Zero ? 0 : (uint)Marshal.ReadInt32(lParam, IntPtr.Size * 2 + 16); if ((LastPosFlags & 0x0020) != 0) Frames++; break;
            case 0x007D: Styles++; break;
            case 0x000F: Paints++; break;
            case 0x0014: Erases++; break;
        }
        if (msg != _msg || _app is null) return IntPtr.Zero;
        handled = true;
        int cmd = (int)wParam;
        int arg = (int)lParam;
        var app = _app;
        var deck = app.Deck;
        if (deck is null) return IntPtr.Zero;
        switch (cmd)
        {
            case 1: // Trigger mode release
                var sw = Stopwatch.StartNew();
                app.BenchTriggerRelease(arg);
                sw.Stop();
                Log(new { ev = "release", mode = app.Settings.MemoryMode.ToString(), arg, ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2) });
                break;
            case 2: // Trigger Smooth prewarm
                var sw2 = Stopwatch.StartNew();
                app.BenchTriggerPrewarm();
                sw2.Stop();
                Log(new { ev = "prewarm", mode = app.Settings.MemoryMode.ToString(), ms = Math.Round(sw2.Elapsed.TotalMilliseconds, 2) });
                break;
            case 3: // Expand on page
                var page = (DeckPage)arg;
                if (deck.IsExpanded)
                {
                    BeginExpand(page.ToString());
                    deck.SelectPage(page);
                    EndExpandSync(deck.Dispatcher, page.ToString());
                }
                else
                {
                    deck.OpenFromHotkey(page, byKey: false);
                }
                break;
            case 11: // Open on page arg (or close, arg -1) and report the times between the frames of the move
            {
                var watch = Stopwatch.StartNew();
                var gaps = new List<double>(); double last = 0; var lastTime = TimeSpan.Zero;
                EventHandler frame = null!;
                frame = (_, e) =>
                {
                    var time = ((System.Windows.Media.RenderingEventArgs)e).RenderingTime;
                    if (time == lastTime) return;
                    lastTime = time;
                    double now = watch.Elapsed.TotalMilliseconds;
                    gaps.Add(now - last); last = now;
                    if (now < 700) return;
                    System.Windows.Media.CompositionTarget.Rendering -= frame;
                    gaps.RemoveAt(0); gaps.Sort();
                    Log(new { ev = "move", arg, text = gaps.Count == 0 ? "no frames" : $"frames {gaps.Count} in {now:0} ms mean {gaps.Average():0.0} p50 {gaps[gaps.Count / 2]:0.0} p95 {gaps[(int)(gaps.Count * .95)]:0.0} max {gaps[^1]:0.0} over25 {gaps.Count(g => g > 25)} over40 {gaps.Count(g => g > 40)}" });
                };
                System.Windows.Media.CompositionTarget.Rendering += frame;
                if (arg < 0) deck.SetExpanded(false, instant: false);
                else deck.OpenFromHotkey((DeckPage)arg, byKey: false);
                break;
            }
            case 10: // A drag of the open page's corner, for arg milliseconds
                deck.BenchResize(arg, text => Log(new { ev = "resize", text }));
                break;
            case 9: // Hold parts of the open music page still: 1 the bars, 2 the lyric's sweep, 4 the position
                Hold = arg;
                Log(new { ev = "hold", arg });
                break;
            case 12: // Every piece of the layer back to WPF for arg milliseconds, so a picture of WPF's drawing can be set beside the layer's
                RowLayer.Hold(arg);
                Log(new { ev = "layerHold", arg, pieces = RowLayer.Count });
                break;
            case 4: // Collapse
                deck.SetExpanded(false, instant: false);
                Log(new { ev = "collapse" });
                break;
            case 5: // Stats
                var info = GC.GetGCMemoryInfo();
                var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
                Log(new
                {
                    ev = "stats",
                    tag = arg,
                    mode = app.Settings.MemoryMode.ToString(),
                    heapBytes = GC.GetTotalMemory(false),
                    committedBytes = info.TotalCommittedBytes,
                    fullPromotedBytes = full.PromotedBytes,
                    gc0 = GC.CollectionCount(0),
                    gc1 = GC.CollectionCount(1),
                    gc2 = GC.CollectionCount(2),
                    totalRasters = Volatile.Read(ref TotalRasters),
                    totalRasterMs = Math.Round(TotalRasterMs, 1),
                    totalLabels = Volatile.Read(ref TotalLabelRefreshes),
                    totalLabelMs = Math.Round(TotalLabelMs, 1),
                    totalLayouts = Volatile.Read(ref TotalDirectLayouts),
                    directStats = DirectTextRenderer.BenchStats(),
                    browserStats = BrowserRaster.BenchStats(),
                    compactStats = CompactRaster.BenchStats(),
                    notices = IslandNotice.Presented,
                    rowPieces = RowLayer.Count,
                    rowCommits = RowLayer.Commits,
                    rowHolds = RowLayer.Holds,
                    msgs = TakeMessages(),
                    textPasses = TextPlacement.TakePasses(),
                    rowLate = RowLayer.LateLayouts,
                    rowPaints = RowLayer.Paints,
                    rowLayer = RowLayer.Enabled,
                    rowKinds = RowLayer.Describe(),
                    rowRefused = RowLayer.Refusals(),
                    layerDrawn = LayerPicture.Stats() + "; " + RowLayer.LookupStats(),
                    layerEvents = LayerPicture.TakeEvents()
                });
                break;
        }
        return IntPtr.Zero;
    }

    private static void Log(object data)
    {
        if (_logPath is null) return;
        try
        {
            var line = JsonSerializer.Serialize(new { t = DateTimeOffset.Now.ToString("HH:mm:ss.fff"), data });
            File.AppendAllText(_logPath, line + Environment.NewLine);
        }
        catch { }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
}
#endif
