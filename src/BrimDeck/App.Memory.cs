using System.Runtime;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// Gives memory back while BrimDeck sits collapsed, as far as the memory mode asks (DeckSettings.MemoryMode, MemoryPlan).
// Starting, reading the usage logs, building a page and loading covers take memory in bursts; afterwards the garbage collector
// keeps the room it grew into, and Windows keeps every page ever touched in the working set, which is the figure Task Manager
// shows. A clean-up compacts the heap, drains finalizers in a second idle pass so native WIC/MIL/D3D9 handles are released,
// asks Windows to release unused heap memory, and takes the process's pages out of the working set.
//
// The three states (MemoryMode):
// - In use (a panel open, the settings open, PanelOrSettingsBusy): nothing is released; a release asked or owed meanwhile waits.
// - Waiting (collapsed, the screen seen): the mode's clean-up (Trim, Saver and Balanced) or heap check (Tidy, Smooth), the heap's
//   pages taken out every HeapPagesEvery and the heap tidied after a usage refresh (every mode). In Smooth, text bitmaps and
//   BrowserLabel retained drawings stay warm across collapse and re-expand, and after IdleRelease without input the deep release
//   runs once.
// - Unseen (the display off or the session locked, DisplayPower.Unseen): the mode's release runs once (ReleaseUnseen: the clean-up
//   at once, or the deep release, 10 seconds after the display goes off and at once on a lock), then the repeated clean-up, the
//   heap check and the heap pages' timer stop until the screen is seen again. Back, they start over as after a use, the repeat
//   counting from the return, and Smooth prepares the scratch D2D target and hidden label drawings again in small ApplicationIdle
//   slices (TriggerPrewarm) so the next expand does not hitch; it does the same when input resumes after its idle release, or the
//   pointer approaches the collapsed surface.
public partial class App
{
    private DispatcherTimer? _trim, _release, _tidy, _finalizerPass, _unseenRelease;
    // When something was last used, and when memory was last given back (null: a clean-up is owed, MemoryPlan.TrimDue).
    private DateTime _usedAt = DateTime.UtcNow;
    private DateTime? _trimmedAt;
    // Whether the screen is unseen as the memory code last saw it (OnUnseenChanged), when it was last seen again, and when the
    // release for going unseen last ran in a mode that cleans up (MemoryPlan.ReleasesWhenUnseen).
    private bool _unseen;
    private DateTime _seenAt = DateTime.MinValue;
    private DateTime? _unseenReleasedAt;
    // Smooth mode: whether its deep release ran (unseen, or IdleRelease without input), and whether prewarm is queued or running.
    private bool _deepReleased, _prewarming;
    private bool _finalizerTrimWs;
    internal MemoryPlan MemoryPlan => MemoryPlan.For(Settings.MemoryMode);

    // Called whenever a panel collapses, when the settings window closes and when the mode changes: a use, which the clean-up waits
    // a quiet stretch after. What BrimDeck does on its own (reading the usage every minute) is not one: counted as a use, it put
    // the balanced mode's clean-up off for good.
    internal void RequestTrim() { _usedAt = DateTime.UtcNow; ScheduleTrim(); TidySoon(); ScheduleAskedRelease(AfterClosing); }

    // ----- A release the user asks for: the tray menu, the ReleaseMemory hotkey, a triple click on the open panel's clock. -----
    // It runs only while every panel is collapsed and the settings window is closed or minimized, for the reasons the clean-up
    // waits for them (PanelOrSettingsBusy): what is on screen would draw its pictures and take its pages back at once, and the
    // collection would stop it for a moment. Asked meanwhile, it is owed and runs once they have closed (RequestTrim). The mode
    // decides what is let go: the clean-up in the saver and balanced modes (TrimNow), the deep release in the smooth mode, which
    // keeps the pages' shared drawings and prepares the rest again in the background once the user is back.
    private bool _releaseAsked;
    private DateTime _askedReleaseAt = DateTime.MinValue;
    private DispatcherTimer? _askedRelease, _askedMeasure;
    private long _askedBefore;
    private string? _memoryNoticeId;
    private static readonly TimeSpan AskedNow = TimeSpan.FromMilliseconds(200);
    // After a panel collapses: its closing movement (DeckSettings.AnimationDuration) ends first.
    private TimeSpan AfterClosing => TimeSpan.FromMilliseconds(Math.Clamp(Settings.AnimationDuration, 0, 2000) + 400);
    // The second pass of the collection runs about 120 ms after the first (CollectAndCompact); the figure is read after it.
    private static readonly TimeSpan MeasureAfter = TimeSpan.FromMilliseconds(1500);

    // False when the request is turned down: a release ran less than MemoryNotice.Cooldown ago.
    internal bool ReleaseMemoryNow()
    {
        if (Exiting || _releaseAsked) return true;
        if (MemoryNotice.Cooling(_askedReleaseAt, DateTime.UtcNow)) { PostMemoryNotice(MemoryNotice.Kind.Recent); return false; }
        _releaseAsked = true;
        if (!Decks.Any(deck => deck.IsExpanded) && PanelOrSettingsBusy()) PostMemoryNotice(MemoryNotice.Kind.AfterSettings);
        ScheduleAskedRelease(AskedNow);
        return true;
    }

    private void ScheduleAskedRelease(TimeSpan after)
    {
        if (!_releaseAsked || Exiting) return;
        if (_askedRelease is null)
        {
            _askedRelease = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher);
            _askedRelease.Tick += (_, _) => RunAskedRelease();
        }
        _askedRelease.Stop(); _askedRelease.Interval = after; _askedRelease.Start();
    }

    private void RunAskedRelease()
    {
        _askedRelease?.Stop();
        // Still open: it waits for the next closing, which calls RequestTrim.
        if (!_releaseAsked || Exiting || PanelOrSettingsBusy()) return;
        _releaseAsked = false;
        _askedReleaseAt = DateTime.UtcNow;
        _askedBefore = PrivateWorkingSet();
        if (MemoryPlan.TrimWhenIdle) { TrimNow(); ScheduleTrim(); }
        else DeepRelease(synchronous: false);
        if (_askedMeasure is null)
        {
            _askedMeasure = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = MeasureAfter };
            _askedMeasure.Tick += (_, _) =>
            {
                _askedMeasure.Stop();
                if (Exiting) return;
                long after = PrivateWorkingSet();
                // Unknown (-1) when Windows gives no figure; a figure that rose meanwhile (a panel opened) gave back nothing.
                PostMemoryNotice(MemoryNotice.Kind.Released, _askedBefore > 0 && after > 0 ? Math.Max(0, _askedBefore - after) : -1);
            };
        }
        _askedMeasure.Stop(); _askedMeasure.Start();
    }

    // One notice at a time: a new one takes the place of one still showing or waiting (its ReplaceKey), and one that has ended is
    // deleted first, so the same words show again.
    private void PostMemoryNotice(MemoryNotice.Kind kind, long freedBytes = 0)
    {
        if (Notices is not { } notices || !Settings.NoticesEnabled) return;
        if (_memoryNoticeId is { } previous && !notices.IsPending(previous)) { notices.Hub.Delete(previous); _memoryNoticeId = null; }
        if (notices.Post(MemoryNotice.Input(kind, freedBytes, DateTimeOffset.Now)).Notice is { } notice) _memoryNoticeId = notice.Id;
    }

    // The figure Task Manager shows for the process: its private working set (PROCESS_MEMORY_COUNTERS_EX2, Windows 11 22H2 with the
    // September 2023 update or later). 0 when Windows does not give it.
    private static long PrivateWorkingSet()
    {
        var counters = new PROCESS_MEMORY_COUNTERS_EX2 { cb = (uint)Marshal.SizeOf<PROCESS_MEMORY_COUNTERS_EX2>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb) ? (long)counters.PrivateWorkingSetSize : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_MEMORY_COUNTERS_EX2
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }
    [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(IntPtr process, ref PROCESS_MEMORY_COUNTERS_EX2 counters, uint size);

    internal void WeatherReleased()
    {
        WeatherData.ReleaseCachedSnapshots(KeepWeatherKey());
        _trimmedAt = null;
        ScheduleTrim();
    }

    private string? KeepWeatherKey()
    {
        if (!ShownSettings.Any(s => s.WeatherPage)) return null;
        return WeatherData.ActiveCityKey(Settings);
    }

    private bool PanelOrSettingsBusy() =>
        Decks.Any(deck => deck.IsExpanded || deck.IsResizing) || _settingsWindow is { WindowState: not WindowState.Minimized };

    internal bool CanTrimBackgroundWork => !Exiting && !PanelOrSettingsBusy();

    private void ScheduleTrim()
    {
        _trim?.Stop();
        // Nothing while unseen (the release on going unseen was the last); the repeat resumes TrimEvery after the return.
        if (Exiting || MemoryPlan.NextTrim(_usedAt, _trimmedAt, _seenAt, _unseen) is not { } due) return;
        if (_trim is null)
        {
            _trim = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher);
            _trim.Tick += (_, _) => Trim();
        }
        var wait = due - DateTime.UtcNow;
        _trim.Interval = wait > TimeSpan.FromSeconds(1) ? wait : TimeSpan.FromSeconds(1);
        _trim.Start();
    }

    private bool _powerWarmed;

    internal void WarmPowerIfNeeded()
    {
        if (Exiting || _powerWarmed || !MemoryPlan.WarmAtStart) return;
        if (!ShownSettings.Any(s => s.MonitorPage && s.ShowsExpanded(ExpandedItem.Power))) return;
        _powerWarmed = true;
        PowerWarm.Start(Dispatcher);
    }

    private void Trim()
    {
        _trim?.Stop();
        if (Exiting || _unseen || MemoryPlan.TrimDue(_usedAt, _trimmedAt) is null) return;
        // Someone is using a panel or the settings: try again after the next quiet stretch.
        if (PanelOrSettingsBusy()) { RequestTrim(); return; }
        TrimNow();
        // While nothing is used, again after the mode's period.
        ScheduleTrim();
    }

    // The clean-up itself, for Trim, for the release on going unseen (ReleaseUnseen) and for a release the user asks for in a mode
    // that cleans up (ReleaseMemoryNow).
    private void TrimNow()
    {
        _trimmedAt = DateTime.UtcNow;
        // Keep the single active city's weather snapshot (~20 KB) so re-opening Weather doesn't synchronously read disk JSON.
        WeatherData.ReleaseCachedSnapshots(KeepWeatherKey());
        WeatherCache.ReleaseMemory();
        WeatherNotices.PruneExpired();
        PlaceFinder.Shared.ReleaseMemory();
        NoticeSoundPlayer.ClearCache();
        if (!MemoryPlan.KeepCaches)
        {
            CompactText.ClearCaches();
            UI.ClearStaticCaches();
            MonitorDraw.ClearStaticCaches();
            Notices?.Icons.TrimCache(32);
            Lyrics?.TrimCache(16);
            Shelf?.TrimCache(32);
            ShelfFiles.TrimCache(128, 32);
            ModelDetails.ClearStaticCaches();
            QuotaBar.ClearStaticCaches();
            IslandDecor.ClearCaches();
        }
        foreach (var deck in Decks) deck.TrimNoticeWindowGpuCaches();
        CollectAndCompact(trimWorkingSet: true, synchronous: false);
    }

    // Two-step compaction: first pass collects managed garbage and queues finalizers (such as BitmapSourceSafeMILHandle
    // wrapping native WIC/MIL/D3D9 surfaces); the second pass runs after the finalizer thread has drained, releasing
    // finalized wrappers, optimizing native heaps, and optionally trimming the working set.
    private void CollectAndCompact(bool trimWorkingSet, bool synchronous)
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        if (synchronous)
        {
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            OptimizeNativeHeaps(trimWorkingSet);
            return;
        }
        _finalizerTrimWs |= trimWorkingSet;
        if (_finalizerPass is null)
        {
            _finalizerPass = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(140) };
            _finalizerPass.Tick += (_, _) => RunFinalizerCompactionPass();
        }
        _finalizerPass.Stop();
        _finalizerPass.Start();
    }

    private void RunFinalizerCompactionPass()
    {
        _finalizerPass?.Stop();
        bool trimWs = _finalizerTrimWs;
        _finalizerTrimWs = false;
        if (Exiting || PanelOrSettingsBusy()) return;
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        OptimizeNativeHeaps(trimWs);
        if (!trimWs) ThreadPool.QueueUserWorkItem(_ => HeapPages.Trim());
    }

    private static void OptimizeNativeHeaps(bool trimWorkingSet)
    {
        HeapPages.OptimizeHeaps();
        if (trimWorkingSet) SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    // The check of the heap in Smooth mode (MemoryPlan.TidyEvery): TidyAfterUse after a panel collapses, and every TidyEvery
    // while collapsed and the screen is seen; it stops while unseen and starts over on the return (OnUnseenChanged). Each check
    // also looks at how long there has been no input (GetLastInputInfo), for the deep release after IdleRelease.
    private void ScheduleTidy()
    {
        if (Exiting || _unseen || MemoryPlan.TidyEvery is not { } every) { _tidy?.Stop(); return; }
        if (_tidy is null)
        {
            _tidy = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher);
            _tidy.Tick += (_, _) => Tidy();
        }
        if (_tidy.Interval != every) _tidy.Interval = every;
        if (!_tidy.IsEnabled) _tidy.Start();
    }

    private static readonly TimeSpan TidyAfterUse = TimeSpan.FromSeconds(15);
    private void TidySoon()
    {
        if (Exiting || _unseen || MemoryPlan.TidyEvery is null) return;
        ScheduleTidy();
        _tidy!.Stop(); _tidy.Interval = TidyAfterUse; _tidy.Start();
    }

    private void Tidy()
    {
        if (Exiting || _unseen || MemoryPlan.TidyEvery is not { } every) { _tidy?.Stop(); return; }
        if (_tidy!.Interval != every) _tidy.Interval = every;
        if (PanelOrSettingsBusy()) return;

        // Smooth mode, the screen seen: no keyboard or mouse input for IdleRelease runs the deep release once; input again
        // prepares what it let go.
        if (MemoryPlan.IdleRelease is { } idleThreshold)
        {
            var idle = UserInputIdle();
            if (!_deepReleased && idle >= idleThreshold)
            {
                DeepRelease(synchronous: false);
                return;
            }
            if (_deepReleased && idle < TimeSpan.FromSeconds(30))
            {
                TriggerPrewarm();
                return;
            }
        }

        long used = GC.GetGCMemoryInfo(GCKind.FullBlocking).PromotedBytes;
        if (used > 0 && GC.GetGCMemoryInfo().TotalCommittedBytes - used < MemoryPlan.TidyAbove) return;
        CollectAndCompact(trimWorkingSet: false, synchronous: false);
    }

    // Smooth mode's release while the user is away (unseen, or IdleRelease without input) or asks for it: frees hidden label
    // drawings, raster pixel caches, secondary caches, and trims working set while keeping built page trees and the active city's
    // weather snapshot so returning needs no visual tree rebuild or disk read. It also stands for the clean-up owed after the
    // start (TrimDue), which would otherwise run on the return and take back what the prewarm prepares.
    private void DeepRelease(bool synchronous)
    {
        _unseenRelease?.Stop();
        StopKeptReadings();
        if (Exiting || MemoryPlan.TrimWhenIdle || PanelOrSettingsBusy()) return;
        _deepReleased = true;
        _prewarming = false;
        _trimmedAt = DateTime.UtcNow;
        WeatherData.ReleaseCachedSnapshots(KeepWeatherKey());
        WeatherCache.ReleaseMemory();
        WeatherNotices.PruneExpired();
        PlaceFinder.Shared.ReleaseMemory();
        NoticeSoundPlayer.ClearCache();
        Notices?.Icons.TrimCache(48);
        Lyrics?.TrimCache(16);
        Shelf?.TrimCache(48);
        ShelfFiles.TrimCache(128, 32);
        BrowserLabel.ReleaseHiddenDrawings(Dispatcher);
        CompactText.ClearCaches();
        foreach (var deck in Decks) deck.TrimNoticeWindowGpuCaches();
        CollectAndCompact(trimWorkingSet: true, synchronous: synchronous);
    }

    // Called when the user returns after a Smooth deep release (the screen seen again, input resumes, or pointer approaches):
    // warms the scratch D2D target, active weather snapshot, and hidden label drawings in small ApplicationIdle slices.
    internal void TriggerPrewarm()
    {
        ResumeKeptReadings();
        if (Exiting || !_deepReleased || _prewarming || MemoryPlan.TrimWhenIdle) return;
        _deepReleased = false;
        _prewarming = true;
        if (KeepWeatherKey() is { Length: > 0 } key) WeatherData.PrewarmSnapshotAsync(key);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () =>
        {
            if (Exiting || MemoryPlan.TrimWhenIdle) { _prewarming = false; return; }
            BrowserRaster.WarmScratchTarget();
            var deck = Deck;
            if (deck is null || deck.IsExpanded) { _prewarming = false; return; }
            BrowserLabel.PrewarmLabels(Dispatcher, deck.ExpandedHost, () => _prewarming = false);
        });
    }

    // Called from MainWindow.TrackPointer when the cursor approaches the collapsed surface.
    internal void OnPointerApproaching(bool entered)
    {
        if (entered && HeapPages.Out) ThreadPool.QueueUserWorkItem(_ => HeapPages.Prefetch());
        ResumeKeptReadings();
        if (_deepReleased && !MemoryPlan.TrimWhenIdle) TriggerPrewarm();
    }

    // The smooth mode's monitor readings kept for a closed page (MemoryPlan.KeepReading). Away: the screen unseen (the display off,
    // the session locked), or the deep release after IdleRelease without input; the kept readings stop then, and start again when
    // the user is back.
    private bool _keptReadingsAway;
    private bool KeepsPageReadings => MemoryPlan.KeepReading && !DisplayPower.Unseen && !_keptReadingsAway && ShownSettings.Any(s => DeckPages.Shown(s, DeckPage.Monitor));
    private void StopKeptReadings()
    {
        if (!MemoryPlan.KeepReading || Exiting) return;
        _keptReadingsAway = true;
        // An open page goes on being read; once it closes, its readings linger as in the other modes (LingerPageExtras).
        if (!_pageExtras || _presentingMonitor.Count > 0) return;
        _pageLinger?.Stop(); _pageExtras = false;
        ApplyMonitorDemand(lingered: true);
    }
    private void ResumeKeptReadings()
    {
        if (!_keptReadingsAway || Exiting || DisplayPower.Unseen) return;
        _keptReadingsAway = false;
        // Still lingering since the user left: the linger stops and the readings go on.
        if (_pageExtras) { LingerPageExtras(); return; }
        StartKeptReadings();
    }
    // The smooth mode reads what the panels' monitor pages show from the start, before a page is first opened, and again when the
    // user is back or the page is switched on: as if the page had just closed. Called on the UI thread.
    internal void StartKeptReadings()
    {
        if (Exiting || _presentingMonitor.Count > 0 || !KeepsPageReadings) return;
        var demand = ExpandedDemand.None;
        bool power = false;
        foreach (var deck in Decks)
            if (deck.KeptMonitorDemand is { } shown) { demand |= shown; power |= deck.KeptMonitorPower; }
        if (demand == ExpandedDemand.None) return;
        // A page opened before has said whether it has room for the power line; one never opened goes by the settings.
        if (_lastPageDemand == ExpandedDemand.None) _pagePower = power;
        // Already read for: only a page whose items changed in the settings asks again.
        if (_pageExtras && demand == _lastPageDemand) return;
        _lastPageDemand = demand;
        _pageExtras = true;
        ApplyMonitorDemand(lingered: false);
    }

    // Called from MainWindow.SetExpanded(true): cancels any pending unseen release and marks the session active.
    internal void OnPanelExpanded()
    {
        if (HeapPages.Out) ThreadPool.QueueUserWorkItem(_ => HeapPages.Prefetch());
        _unseenRelease?.Stop();
        _deepReleased = false;
    }

    // The heap pages' timer (every mode, HeapPagesEvery) and the one-off clean-up after the start. The heap pages' timer stops while
    // the screen is unseen (OnUnseenChanged); a start in a locked session stops it as soon as DisplayPower reports the lock.
    internal void InstallMemorySessionWatch()
    {
        _heapPages = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = HeapPagesEvery };
        _heapPages.Tick += (_, _) =>
        {
            // Not while a panel or the settings are open: what they show uses its pages on every frame.
            if (Exiting || _unseen || PanelOrSettingsBusy()) return;
            ThreadPool.QueueUserWorkItem(_ => HeapPages.Trim());
        };
        if (!_unseen) _heapPages.Start();
        // The window and its fonts are ready well before the first usage refresh. Return
        // their cold pages first without pausing the dispatcher for a full collection.
        bool first = true;
        _bootTrim = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(2) };
        _bootTrim.Tick += (_, _) =>
        {
            _bootTrim.Stop();
            if (first && !Exiting)
            {
                first = false;
                _bootTrim.Interval = TimeSpan.FromSeconds(12);
                _bootTrim.Start();
                if (!_unseen && !PanelOrSettingsBusy() && PrivateWorkingSet() > (80L << 20))
                    ThreadPool.QueueUserWorkItem(_ => HeapPages.Trim());
                return;
            }
            if (Exiting || PanelOrSettingsBusy()) return;
            CollectAndCompact(trimWorkingSet: true, synchronous: false);
        };
        _bootTrim.Start();
    }

    private DispatcherTimer? _heapPages, _bootTrim, _refreshTidy;
    private static readonly TimeSpan HeapPagesEvery = TimeSpan.FromSeconds(20);

    // Periodic usage refreshes allocate transient JSON/HTTP buffers that leave 20-45 MB of committed dead GC segments
    // sitting in the working set while collapsed. Schedule a quiet Background compaction once the refresh settles;
    // HeapPages.Trim() runs after the second compaction pass finishes so dead segments stay out of PrivWS. Every mode; not while
    // unseen, when the usage is not synced on its own and the release on going unseen was the last.
    internal void TidyAfterUsageRefresh()
    {
        if (Exiting || _unseen || PanelOrSettingsBusy()) return;
        if (_refreshTidy is null)
        {
            _refreshTidy = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(1500) };
            _refreshTidy.Tick += (_, _) =>
            {
                _refreshTidy.Stop();
                if (Exiting || _unseen || PanelOrSettingsBusy()) return;
                if (GC.GetGCMemoryInfo().TotalCommittedBytes > (12L << 20))
                    CollectAndCompact(trimWorkingSet: false, synchronous: false);
                else
                    ThreadPool.QueueUserWorkItem(_ => HeapPages.Trim());
            };
        }
        _refreshTidy.Stop();
        _refreshTidy.Start();
    }

    internal void UninstallMemorySessionWatch()
    {
        _heapPages?.Stop();
        _bootTrim?.Stop();
        _refreshTidy?.Stop();
        _finalizerPass?.Stop();
        _unseenRelease?.Stop();
        _askedRelease?.Stop();
        _askedMeasure?.Stop();
    }

    // The display went off or came back on, or the session locked or unlocked (DisplayPower.Changed). Only a change of Unseen
    // matters here: the display going off in a locked session (or the reverse) changes nothing, except that a lock brings a
    // release still waiting for the display forward.
    private void OnUnseenChanged()
    {
        if (Exiting) return;
        bool unseen = DisplayPower.Unseen;
        if (unseen == _unseen)
        {
            if (unseen && DisplayPower.Locked && _unseenRelease?.IsEnabled == true) { _unseenRelease.Stop(); QueueUnseenRelease(); }
            return;
        }
        _unseen = unseen;
        if (unseen)
        {
            StopKeptReadings();
            // Nothing periodic until the user is back: the release below is the last.
            _trim?.Stop(); _tidy?.Stop(); _heapPages?.Stop(); _refreshTidy?.Stop();
            // A lock is a deliberate leave, so the release runs at once; a display that went off may come straight back (a
            // brief sleep of the monitor), so it waits UnseenReleaseAfter.
            if (DisplayPower.Locked) QueueUnseenRelease();
            else
            {
                if (_unseenRelease is null)
                {
                    _unseenRelease = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher) { Interval = UnseenReleaseAfter };
                    _unseenRelease.Tick += (_, _) => ReleaseUnseen();
                }
                _unseenRelease.Stop(); _unseenRelease.Start();
            }
            return;
        }
        // Back: the timers start over as after a use, the repeated clean-up TrimEvery from now (MemoryPlan.NextTrim).
        _unseenRelease?.Stop();
        _seenAt = DateTime.UtcNow;
        ResumeKeptReadings();
        if (!MemoryPlan.TrimWhenIdle && _deepReleased) TriggerPrewarm();
        ScheduleTrim();
        ScheduleTidy();
        _heapPages?.Start();
    }

    private static readonly TimeSpan UnseenReleaseAfter = TimeSpan.FromSeconds(10);
    private void QueueUnseenRelease() => Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, ReleaseUnseen);

    // The one release as the screen becomes unseen, in every mode: the clean-up in the modes that clean up (unless nothing was
    // used since the last unseen release, MemoryPlan.ReleasesWhenUnseen), the deep release in the smooth mode (unless it already
    // ran, after IdleRelease without input). Not while a panel or the settings are open: the clean-ups resume once the user is
    // back, and the owed or repeated clean-up runs then.
    private void ReleaseUnseen()
    {
        _unseenRelease?.Stop();
        if (Exiting || !_unseen) return;
        if (MemoryPlan.TrimWhenIdle)
        {
            if (PanelOrSettingsBusy() || !MemoryPlan.ReleasesWhenUnseen(_usedAt, _trimmedAt, _unseenReleasedAt)) return;
            TrimNow();
            _unseenReleasedAt = _trimmedAt;
        }
        else if (!_deepReleased) DeepRelease(synchronous: false);
    }

    // The mode changed in the settings: the samplers take its linger and its interval, the clean-up and the collector its rules,
    // and what moves on the row clock its frame rates, the running steps included (RowFrames.Use).
    internal void ApplyMemoryMode()
    {
        var plan = MemoryPlan;
        RowFrames.Use(plan);
        _keptReadingsAway = false;
        BrowserLabel.KeepDrawingsWhenHidden = plan.KeepCaches;
        if (!plan.KeepCaches)
        {
            _deepReleased = false;
            _prewarming = false;
            BrowserLabel.ReleaseHiddenDrawings(Dispatcher);
        }
        foreach (var deck in Decks) { deck?.ScheduleWeatherRelease(); deck?.ScheduleAgendaRelease(); }
        Monitor?.UsePlan(plan);
        // A sampler already running reads at the mode's interval from its next reading on.
        if (Monitor is not null) ApplyMonitorDemand(lingered: false);
        Devices?.UsePlan(plan);
        if (Media is not null) UseMediaPlan(Media, plan);
        if (plan.WarmAtStart) { WarmMonitor(); WarmPowerIfNeeded(); PageWarm.Start(Dispatcher, Settings); }
        // Once the start (or the settings) has settled, so the panels' settings are their own.
        if (plan.KeepReading) Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, StartKeptReadings);
        RequestTrim();
        ScheduleTidy();
    }

    private static void UseMediaPlan(MediaSessions media, MemoryPlan plan) { media.MeterLinger = plan.MediaLinger; media.RecentCoverCount = plan.RecentCovers; }

    // The smooth mode sets up the system readings' counters ahead (SystemSampler.Warm), at start and when the monitor page is
    // switched on, so the first opening of the page does not wait for them.
    private void WarmMonitor()
    {
        if (Exiting || !ShownSettings.Any(s => DeckPages.Shown(s, DeckPage.Monitor))) return;
        Monitor ??= CreateMonitor();
        Monitor.Warm();
    }

    // Called when the settings change. A page switched off keeps what it built and read with for the mode's ReleaseAfter, counted
    // from the last change of the settings: switched on again within it (its switch being tried), the page, its readings and the
    // players are there at once. After that they are let go, and built or started again should the page be switched on later.
    internal void RequestRelease()
    {
        if (Exiting) return;
        if (_release is null)
        {
            _release = new DispatcherTimer(DispatcherPriority.ApplicationIdle, Dispatcher);
            _release.Tick += (_, _) => ReleaseUnused();
        }
        _release.Stop(); _release.Interval = MemoryPlan.ReleaseAfter; _release.Start();
    }

    // Lets go of what nothing switched on uses any longer: the pages the panels built, the system readings (their thread and
    // counters), the devices' sources, the players, and the clipboard page's pictures. Each is kept while anything still shows it
    // (the collapsed row's readings, its battery, its music), and made again when first asked for.
    private void ReleaseUnused()
    {
        _release?.Stop();
        if (Exiting) return;
        var shown = ShownSettings.ToList();
        bool monitorWanted = shown.Any(s => s.MonitorPage || s.ShowsMonitor(s.Style));
        bool devicesWanted = shown.Any(s => s.DevicesPage || s.ShowsDevices(s.Style));
        bool clipboardWanted = shown.Any(s => s.ClipboardPage);
        bool musicWanted = shown.Any(s => s.MediaWanted);
        bool noticesWanted = shown.Any(s => s.NoticesEnabled);
        bool released = false, later = false;
        foreach (var deck in Decks) released |= deck.ReleaseHiddenPages();
        if (Monitor is { } monitor && !monitorWanted && _presentingMonitor.Count + _stripMonitor.Count + _heldStrip.Count == 0 && !_pageExtras)
        {
            // Still lingering after its last reading: once it has paused, its thread waits and ends at once.
            if (!monitor.Resting) later = true;
            else { Monitor = null; monitor.Dispose(); released = true; }
        }
        if (Devices is { } devices && !devicesWanted && _devicePages.Count + _deviceStrips.Count == 0 && !_deviceSettings)
        {
            if (devices.Demand != DeviceDemand.None) later = true;
            else { Devices = null; _deviceNotices = null; devices.Changed -= DeviceBatteriesChanged; devices.Dispose(); released = true; }
        }
        if (_restingMedia is { } media) { _restingMedia = null; media.Dispose(); released = true; }
        if (!musicWanted && Media is null && _restingMedia is null) Lyrics?.Rest();
        if (!clipboardWanted) released |= Shelf.Rest();
        if (!noticesWanted) Notices?.Icons.Clear();
        if (!QuotaWantedAnywhere) { Usage?.ReleaseAll(); DesktopSources.ClearTraeCache(); }
        else Usage?.PruneDisabled(DataSettings());
        if (later) { _release!.Interval = TimeSpan.FromSeconds(15); _release.Start(); }
        // What was let go leaves the figure with the next clean-up, which is owed now in every mode.
        if (released) { _trimmedAt = null; ScheduleTrim(); }
    }

    private static TimeSpan UserInputIdle()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        uint elapsedMs = unchecked((uint)Environment.TickCount - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    [StructLayout(LayoutKind.Sequential)] private struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

#if MEM_BENCH
    internal void BenchTriggerRelease(int arg)
    {
        if (MemoryPlan.TrimWhenIdle)
        {
            foreach (var deck in Decks) { deck.BenchReleaseHiddenTransientViews(); }
            _trimmedAt = null;
            _usedAt = DateTime.UtcNow - TimeSpan.FromHours(1);
            Trim();
            // Flush the second finalizer compaction pass synchronously for deterministic benchmark checkpoints.
            if (_finalizerPass?.IsEnabled == true)
            {
                _finalizerPass.Stop();
                GC.WaitForPendingFinalizers();
                RunFinalizerCompactionPass();
            }
        }
        else
        {
            // Smooth mode: arg == 0 triggers the deep release; arg == 1 triggers normal active Tidy.
            if (arg == 1) CollectAndCompact(trimWorkingSet: false, synchronous: true);
            else DeepRelease(synchronous: true);
        }
    }

    internal void BenchTriggerPrewarm()
    {
        TriggerPrewarm();
    }
#endif
}
