using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

namespace BrimDeck.Native;

// Off: not switched on. NoWeChat: WeChat is not running or not signed in. Refused: its accessibility could not be turned on
// (Gate says why). InTray: its window is closed to the tray, where it has no controls to read. NoList: its window shows
// another page than the chats. Reading: the chat list is read.
internal enum WeChatState { Off, NoWeChat, Refused, InTray, NoList, Reading }

// The source of WeChat's messages with their words (the "读取消息内容" choice of WeChat's row on the "应用" settings page): it
// turns WeChat's accessibility on (WeChatGate), reads the chat list every Pace on a worker thread (WeChatReader) and hands the
// new messages (WeChatWatch) to the notices on the UI thread. While it reads, a flash of WeChat's taskbar button only makes it
// read at once; the plain "有新消息" of the flash is shown when the reading finds nothing to say (the list is scrolled away from
// the chat, say). While it cannot read, the flash shows as it does without this source. Stop puts WeChat back as it was.
//
// Several WeChats may run at once, each signed in to its own account. Each main window is read on its own (Account), with its
// own accessibility, its own memory of the list and its process in its notices' keys (WeChatRows.Key), so a chat is opened and
// answered in the WeChat it came from. State and Gate say the best any of them reached.
internal sealed class WeChatSource : IDisposable
{
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(2), SlowPace = TimeSpan.FromSeconds(6), GateRetry = TimeSpan.FromSeconds(30);
    // While every WeChat found is still there, the windows are looked for again this often, so a WeChat started meanwhile is read.
    private static readonly TimeSpan Rescan = TimeSpan.FromSeconds(10);
    // A flash and the list's change belong together when they are this close; the list is read again this long after a flash.
    private static readonly TimeSpan FlashSpan = TimeSpan.FromSeconds(3);
    private static readonly int[] FlashReads = [0, 400, 1200];
    private readonly Dispatcher _dispatcher;
    private readonly string _folder;
    private readonly Action<NoticeInput> _received;
    private readonly Action<string> _read;
    private readonly Action _changed;
    private readonly SemaphoreSlim _busy = new(1, 1);
    // Held by whatever talks to WeChat on a worker thread, so that Dispose can wait for it without needing the UI thread.
    private readonly object _work = new();
    // By process; used under _work only.
    private readonly Dictionary<int, Account> _accounts = [];
    private DateTime _scannedAt;
    // Used on the UI thread only, as Flashed and what a reading hands over are.
    private readonly WeChatPlainNotices _plain = new();
    private readonly CancellationTokenSource _stop = new();
    private DateTime _toldAt;
    // When each WeChat's taskbar button last flashed, by process (0: a window of no WeChat read then). Only the WeChat that
    // flashed takes a change of its open chat for a message: another may have sent a message itself at that moment.
    private readonly Dictionary<int, DateTime> _flashes = [];
    // What the last reading found, for the UI thread: every main window, and the processes whose list was read.
    private IReadOnlyList<WeChatReader.Window> _windows = [];
    private IReadOnlySet<int> _reading = new HashSet<int>();
    private bool _disposed;

    private sealed class Account(int pid)
    {
        public readonly int Pid = pid;
        public WeChatReader.Window Window;
        public readonly WeChatReader Reader = new();
        public readonly WeChatWatch Watch = new(Loc.T("微信", "WeChat"), pid);
        public WeChatGateResult Gate = WeChatGateResult.Open;
        public DateTime GateTried;
    }

    public WeChatState State { get; private set; } = WeChatState.NoWeChat;
    public WeChatGateResult Gate { get; private set; } = WeChatGateResult.Open;

    public WeChatSource(Dispatcher dispatcher, string folder, Action<NoticeInput> received, Action<string> read, Action changed)
    {
        _dispatcher = dispatcher; _folder = folder; _received = received; _read = read; _changed = changed;
        _ = LoopAsync();
    }

    private async Task LoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await ReadAsync();
                await Task.Delay(State is WeChatState.Reading or WeChatState.NoList ? Pace : SlowPace, _stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    // WeChat's taskbar button flashed. True when the reading takes it from here; false while nothing can be read, and the
    // caller shows the plain notice at once. Either way a message the reading finds later takes the plain notice's place.
    // pid: the process of the window that flashed.
    public bool Flashed(NoticeInput plain, int pid)
    {
        if (_disposed) return false;
        if (State != WeChatState.Reading) { _plain.Told(plain.InstanceKey); return false; }
        var at = DateTime.UtcNow;
        _flashes[_windows.Any(window => window.Pid == pid) ? pid : 0] = at;
        _ = AfterFlashAsync(plain, at);
        return true;
    }

    private async Task AfterFlashAsync(NoticeInput plain, DateTime at)
    {
        try
        {
            int waited = 0;
            foreach (int due in FlashReads)
            {
                await Task.Delay(due - waited, _stop.Token); waited = due;
                await ReadAsync();
                if (_toldAt >= at - FlashSpan) return;
            }
            // Nothing in the list told of a message (or the user is in WeChat by now, which the flash filter checks itself).
            if (!_disposed && !InWeChat()) { _plain.Told(plain.InstanceKey); _received(plain); }
        }
        catch (OperationCanceledException) { }
    }

    private bool InWeChat() => _windows.Any(window => WeChatReader.InFront(window.Pid));

    // Whether the list of the WeChat a notice came from is read now, so that its chat can be answered. A notice from before
    // several WeChats were read (account 0) goes to the only WeChat read.
    public bool Reads(int account) => account > 0 ? _reading.Contains(account) : _reading.Count == 1;

    // One reading, off the UI thread; what it found is handed over on the UI thread before this returns.
    private async Task ReadAsync()
    {
        await _busy.WaitAsync(_stop.Token);
        try
        {
            var now = DateTime.UtcNow;
            foreach (int old in _flashes.Where(flash => now - flash.Value > FlashSpan || flash.Value > now).Select(flash => flash.Key).ToList()) _flashes.Remove(old);
            var flashed = _flashes.Keys.ToHashSet();
            var (state, gate, change, inWeChat, windows, reading) = await Task.Run(() => Step(flashed), _stop.Token);
            if (_disposed) return;
            bool moved = state != State || gate != Gate;
            State = state; Gate = gate; _windows = windows; _reading = reading;
            if (inWeChat) _plain.Seen();
            if (change is not null)
            {
                if (change.Incoming.Count > 0) _toldAt = DateTime.UtcNow;
                foreach (var input in change.Incoming) _received(_plain.TakePlace(input));
                foreach (string key in change.Read) _read(key);
            }
            if (moved) _changed();
        }
        finally { _busy.Release(); }
    }

    // inWeChat: the user is in a WeChat's window, where the messages told only as "有新消息" are seen.
    // flashed: the processes whose taskbar button flashed a moment ago; 0 for a flash of a window of no WeChat read then.
    private (WeChatState, WeChatGateResult, WeChatChange?, bool InWeChat, IReadOnlyList<WeChatReader.Window>, IReadOnlySet<int>) Step(IReadOnlySet<int> flashed)
    {
        lock (_work)
        {
            if (_stop.IsCancellationRequested) return (State, Gate, null, false, _windows, _reading);
            var windows = Windows(flashed.Count > 0);
            if (windows.Count == 0) return (WeChatState.NoWeChat, WeChatGateResult.Open, null, false, windows, new HashSet<int>());
            var state = WeChatState.NoWeChat;
            var gate = WeChatGateResult.Open;
            List<NoticeInput> incoming = [];
            List<string> read = [];
            var reading = new HashSet<int>();
            bool inWeChat = false;
            foreach (var account in windows.Select(window => _accounts[window.Pid]))
            {
                bool inFront = WeChatReader.InFront(account.Pid);
                inWeChat |= inFront;
                WeChatState own;
                WeChatChange? change;
                // A flash of a window of no WeChat known when it came is taken for any of them, as with a single WeChat.
                bool ownFlash = flashed.Contains(account.Pid) || flashed.Contains(0);
                try { (own, change) = Read(account, ownFlash, inFront); }
                // This WeChat or its window went away in the middle of a reading; the others are read all the same.
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException or TimeoutException)
                { own = WeChatState.NoWeChat; change = null; }
                if (own == WeChatState.Reading) reading.Add(account.Pid);
                if (own > state) { state = own; gate = own == WeChatState.Refused ? account.Gate : WeChatGateResult.Open; }
                if (change is null) continue;
                incoming.AddRange(change.Incoming); read.AddRange(change.Read);
            }
            return (state, gate, new WeChatChange(incoming, read), inWeChat, windows, reading);
        }
    }

    // The main windows to read: those found before, while each still is what it was, and all of them again now and then, after
    // a flash, and when one of them went away or is hidden (a visible window of its process may have taken its place). A
    // WeChat no longer found is forgotten with what was read of it.
    private IReadOnlyList<WeChatReader.Window> Windows(bool flashed)
    {
        var now = DateTime.UtcNow;
        var windows = new List<WeChatReader.Window>();
        bool scan = _accounts.Count == 0 || flashed || now - _scannedAt >= Rescan || now < _scannedAt;
        if (!scan)
            foreach (var account in _accounts.Values)
            {
                if (account.Window.Visible && WeChatReader.Validate(account.Window) is { } valid) windows.Add(valid);
                else { scan = true; break; }
            }
        if (scan) { windows = [.. WeChatReader.FindMains()]; _scannedAt = now; }
        foreach (int gone in _accounts.Keys.Where(pid => windows.All(window => window.Pid != pid)).ToList()) _accounts.Remove(gone);
        foreach (var window in windows)
        {
            if (!_accounts.TryGetValue(window.Pid, out var account)) _accounts[window.Pid] = account = new Account(window.Pid);
            account.Window = window;
        }
        return windows;
    }

    private (WeChatState, WeChatChange?) Read(Account account, bool flashed, bool inWeChat)
    {
        var main = account.Window;
        bool treeChecked = false;
        if (!account.Reader.HasCachedList(main.Handle))
        {
            treeChecked = true;
            if (!WeChatReader.TreeOpen(main.Handle) && OpenGate(account) is { } refused) return (refused, null);
        }
        if (account.Reader.Rows(main.Handle) is not { Count: > 0 } rows)
        {
            if (!treeChecked && !WeChatReader.TreeOpen(main.Handle))
            {
                if (OpenGate(account) is { } refused) return (refused, null);
                if (account.Reader.Rows(main.Handle) is { Count: > 0 } retryRows)
                    return (WeChatState.Reading, account.Watch.Observe(retryRows, flashed, inWeChat, DateTime.Now));
            }
            return (main.Visible ? WeChatState.NoList : WeChatState.InTray, null);
        }
        return (WeChatState.Reading, account.Watch.Observe(rows, flashed, inWeChat, DateTime.Now));
    }

    // Turns this WeChat's accessibility on; null once it is on, else Refused. A WeChat that refused is asked again only after a
    // while (one restarted is another process, and another Account).
    private WeChatState? OpenGate(Account account)
    {
        if (account.Gate != WeChatGateResult.Open && DateTime.UtcNow - account.GateTried < GateRetry) return WeChatState.Refused;
        account.GateTried = DateTime.UtcNow;
        var main = account.Window;
        account.Gate = WeChatGate.Open(account.Pid, () => WeChatReader.TreeOpen(main.Handle), _folder);
        return account.Gate == WeChatGateResult.Open ? null : WeChatState.Refused;
    }

    // Opens a chat in the window of the WeChat a notice came from (the caller brings the window forward first).
    public Task<bool> OpenAsync(int account, string chat)
        => OnWindowAsync(account, (reader, window) => reader.Open(window, chat) is null, false, true);

    // Sends the words to a chat in the WeChat a notice came from. raised: the caller has just asked WeChat to bring its window forward.
    public Task<WeChatSend> SendAsync(int account, string chat, string text, bool raised = false)
        => OnWindowAsync(account, (reader, window) => reader.Send(window, chat, text), WeChatSend.NoWeChat, raised);

    // Does something with the main window of one WeChat on a worker thread: the one of process `account`, or for a notice from
    // before several WeChats were read (account 0), the only one. After the window was asked to come forward it may take a
    // moment to be shown with its chat list again, and is waited for.
    private async Task<T> OnWindowAsync<T>(int account, Func<WeChatReader, nint, T> act, T none, bool raised)
    {
        if (_disposed) return none;
        await _busy.WaitAsync(_stop.Token);
        try
        {
            return await Task.Run(() =>
            {
                for (int attempt = 0; ; attempt++)
                {
                    lock (_work)
                    {
                        if (_stop.IsCancellationRequested) return none;
                        var mains = WeChatReader.FindMains();
                        var main = account > 0 ? mains.FirstOrDefault(window => window.Pid == account) : mains.Count == 1 ? mains[0] : default;
                        if (main.Handle != 0 && WeChatReader.TreeOpen(main.Handle))
                        {
                            var reader = _accounts.TryGetValue(main.Pid, out var known) ? known.Reader : new WeChatReader();
                            if (!raised || WeChatReader.Shown(main.Handle) && reader.Rows(main.Handle) is { Count: > 0 }) return act(reader, main.Handle);
                        }
                    }
                    if (!raised || attempt == 7) return none;
                    Thread.Sleep(250);
                }
            }, _stop.Token);
        }
        catch (OperationCanceledException) { return none; }
        finally { _busy.Release(); }
    }

    // Stops reading and writes each WeChat's byte back. A reading under way is given a moment to end first; one that starts
    // afterwards sees the cancellation and does nothing, so the byte is not written again.
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        bool free = Monitor.TryEnter(_work, TimeSpan.FromSeconds(4));
        try { WeChatGate.Restore(_folder); }
        finally { if (free) Monitor.Exit(_work); }
        State = WeChatState.Off;
    }
}
