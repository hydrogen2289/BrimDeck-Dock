using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock's status readings, each the native side of a PixelPerch dock button: the battery, the speaker, the
// keyboard language and the network. Read on the dock's own refresh (every 750 ms) and cheap enough for that.
internal static class DockStatus
{
    internal readonly record struct BatteryState(bool Present, int Percent, bool Charging)
    {
        public static readonly BatteryState None = new(false, 0, false);
    }

    // GetSystemPowerStatus: BatteryFlag 128 means "no system battery" (a desktop), 255 "unknown".
    public static BatteryState ReadBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status)) return BatteryState.None;
            if ((status.BatteryFlag & 128) != 0 || status.BatteryFlag == 255 || status.BatteryLifePercent > 100) return BatteryState.None;
            return new BatteryState(true, status.BatteryLifePercent, (status.BatteryFlag & 8) != 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return BatteryState.None; }
    }

    internal readonly record struct SoundState(bool Present, float Level, bool Muted);

    // The default playback device's level and mute, as the speaker button shows them.
    public static SoundState ReadSound()
    {
        try
        {
            using var volume = SystemVolume.Open();
            return volume is null ? default : new SoundState(true, volume.Level, volume.Muted);
        }
        catch { return default; }
    }

    // One wheel notch over the speaker (or anywhere over the dock, with DockWheelVolume) turns the volume.
    public static SoundState TurnVolume(int wheelDelta)
    {
        try
        {
            using var volume = SystemVolume.Open();
            if (volume is null) return default;
            float next = DockStatusModel.VolumeAfterWheel(volume.Level, wheelDelta);
            float? set = volume.TrySetLevel(next);
            return new SoundState(true, set ?? volume.Level, volume.Muted);
        }
        catch { return default; }
    }

    // ---- Keyboard language ----

    private const int LocaleSiso639LangName2 = 0x67, LocaleSiso3166CtryName = 0x5A, LocaleSLocalizedDisplayName = 0x2;
    private const uint WmInputLangChangeRequest = 0x50;

    // The keyboard layouts installed for this user, in Windows' order.
    public static IReadOnlyList<(nint Hkl, string Name)> Layouts()
    {
        var list = new List<(nint, string)>();
        try
        {
            int count = GetKeyboardLayoutList(0, null);
            if (count <= 0) return list;
            var handles = new nint[count];
            count = GetKeyboardLayoutList(count, handles);
            for (int i = 0; i < count && i < handles.Length; i++)
                list.Add((handles[i], LayoutName(handles[i])));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return list;
    }

    // The layout of the window in front (the dock never takes the foreground, so that is the application the
    // person is typing in), 0 when unknown.
    public static nint CurrentLayout()
    {
        try
        {
            var front = GetForegroundWindow();
            uint thread = front == IntPtr.Zero ? 0 : GetWindowThreadProcessId(front, out _);
            return GetKeyboardLayout(thread);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    // The language (ISO 639-2, three letters) and region (ISO 3166, two letters) of a layout, as Windows knows it
    // through the layout's language id.
    public static (string Language, string Region)? LayoutLabel(nint hkl)
    {
        try
        {
            var locale = new StringBuilder(85);
            if (LCIDToLocaleName((uint)(hkl.ToInt64() & 0xFFFF), locale, locale.Capacity, 0) <= 1) return null;
            return DockStatusModel.LanguageLabel(LocaleInfo(locale.ToString(), LocaleSiso639LangName2), LocaleInfo(locale.ToString(), LocaleSiso3166CtryName));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    // The layout's name in the user's own words ("English (United States)", "中文(简体，中国)"), for the menu.
    public static string LayoutName(nint hkl)
    {
        try
        {
            var locale = new StringBuilder(85);
            if (LCIDToLocaleName((uint)(hkl.ToInt64() & 0xFFFF), locale, locale.Capacity, 0) > 1
                && LocaleInfo(locale.ToString(), LocaleSLocalizedDisplayName) is { Length: > 0 } name) return name;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        return "0x" + (hkl.ToInt64() & 0xFFFF).ToString("X4");
    }

    private static string LocaleInfo(string locale, int kind)
    {
        var buffer = new StringBuilder(128);
        return GetLocaleInfoEx(locale, kind, buffer, buffer.Capacity) > 0 ? buffer.ToString() : "";
    }

    // Switches the window in front to the layout, as Windows' own language bar does (WM_INPUTLANGCHANGEREQUEST);
    // typing then goes to it in the newly chosen language.
    public static bool SwitchLayout(nint hkl, nint targetWindow = default)
    {
        var target = targetWindow != IntPtr.Zero ? targetWindow : GetForegroundWindow();
        if (target == IntPtr.Zero || hkl == IntPtr.Zero) return false;
        return PostMessage(target, WmInputLangChangeRequest, IntPtr.Zero, hkl);
    }

    // ---- Network ----

    internal readonly record struct NetState(bool Online, bool Wifi)
    {
        public static readonly NetState Offline = new(false, false);
    }

    private static readonly NetworkInterfaceType[] WiredTypes =
    [
        NetworkInterfaceType.Ethernet, NetworkInterfaceType.Ethernet3Megabit, NetworkInterfaceType.FastEthernetFx,
        NetworkInterfaceType.FastEthernetT, NetworkInterfaceType.GigabitEthernet
    ];

    // The connection Windows would use: Wi-Fi when a wireless adapter is up, a wired link when one is, offline when
    // neither is. Loopback and tunnel adapters do not count.
    public static NetState ReadNet()
    {
        bool wired = false;
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211) return new NetState(true, true);
                if (Array.IndexOf(WiredTypes, adapter.NetworkInterfaceType) >= 0) wired = true;
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
        return new NetState(wired, false);
    }

    // The octets moved so far each way, summed over the adapters that are up, for the speed readout.
    public static (long Received, long Sent) NetOctets()
    {
        long received = 0, sent = 0;
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up) continue;
                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var stats = adapter.GetIPv4Statistics();
                received += stats.BytesReceived;
                sent += stats.BytesSent;
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }
        return (received, sent);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACPlugged, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
    [DllImport("user32.dll")] private static extern int GetKeyboardLayoutList(int count, [Out] nint[]? list);
    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int LCIDToLocaleName(uint lcid, StringBuilder name, int capacity, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern int GetLocaleInfoEx(string localeName, int kind, StringBuilder buffer, int capacity);
}