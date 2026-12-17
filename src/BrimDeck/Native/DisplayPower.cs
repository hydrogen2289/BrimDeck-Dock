using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using BrimDeck.Core;
using Microsoft.Win32;

namespace BrimDeck.Native;

// Whether this session's display is off, and whether the session is locked (DisplayWatch). Windows sends the display's state as
// WM_POWERBROADCAST to a window that asked for it, here a hidden window of its own, and sends the current state at once when
// asked. GUID_SESSION_DISPLAY_STATUS is the display of this session, so a remote desktop session is not taken for off while the
// machine's own monitor sleeps. The lock comes as a session switch, and is asked of Windows at install, so a start in a locked
// session is known. Changed is raised on the UI thread when either changes.
internal static class DisplayPower
{
    private static readonly DisplayWatch Watch = new();
    private static Dispatcher? _dispatcher;
    private static HwndSource? _window;
    private static IntPtr _notification;
    private static DispatcherTimer? _recheck;

    // The display's power itself: off while the monitor sleeps, whatever the lock.
    public static bool Off => Watch.Off;
    // Nothing on the screen can be seen: the display off or the session locked. What runs only to be looked at, and the periodic
    // memory clean-ups, stop while it holds.
    public static bool Unseen => Watch.Unseen;
    public static bool Locked => Watch.Locked;
    public static event Action? Changed;

    public static void Install(Dispatcher dispatcher)
    {
        if (_dispatcher is not null) return;
        _dispatcher = dispatcher;
        SystemEvents.SessionSwitch += SessionSwitch;
        // Started at the lock screen: raised once those who listen have subscribed (they do right after Install).
        if (NoticeQuiet.SessionLocked() == true && Watch.Lock(true)) dispatcher.BeginInvoke(Raise);
        try
        {
            _window = new HwndSource(new HwndSourceParameters("BrimDeck display") { WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 | 0x08000000, Width = 0, Height = 0 });
            _window.AddHook(PowerMessage);
            Register();
        }
        catch (Exception ex) when (ex is Win32Exception or EntryPointNotFoundException) { _window?.Dispose(); _window = null; }
    }

    public static void Uninstall()
    {
        if (_dispatcher is null) return;
        SystemEvents.SessionSwitch -= SessionSwitch;
        _recheck?.Stop(); _recheck = null;
        Unregister();
        _window?.Dispose(); _window = null;
        _dispatcher = null; Changed = null;
    }

    // The pointer reached an island: whatever was last reported, the display is on. A lock still on record is asked about then
    // too, so a missed unlock does not leave the row at rest until the next Recheck; a pointer over the island alone does not
    // prove the session is unlocked.
    public static void InputSeen()
    {
        bool changed = Watch.Seen();
        if (Watch.Locked && NoticeQuiet.SessionLocked() == false) changed |= Watch.Lock(false);
        if (changed) Raise();
    }

    private static void Register()
    {
        if (_window is null) return;
        var setting = SessionDisplayStatus;
        _notification = RegisterPowerSettingNotification(_window.Handle, ref setting, 0);
    }
    private static void Unregister()
    {
        if (_notification == IntPtr.Zero) return;
        UnregisterPowerSettingNotification(_notification); _notification = IntPtr.Zero;
    }

    // A lock: the lock screen covers everything. Back at the session (an unlock, a sign-in, a console or remote connection), the
    // display is on; a connection may bring back a session still at its lock screen, which Windows is asked about.
    private static void SessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        var reason = e.Reason;
        _dispatcher?.BeginInvoke(() =>
        {
            bool changed;
            switch (reason)
            {
                case SessionSwitchReason.SessionLock: changed = Watch.Lock(true); break;
                case SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon: changed = Watch.Lock(false) | Watch.Seen(); break;
                case SessionSwitchReason.ConsoleConnect or SessionSwitchReason.RemoteConnect:
                    changed = Watch.Seen() | Watch.Lock(NoticeQuiet.SessionLocked() ?? Watch.Locked); break;
                default: return;
            }
            if (changed) Raise();
        });
    }

    private static IntPtr PowerMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int PowerBroadcast = 0x0218, PowerSettingChange = 0x8013;
        if (message != PowerBroadcast || wParam != PowerSettingChange || lParam == IntPtr.Zero) return IntPtr.Zero;
        // POWERBROADCAST_SETTING: the setting's GUID, the data's length, then the data.
        if (Marshal.PtrToStructure<Guid>(lParam) != SessionDisplayStatus) return IntPtr.Zero;
        if (Watch.Report(Marshal.ReadInt32(lParam, 16), Marshal.ReadInt32(lParam, 20))) Raise();
        return IntPtr.Zero;
    }

    private static void Raise()
    {
        // While it says off or locked, the state is asked again now and then, in case the report that the display came back or
        // the unlock was missed: registering again has Windows send the display's current state, and the lock is asked directly.
        if (Watch.Unseen)
        {
            if (_recheck is null)
            {
                _recheck = new DispatcherTimer(DispatcherPriority.Background) { Interval = DisplayWatch.Recheck };
                _recheck.Tick += (_, _) =>
                {
                    if (Watch.Off) { Unregister(); Register(); }
                    if (Watch.Locked && NoticeQuiet.SessionLocked() == false && Watch.Lock(false)) Raise();
                };
            }
            _recheck.Start();
        }
        else _recheck?.Stop();
        Changed?.Invoke();
    }

    private static readonly Guid SessionDisplayStatus = new("2B84C20E-AD23-4DDF-93DB-05FFBD7EFCA5");
    [DllImport("user32")] private static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, int flags);
    [DllImport("user32")] private static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}
