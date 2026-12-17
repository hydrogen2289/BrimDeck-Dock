using System.Runtime.InteropServices;
using BrimDeck.Core.Notices;
using Microsoft.Win32;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace BrimDeck.Native;

public enum NoticeSourceState
{
    Off,
    // Windows has not been asked yet; the user grants access from the settings.
    NeedsAccess,
    // Access is denied (or was revoked) in Windows' privacy settings.
    Denied,
    // Receiving the notification named by each log entry, with periodic full-list reconciliation.
    EventLog,
    // Receiving by reading the notification list on a timer (the log cannot be used).
    Polling,
    Failed
}

// WindowsToastReader prefers SQLite and uses UserNotificationListener for compatibility. Without package identity Windows does not
// raise its change event for BrimDeck. When Windows writes its notification database (WindowsNoticeDatabase) the loop looks
// up the ids after the newest and hands a new notification over as soon as Windows returns it. A push notification log entry
// names the notification and its application, so the loop reads that one notification and hands it over at once (it comes
// later than the database, and names what the lookup missed); the whole list is read in the background for baselines,
// removals, the safety reading and when the log cannot be used (WindowsNoticeLoop decides which, this class does the Windows
// side). A step that fails waits longer after each failure in a row. The first reading after starting or being granted access
// is a baseline: notices already there are not shown again. The first after waking hands over what arrived meanwhile as
// Missed (WindowsNoticeList). Events are raised on a worker thread.
internal sealed class WindowsNoticeSource : IDisposable
{
    public const string OwnAppId = "BrimDeck.Desktop";
    // A reading Windows does not answer (seen after waking) is given up, and the listener taken again (life-L5).
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(15);
    // The same for one notification a log entry named: a lookup takes milliseconds, so one that has not returned by then has
    // hung like a reading that does not return.
    private static readonly TimeSpan LookupLimit = TimeSpan.FromSeconds(5);
    // How often, and how far apart, a notification the log named is looked up again when Windows cannot return it yet (LookUpNow).
    private const int MissedLooks = 5;
    private static readonly TimeSpan MissedLookWait = TimeSpan.FromMilliseconds(100);
    private static readonly WindowsToastStore Store = new(WindowsToastStore.Database,
        () => AccessStatus() == UserNotificationListenerAccessStatus.Allowed);
    private readonly WindowsToastReader _reader;
    private readonly WindowsNoticeLoop _loop = new(DateTimeOffset.UtcNow);
    private readonly object _gate;
    private readonly Dictionary<string, Windows.ApplicationModel.AppInfo> _apps = new(StringComparer.OrdinalIgnoreCase);
    // The name and icon a desktop program registered for its notifications, read once per application id.
    private readonly Dictionary<string, (string? Name, string? Icon)> _registered = new(StringComparer.OrdinalIgnoreCase);

    // One Start's loop and what only it touches: the Windows side of a WindowsNoticeLoop run. Stop cancels it and the loop lets
    // go of its listener as it ends, so a loop still finishing a reading never shares its listener or reports a state after
    // Stop, even when Start follows at once.
    private sealed class Run(WindowsNoticeSource source) : IWindowsNoticeHost
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly WindowsNoticeRun Core = new();
        private UserNotificationListener? _listener;
        // The log subscription, taken with the listener and let go with it.
        public WindowsNoticeLog? Log;
        // Wakes this loop only: a loop still ending cannot take the wake meant for the next one.
        public readonly SemaphoreSlim Signal = new(0, 1);
        // The last failure, so that one repeating every step goes to notices.log once, and how many steps in a row failed.
        public string? Failure;
        public int Failures;

        public DateTimeOffset Now => DateTimeOffset.UtcNow;
        public DateTimeOffset LastInteraction => new(Interlocked.Read(ref s_lastInteraction), TimeSpan.Zero);
        public WindowsNoticeAccess Access() => AccessStatus(_listener) switch
        {
            UserNotificationListenerAccessStatus.Allowed => WindowsNoticeAccess.Allowed,
            UserNotificationListenerAccessStatus.Unspecified => WindowsNoticeAccess.NeedsAccess,
            _ => WindowsNoticeAccess.Denied
        };
        public void OpenListener() => _listener = UserNotificationListener.Current;
        public void CloseListener() => _listener = null;
        public WindowsNoticeNotificationRead ReadOne(uint id) => source.LookUp(this, id, wait: true);
        public IReadOnlySet<uint>? DatabaseCandidates(uint newest) => Store.Candidates(newest);
        public WindowsNoticeNotificationRead Peek(uint id) => source.LookUp(this, id, wait: false);

        public bool Probe(IEnumerable<uint> ids)
        {
            var numbers = ids.ToArray();
            return numbers.Length > 0 && Store.Candidates(numbers[0] - 1).Overlaps(numbers);
        }

        public Task<WindowsNoticeReadSnapshot> ReadAll(IReadOnlyDictionary<uint, WindowsNoticeVersion> known, bool baseline, CancellationToken token)
            => source.ReadSnapshotAsync(known, baseline, token);

        public bool LogEnabled() => WindowsNoticeLog.Enabled();
        public bool LogOpen => Log is not null;

        public bool OpenLog()
        {
            CloseLog();
            Log = WindowsNoticeLog.Start(entry => source.LogArrived(this, entry), () => source.LogBroke(this));
            return Log is not null;
        }

        public void CloseLog()
        {
            Log?.Dispose();
            Log = null;
        }

        public void Wake() => WindowsNoticeSource.Wake(this);
        public void Report(WindowsNoticeLoopState state) => source.SetState(state switch
        {
            WindowsNoticeLoopState.EventLog => NoticeSourceState.EventLog,
            WindowsNoticeLoopState.Polling => NoticeSourceState.Polling,
            WindowsNoticeLoopState.NeedsAccess => NoticeSourceState.NeedsAccess,
            _ => NoticeSourceState.Denied
        }, "", this);
        public void Publish(WindowsNoticeList.Changes changes) => source.Publish(changes);
        public void Synced(int covers) => source.Synced?.Invoke(covers);
        public void DatabaseHit() => source._database?.Found();
    }
    private Run? _run;
    private WindowsNoticeDatabase? _database;
    // The pointer on an island counts for every source (Interacted), hence static.
    private static long s_lastInteraction;
    // Keep timed-out workers bounded even if the underlying call hasn't returned yet.
    private readonly List<(Task Task, DateTimeOffset Started)> _reading = [];
    // The same for lookups of one notification, counted apart: a slow full reading must not hold them up.
    private readonly List<(Task Task, DateTimeOffset Started)> _lookups = [];

    public WindowsNoticeSource()
    {
        _gate = _loop.Gate;
        _reader = new WindowsToastReader(Store, Read, ReadFromWindows);
    }

    public NoticeSourceState State { get; private set; } = NoticeSourceState.Off;
    public string Detail { get; private set; } = "";
    public event Action<NoticeInput>? Received;
    // Arrived while the computer slept (core-M5): to be recorded in the recent notices without being shown as it arrives.
    public event Action<NoticeInput>? Missed;
    public event Action<string>? Removed;
    public event Action? StateChanged;
    // A full reading has been compared with the list and its notices handed over (Received and Removed come first). It
    // carries the number of the last Refresh the reading covers.
    public event Action<int>? Synced;

    public static UserNotificationListenerAccessStatus AccessStatus() => AccessStatus(null);

    private static UserNotificationListenerAccessStatus AccessStatus(UserNotificationListener? listener)
    {
        try { return (listener ?? UserNotificationListener.Current).GetAccessStatus(); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException) { return UserNotificationListenerAccessStatus.Denied; }
    }

    // Asks Windows for access; must run on the UI thread. Windows shows its prompt only the first time; later it answers
    // with the user's earlier choice, which the user changes in Settings > Privacy > Notifications.
    public static async Task<UserNotificationListenerAccessStatus> RequestAccessAsync()
    {
        try { return await UserNotificationListener.Current.RequestAccessAsync(); }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or InvalidOperationException) { return UserNotificationListenerAccessStatus.Denied; }
    }

    // How long taking a notification out of the notification center may take; the sender waits for the answer.
    private static readonly TimeSpan RemoveLimit = TimeSpan.FromSeconds(3);

    // Takes the notification a notice was read from ("windows:<AUMID>:<id>:<created ticks>", Read) out of Windows' notification
    // center (brim notify remove, with the user's leave). Only while the notification with that id is still the one read: the
    // same creation time and, where Windows names it, the same application, so that an id Windows gives again later never
    // removes another notification. True once it is gone, including when it was gone already; false when it is another one,
    // access is not allowed or Windows failed. Measured 2026-11-23 on Windows 11 26200: RemoveNotification works for BrimDeck
    // running without package identity.
    public async Task<bool> RemoveAsync(string instanceKey)
    {
        var parts = instanceKey.Split(':');
        if (parts.Length < 4 || parts[0] != "windows" || !uint.TryParse(parts[^2], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out uint id)
            || !long.TryParse(parts[^1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out long ticks)) return false;
        string appId = string.Join(':', parts[1..^2]);
        try
        {
            return await Task.Run(() =>
            {
                var listener = UserNotificationListener.Current;
                if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return false;
                var notification = _reader.One(id, delivered: true);
                if (!notification.Found) return true;
                if (notification.Input?.CreatedAt?.UtcTicks != ticks ||
                    !string.Equals(notification.AppUserModelId, appId, StringComparison.OrdinalIgnoreCase)) return false;
                if (listener.GetAccessStatus() != UserNotificationListenerAccessStatus.Allowed) return false;
                listener.RemoveNotification(id);
                return true;
            }).WaitAsync(RemoveLimit);
        }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException || WindowsNoticeSnapshot.Unreadable(ex)) { return false; }
    }

    public void Start()
    {
        if (_run is not null) return;
        var run = new Run(this);
        lock (_gate) { _run = run; _loop.Begin(run.Core, DateTimeOffset.UtcNow); }
        SystemEvents.PowerModeChanged += PowerModeChanged;
        _database ??= WindowsNoticeDatabase.Start(DatabaseChanged);
        _ = Task.Run(() => LoopAsync(run));
    }

    public void Stop()
    {
        if (_run is not { } run) return;
        SystemEvents.PowerModeChanged -= PowerModeChanged;
        _database?.Dispose(); _database = null;
        // Cancelled under the lock, so the loop's last state report either comes before Off or not at all.
        lock (_gate) { _run = null; _loop.End(run.Core); run.Stop.Cancel(); }
        lock (_apps) _apps.Clear();
        lock (_registered) _registered.Clear();
        SetState(NoticeSourceState.Off, "");
    }

    // Locked or paused: arriving notices are not shown, so the list is read rarely; it is read in full when that ends.
    public void SetQuiet(bool quiet)
    {
        if (_loop.SetQuiet(quiet, DateTimeOffset.UtcNow)) Wake();
    }

    // The pointer came onto an island (MainWindow): someone is at the screen, so the brisk reading starts over (C-L8).
    public static void Interacted() => Interlocked.Exchange(ref s_lastInteraction, DateTimeOffset.UtcNow.UtcTicks);

    // Reads the list again soon, for example after access was granted. Returns the request's number: a Synced with this number
    // or more comes from a reading that started after it.
    public int Refresh(bool baseline = false) => Refresh(baseline ? WindowsNoticeBaseline.Start : WindowsNoticeBaseline.None);

    private int Refresh(WindowsNoticeBaseline baseline)
    {
        int number = _loop.Refresh(baseline, DateTimeOffset.UtcNow);
        Wake();
        return number;
    }

    private void Wake()
    {
        Run? run;
        lock (_gate) run = _run;
        if (run is not null) Wake(run);
    }

    private static void Wake(Run run)
    {
        try { run.Signal.Release(); } catch (SemaphoreFullException) { }
    }

    private void PowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // Notices that arrived during sleep are handed over as missed instead of being shown at once.
        if (e.Mode == PowerModes.Resume) Refresh(WindowsNoticeBaseline.Resume);
    }

    // An entry in the push notification log, on the log's thread: its id is queued, and the first of a batch wakes the loop a
    // moment later, so the batch is taken at one turn (WindowsNoticeLoop.Arrive). A run already stopped is not woken.
    private void LogArrived(Run run, WindowsNoticeLogEvent entry)
    {
        if (!WindowsNoticeLoop.Arrive(run.Core, entry)) return;
        _ = Task.Delay(WindowsNoticeTriggers.Coalesce).ContinueWith(_ =>
        {
            if (_loop.Fired(run.Core)) Wake(run);
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    // Windows wrote its notification database: the loop looks up the ids after the newest at its next turn.
    private void DatabaseChanged()
    {
        Run? run;
        lock (_gate) run = _run;
        if (run is not null && WindowsNoticeLoop.DatabaseChanged(run.Core)) Wake(run);
    }

    // The log stopped delivering: the loop lets go of the subscription and takes it again (WindowsNoticeLoop.Step), reading in
    // full meanwhile.
    private void LogBroke(Run run)
    {
        if (_loop.LogBroke(run.Core)) Wake(run);
    }

    private async Task LoopAsync(Run run)
    {
        var token = run.Stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    // A full reading applied: the step that read it succeeded, so the wait after failures starts over.
                    if (_loop.Step(run.Core, run, token)) { run.Failure = null; run.Failures = 0; }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                // Any failure, a reading or lookup that timed out included, is reported and the next step starts over with a
                // new listener and a full reading, instead of the loop ending while the settings still say it receives (life-L5).
                catch (Exception ex)
                {
                    _loop.Failed(run.Core, run);
                    if (ex is not (COMException or InvalidOperationException or UnauthorizedAccessException or TimeoutException) && run.Failure != ex.Message)
                        NoticeCenter.Log(ex);
                    run.Failure = ex.Message; run.Failures++;
                    SetState(NoticeSourceState.Failed, ex.Message, run);
                }
                // A Refresh (access granted, waking, unlocking) still tries again at once.
                var wait = run.Failures > 0 ? WindowsNoticePace.Retry(run.Failures) : _loop.NextWait(run.Core, run);
                try { await run.Signal.WaitAsync(wait, token); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally { WindowsNoticeLoop.Detach(run.Core, run); run.Stop.Dispose(); }
    }

    // The notification a log entry named, looked up on a worker so that a lookup Windows does not answer (seen after waking)
    // is given up after LookupLimit and the loop starts over (life-L5). While one given up on is still out no other starts:
    // InvalidOperationException makes the loop fall back to a full reading for that entry instead. wait: a notification that is
    // not there yet is looked for a few more times (LookUpNow); the probe after a database write does not wait, it comes again.
    private WindowsNoticeNotificationRead LookUp(Run run, uint id, bool wait)
    {
        Task<WindowsNoticeNotificationRead> lookup;
        lock (_lookups)
        {
            var now = DateTimeOffset.UtcNow;
            _lookups.RemoveAll(r => r.Task.IsCompleted || now - r.Started >= WindowsNoticePace.ForgetAfter);
            if (!WindowsNoticePace.MayRead(_lookups.Select(r => r.Started), now)) throw new InvalidOperationException("An earlier notification lookup has not finished.");
            lookup = Task.Run(() => LookUpNow(id, wait, run.Stop.Token));
            _lookups.Add((lookup, now));
        }
        // A lookup given up on may still fail later; that is seen here rather than as an unobserved task exception.
        _ = lookup.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try
        {
            if (!lookup.Wait(LookupLimit, run.Stop.Token)) throw new TimeoutException("Windows did not return the notification in time.");
        }
        catch (AggregateException) { }
        return lookup.GetAwaiter().GetResult();
    }

    private WindowsNoticeNotificationRead LookUpNow(uint id, bool wait, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var result = _reader.One(id, delivered: wait);
            if (result.Found)
            {
                token.ThrowIfCancellationRequested();
                Store.RequireAccess();
                return result;
            }
            if (!wait || attempt >= MissedLooks) return WindowsNoticeNotificationRead.Missing;
            token.WaitHandle.WaitOne(MissedLookWait);
        }
    }

    private async Task<WindowsNoticeReadSnapshot> ReadSnapshotAsync(
        IReadOnlyDictionary<uint, WindowsNoticeVersion> known, bool baseline, CancellationToken token,
        Func<CancellationToken, Task<WindowsNoticeReadSnapshot>>? manual = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(ReadLimit);
        Task<WindowsNoticeReadSnapshot> read;
        lock (_reading)
        {
            var now = DateTimeOffset.UtcNow;
            _reading.RemoveAll(r => r.Task.IsCompleted || now - r.Started >= WindowsNoticePace.ForgetAfter);
            if (!WindowsNoticePace.MayRead(_reading.Select(r => r.Started), now)) throw new InvalidOperationException("An earlier reading has not finished.");
            var ct = limit.Token;
            read = Task.Run(() => _reader.SnapshotAsync(known, baseline, ct, manual), ct);
            _reading.Add((read, now));
        }
        _ = read.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        try { return await read.WaitAsync(limit.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("Windows did not return the notification list in time."); }
    }

    public async Task<IReadOnlyList<NoticeInput>?> ReadCenterAsync(CancellationToken token = default)
    {
        if (AccessStatus() != UserNotificationListenerAccessStatus.Allowed) return null;
        var snapshot = await ReadSnapshotAsync(new Dictionary<uint, WindowsNoticeVersion>(), false, token, ManualWindowsSyncAsync);
        if (AccessStatus() != UserNotificationListenerAccessStatus.Allowed) return null;
        return snapshot.Inputs.Values.OfType<NoticeInput>().ToList();
    }

    // Only "Sync Windows notifications" supplies this delegate. Never call the list API
    // on startup, from a timer or in response to a database change.
    private async Task<WindowsNoticeReadSnapshot> ManualWindowsSyncAsync(CancellationToken token)
    {
        var notifications = await UserNotificationListener.Current.GetNotificationsAsync(NotificationKinds.Toast).AsTask(token);
        Store.RequireAccess();
        return WindowsNoticeSnapshot.Build(notifications, n => n.Id,
            (n, id) => ConvertWindows(n, id, null).Input, new HashSet<uint>(), token);
    }

    private WindowsNoticeNotificationRead ReadFromWindows(uint id, WindowsToastStore.Toast? row)
    {
        var notification = UserNotificationListener.Current.GetNotification(id);
        return notification is null ? WindowsNoticeNotificationRead.Missing : ConvertWindows(notification, id, row);
    }

    private WindowsNoticeNotificationRead ConvertWindows(UserNotification notification, uint id, WindowsToastStore.Toast? row)
    {
        if (notification.Id != id) throw new InvalidOperationException("Windows returned a different notification.");
        var app = Safe(() => notification.AppInfo);
        var name = app is null ? null : Safe(() => app.AppUserModelId) ?? Safe(() => app.Id);
        var created = notification.CreationTime;
        // Never combine an earlier toast's data with a reused id.
        if (row is not null && (row.Created.UtcTicks != created.UtcTicks ||
            (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(row.AppId) && !string.Equals(name, row.AppId, StringComparison.OrdinalIgnoreCase))))
            row = null;
        string appId = string.IsNullOrEmpty(name) ? row?.AppId ?? "" : name;
        if (string.Equals(appId, OwnAppId, StringComparison.OrdinalIgnoreCase)) return new(true, appId, null);
        var visual = notification.Notification?.Visual;
        var binding = visual?.GetBinding(KnownNotificationBindings.ToastGeneric) ?? visual?.Bindings.FirstOrDefault();
        var texts = binding?.GetTextElements().Select(text => text.Text?.Trim() ?? "").Where(text => text.Length > 0).ToList() ?? [];
        var extras = row is null ? null : WindowsToastPicture.ParseToast(row);
        var toast = new WindowsToastStore.Toast(id, appId, created, row?.Version ?? 0, null);
        return new(true, appId, CreateInput(toast, new(texts, extras?.Picture, extras?.Launch), app));
    }

    private void Publish(WindowsNoticeList.Changes changes)
    {
        foreach (var input in changes.Arrived) Received?.Invoke(input);
        foreach (var input in changes.Missed) Missed?.Invoke(input);
        foreach (var key in changes.Removed) Removed?.Invoke(key);
    }

    internal NoticeInput? Read(WindowsToastStore.Toast notification, uint id)
    {
        try
        {
            string appId = notification.AppId;
            if (string.Equals(appId, OwnAppId, StringComparison.OrdinalIgnoreCase)) return null;
            if (WindowsToastPicture.ParseToast(notification) is not { } content) return null;
            return CreateInput(notification, content, null);
        }
        catch (Exception ex) when (WindowsNoticeSnapshot.Unreadable(ex)) { return null; }
    }

    private NoticeInput CreateInput(WindowsToastStore.Toast notification, WindowsToastPicture.Content content,
        Windows.ApplicationModel.AppInfo? app)
    {
        string appId = notification.AppId;
        bool known = appId.Length > 0;
        if (known)
        {
            if (app is null) lock (_apps) _apps.TryGetValue(appId, out app);
            app ??= Safe(() => Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(appId));
            if (app is not null) lock (_apps) { if (_apps.Count >= 128) _apps.Clear(); _apps[appId] = app; }
        }
        var registered = known ? Registered(appId) : (null, null);
        var who = WindowsNoticeApps.Identify(new(appId, app is null ? null : Safe(() => app.DisplayInfo.DisplayName), registered.Name, content.Texts), BrimDeck.Protocol.NoticeProtocol.MaxField);
        var at = notification.Created;
        return new NoticeInput
        {
            Origin = NoticeOrigin.Windows, AppKey = who.AppKey, AppName = who.AppName, AppId = appId,
            InstanceKey = $"windows:{appId}:{notification.Id}:{at.UtcTicks}",
            Title = BrimDeck.Protocol.NoticeProtocol.Clip(who.Title, BrimDeck.Protocol.NoticeProtocol.MaxTitle)!,
            Body = BrimDeck.Protocol.NoticeProtocol.Clip(who.Body, BrimDeck.Protocol.NoticeProtocol.MaxBody)!,
            IconRef = known ? registered.Icon ?? "aumid:" + appId : null, Picture = content.Picture,
            CreatedAt = at, Category = who.Category, Call = who.Call, Capabilities = known ? NoticeCapabilities.OpenApp : NoticeCapabilities.None,
            Launch = content.Launch, WindowsVersion = notification.Stamp
        };
    }

    // A desktop program that sends notifications without a Start menu shortcut registers its name and icon under
    // Software\Classes\AppUserModelId (as ToastNotificationManagerCompat does), for the current user or, as Windows' own
    // senders do (Windows.Defender.SecurityCenter: IconUri C:\Windows\system32\WindowsSecurityIcon.png), for the whole
    // computer; Windows' display information may have neither for it. The user's value comes first. A name Windows keeps as a
    // resource ("@C:\...dll,-12001") is not a name to show and is left out. Only an icon on a local drive is taken
    // (NoticeIntake.IconRef); NoticeIcons checks it again when reading.
    private (string? Name, string? Icon) Registered(string appId)
    {
        lock (_registered) if (_registered.TryGetValue(appId, out var known)) return known;
        (string? Name, string? Icon) found = (null, null);
        // The id becomes part of a registry path: one that could climb out of the key is not looked up.
        if (appId.Length <= 256 && !appId.Contains("..", StringComparison.Ordinal) && !appId.Contains('/') && !appId.Any(char.IsControl))
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var key = root.OpenSubKey(@"Software\Classes\AppUserModelId\" + appId);
                    if (key is null) continue;
                    if (found.Name is null && key.GetValue("DisplayName") is string name && !name.StartsWith('@')) found.Name = name;
                    found.Icon ??= NoticeIntake.IconRef(key.GetValue("IconUri") as string, NoticeOrigin.Windows, null);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException or ArgumentException) { }
            }
        }
        lock (_registered) { if (_registered.Count >= 256) _registered.Clear(); _registered[appId] = found; }
        return found;
    }

    private static T? Safe<T>(Func<T> read)
    {
        try { return read(); }
        // InvalidCastException: what Windows' projection throws when the object lacks the interface asked for, such as the package of
        // a desktop program's AppInfo.
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or NotImplementedException or InvalidCastException) { return default; }
    }

    // The application's logo as Windows provides it for its notifications, as PNG (or other image) bytes. Desktop applications
    // often give none; their icon then comes from the Apps folder, as the Start menu shows it (ShellAppIcon), and else from the
    // icon registered for the id (Registered), for a notice saved before that was looked for.
    public async Task<byte[]?> LogoAsync(string appId) => await NotificationLogoAsync(appId) ?? await ShellAppIcon.PngAsync(appId)
        ?? (Registered(appId).Icon is { } icon && icon.StartsWith("file:", StringComparison.Ordinal) ? await Task.Run(() => NoticeIcons.ReadLocal(icon[5..])) : null);

    private async Task<byte[]?> NotificationLogoAsync(string appId)
    {
        Windows.ApplicationModel.AppInfo? app;
        lock (_apps) _apps.TryGetValue(appId, out app);
        if (app is null) return null;
        try
        {
            if (app.DisplayInfo?.GetLogo(new Windows.Foundation.Size(128, 128)) is not { } logo) return null;
            using var stream = await logo.OpenReadAsync();
            if (stream is null) return null;
            if (stream.Size == 0 || stream.Size > 2_000_000) return null;
            var bytes = new byte[stream.Size];
            using var reader = new Windows.Storage.Streams.DataReader(stream);
            await reader.LoadAsync((uint)stream.Size);
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException or System.IO.IOException) { return null; }
    }

    // The notification whose toast is to be replayed when the application is opened (ToastActivation): its id in the notification
    // center, when the notice's key names one, and what a click on it did as the notice arrived (Notice.Launch).
    public readonly record struct Replay(uint? Id, ToastLaunch? Kept);

    private static readonly TimeSpan ActivationLimit = TimeSpan.FromSeconds(2.5);

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [System.Runtime.InteropServices.PreserveSig] int ActivateApplication([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string appUserModelId,
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string? arguments, int options, out uint processId);
        [System.Runtime.InteropServices.PreserveSig] int ActivateForFile(IntPtr appUserModelId, IntPtr itemArray, IntPtr verb, out uint processId);
        [System.Runtime.InteropServices.PreserveSig] int ActivateForProtocol(IntPtr appUserModelId, IntPtr itemArray, out uint processId);
    }

    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
    private class ApplicationActivationManager { }

    // What a click on the toast would do (ToastActivation decides): the toast's own link, or the packaged application started
    // with the toast's launch string. The toast as Windows holds it now comes first; one its sender already withdrew, or one from
    // before BrimDeck restarted, is replayed as it was read on arrival (Replay.Kept). False when nothing was replayed; the
    // application is then started as usual.
    private static async Task<bool> ReplayAsync(string appId, Replay replay, bool packaged)
    {
        try
        {
            string? xml = null;
            if (replay.Id is { } id)
            {
                try
                {
                    var row = await Task.Run(() => Store.One(id));
                    if (row is not null && string.Equals(appId, row.AppId, StringComparison.OrdinalIgnoreCase)) xml = row.Payload;
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException) { }
            }
            var plan = ToastActivation.Decide(true, ToastActivation.ParseToast(xml) ?? replay.Kept, appId, packaged);
            switch (plan.Kind)
            {
                case ToastActivationKind.Protocol when plan.Uri is { } uri:
                    int colon = uri.IndexOf(':');
                    var scheme = uri[..colon];
                    // A scheme nobody handles would only raise Windows' "choose an app" dialog.
                    if (!scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
                    {
                        using var handler = Registry.ClassesRoot.OpenSubKey(scheme);
                        if (handler?.GetValue("URL Protocol") is null) return false;
                    }
                    // With the rights a click in Windows' notification center gives it: a BrimDeck run as administrator has the
                    // desktop's shell open the link (ShellLaunch), so that what the link starts does not run as administrator too.
                    if (HelperRights.Elevated) return ShellLaunch.Start(uri, "", "");
                    using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true })) { }
                    return true;
                case ToastActivationKind.PackageLaunch when plan.Arguments is { } arguments:
                    // Windows' own activation call, with the arguments as one string, on a thread of its own: it can wait on the application.
                    var started = await Task.Run(() =>
                    {
                        var manager = (IApplicationActivationManager)new ApplicationActivationManager();
                        try { return manager.ActivateApplication(appId, arguments, 0, out _) >= 0; }
                        finally { Marshal.ReleaseComObject(manager); }
                    }).WaitAsync(ActivationLimit);
                    return started;
                default: return false;
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException or System.IO.IOException
            or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or TimeoutException or System.Security.SecurityException) { return false; }
    }

    // Starts or brings forward the application a notice came from. True when Windows accepted the request. In order: the toast's
    // own action when replay asks for it; an application that already has an ordinary window open is brought forward by that window
    // (NoticeAppWindows; with no replay this runs before the first await, so it still runs inside the click that asked); then the
    // launch below. No window, a tray-only app or a refusal leaves it to the next step.
    public async Task<bool> LaunchAsync(string appId, Replay? replay = null)
    {
        Windows.ApplicationModel.AppInfo? app;
        lock (_apps) _apps.TryGetValue(appId, out app);
        string? family = app is null ? null : Safe(() => app.PackageFamilyName);
        if (replay is { } toast && await ReplayAsync(appId, toast, !string.IsNullOrEmpty(family))) return true;
        if (FocusOpenWindow(appId)) return true;
        if (!string.IsNullOrEmpty(family))
        {
            try
            {
                var manager = new Windows.Management.Deployment.PackageManager();
                foreach (var package in manager.FindPackagesForUser("", family))
                    foreach (var entry in await package.GetAppListEntriesAsync())
                        if (string.Equals(entry.AppUserModelId, appId, StringComparison.OrdinalIgnoreCase)) return await entry.LaunchAsync();
            }
            catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { }
        }
        // Desktop applications register their id with a Start menu shortcut; the shell starts them by it. The id is passed as
        // one argument and must look like an application id, so it cannot carry switches or a path for the shell to open.
        if (!WindowsNoticeList.IsAppId(appId)) return false;
        try
        {
            // By its full path: a bare name is also looked for in BrimDeck's folder and the current directory.
            var explorer = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var start = new System.Diagnostics.ProcessStartInfo(explorer) { UseShellExecute = false };
            start.ArgumentList.Add("shell:AppsFolder\\" + appId);
            using var shell = System.Diagnostics.Process.Start(start);
            return shell is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }

    // A packaged app's windows are told by the folder it is installed in. The AppInfo a notification carries cannot give it: asking
    // it for its package throws InvalidCastException for every sender, packaged or not (Claude, Codex and QQ, 2026-11-26). The
    // AppInfo Windows gives for the id itself can (Claude: its WindowsApps folder). Only a packaged app's id ("family!entry") is
    // looked up; it also works for a notice kept from before BrimDeck started, whose AppInfo is not at hand.
    private static bool FocusOpenWindow(string appId)
    {
        try
        {
            string? folder = appId.Contains('!') ? Safe(() => Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(appId)?.Package?.InstalledLocation?.Path) : null;
            return NoticeAppWindows.TryFocus(NoticeAppWindows.Hint(appId, folder), new AppWindowSystem(), Environment.ProcessId);
        }
        catch (Exception ex) when (ex is COMException or System.ComponentModel.Win32Exception or InvalidOperationException or UnauthorizedAccessException or ArgumentException or System.IO.IOException) { return false; }
    }

    // A loop reports only while its run is current: after Stop the state stays Off.
    private void SetState(NoticeSourceState state, string detail, Run? run = null)
    {
        lock (_gate)
        {
            if (run is not null && _run != run) return;
            if (State == state && Detail == detail) return;
            State = state; Detail = detail;
        }
        StateChanged?.Invoke();
    }

    // The runs' semaphores are left alone: a late log entry may still touch one.
    public void Dispose() => Stop();
}
