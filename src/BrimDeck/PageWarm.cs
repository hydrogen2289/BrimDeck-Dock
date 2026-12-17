using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using BrimDeck.Core;

namespace BrimDeck;

// The smooth memory mode prepares the code that builds and draws the pages once the app has started and has nothing else to do
// (MemoryPlan.WarmAtStart), as PowerWarm does for the power rows: code compiled when a page is first built otherwise runs on the UI
// thread as the page opens, which shows as a stall the first time each page is opened. A published ReadyToRun build already ships
// native code for these types, so reflecting over 60+ classes only bloats CLR metadata and loader heaps; skip the sweep when R2R.
internal static class PageWarm
{
    private static readonly bool IsReadyToRun = DetectReadyToRun();

    private static bool DetectReadyToRun()
    {
        try
        {
            var path = typeof(PageWarm).Assembly.Location;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            using var reader = new PEReader(stream);
            return reader.PEHeaders.CorHeader is { ManagedNativeHeaderDirectory.Size: > 0 };
        }
        catch { return false; }
    }

    public static void Start(Dispatcher dispatcher, DeckSettings settings)
    {
        if (IsReadyToRun) return;
        var due = Enumerable.Range(0, Groups.Length).Where(i => !Started[i] && Groups[i].Wanted(settings)).ToArray();
        if (due.Length == 0) return;
        foreach (int i in due) Started[i] = true;
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => ThreadPool.QueueUserWorkItem(_ => { foreach (int i in due) Run(Groups[i]); }));
    }

    // What a group prepares while Wanted: its types (and their nested types), and the classes whose own preparing is slow.
    private sealed record Group(Func<DeckSettings, bool> Wanted, Type[] Types, Type[] Prepared);

    private static readonly Group[] Groups =
    [
        // The pages' own types (the usage, music, clipboard and devices pages are built by MainWindow), what they draw with, and the
        // layouts they ask for. The verification codes' patterns are compiled as the class is first used: about 290 ms on the UI
        // thread the first time the notices page was built (ReadmeMedia page-switch-perf, 2026-11-30).
        new(_ => true,
        [
            typeof(MainWindow), typeof(PageHandover), typeof(UI),
            typeof(MonitorView), typeof(FigureGauge), typeof(ColumnGraph), typeof(BlockGauge), typeof(MemoryBlock), typeof(NetworkBlock), typeof(StorageBlock),
            typeof(FramesBlock), typeof(ProcessListView), typeof(ProcessCard), typeof(MonitorDraw), typeof(PowerBlock),
            typeof(MusicVisuals), typeof(MusicEqualizer), typeof(MusicMarquee), typeof(MusicControlButton), typeof(MusicSeekSlider),
            typeof(ShelfRowList), typeof(DevicesView), typeof(QuotaBar), typeof(OffPeakBar),
            typeof(MusicLayout), typeof(MonitorLayout), typeof(PanelHeader), typeof(DeckPages),
            typeof(NoticeLetter), typeof(FitLine), typeof(FitLineBox), typeof(ViewportStack), typeof(NoticeRowTexts), typeof(NoticeButtons), typeof(NoticeFade),
            typeof(NoticeHead), typeof(BrimDeck.Core.Notices.RowBatches<BrimDeck.Core.Notices.Notice>),
        ], []),
        new(settings => DeckPages.Shown(settings, DeckPage.Agenda),
        [
            typeof(PlannerPage), typeof(PlannerTimeline), typeof(PlannerOverlay), typeof(AgendaEditor), typeof(AgendaWrapRow), typeof(AgendaDayChip),
            typeof(AgendaFields), typeof(AgendaDraw), typeof(AgendaDateField), typeof(AgendaTimeField), typeof(AgendaRepeatField), typeof(AgendaRemindField),
        ], []),
        new(settings => DeckPages.Shown(settings, DeckPage.Weather),
            [typeof(WeatherView), typeof(WeatherIcons), typeof(WeatherIcon), typeof(WeatherInkText)], []),
        new(settings => settings.NoticesOn, [typeof(IslandNotice)], []),
    ];

    // Which groups have been prepared, or are being prepared, in this run. Declared after Groups, which it is sized by. Used on the UI thread only.
    private static readonly bool[] Started = new bool[Groups.Length];

    private static void Run(Group group)
    {
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in group.Types) Prepare(type);
        foreach (var type in group.Prepared)
        {
            try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex); }
        }

        // The type and its nested types: lambdas and local functions are compiled into nested types of their own.
        static void Prepare(Type type)
        {
            if (type.ContainsGenericParameters) return;
            foreach (var method in type.GetMethods(All)) PrepareMethod(method);
            foreach (var constructor in type.GetConstructors(All)) PrepareMethod(constructor);
            foreach (var nested in type.GetNestedTypes(All)) Prepare(nested);
        }
        static void PrepareMethod(MethodBase method)
        {
            if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() is null) return;
            // A method that cannot be prepared ahead (one the runtime would only compile in its own context) is compiled on first use
            // as before.
            try { RuntimeHelpers.PrepareMethod(method.MethodHandle); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }
}
