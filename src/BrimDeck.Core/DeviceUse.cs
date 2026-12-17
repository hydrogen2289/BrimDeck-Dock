namespace BrimDeck.Core;

// What counts as a device's use: a mouse's pointer input, a keyboard's keys, a game controller's buttons and sticks, sound
// played or recorded on a headset, or any of these (a device that has its receiver or link to itself).
public enum InputFrom { Any, Pointer, Keys, Pad, Sound }

// Which devices have been used, each told apart as the physical device its input comes from (a USB device, or a Bluetooth
// device by its address; DeviceUse in the app finds it). A wireless device due to be asked for its battery on a timer is asked
// only when it has itself been used since it was last asked: a request from its receiver can keep it from its sleep, and its
// battery does not change much while it lies unused. Typing on one keyboard does not keep an unused mouse awake, a mouse does
// not keep an unused game controller awake, and so on.
// A device is told apart only when it is listed as giving that kind of use and that kind is being heard; anything else (a device
// not found, a kind not heard) is asked as before, so a device in use is never left unread. Each reader keeps its own time of
// asking (a reader key), so two readers of one device do not mix. Times are Environment.TickCount64. Not thread-safe: the
// caller locks.
public sealed class DeviceUseBook
{
    public const long Never = -1;
    private static readonly InputFrom[] Kinds = [InputFrom.Pointer, InputFrom.Keys, InputFrom.Pad, InputFrom.Sound];

    private readonly Dictionary<(string Device, InputFrom From), long> _heardAt = [];
    private readonly Dictionary<InputFrom, HashSet<string>> _listed = [];
    private readonly HashSet<InputFrom> _hears = [];
    private readonly Dictionary<(string Device, InputFrom From, string Reader), long> _askedAt = [];

    // Whether a kind of use is being heard (its listener is in place).
    public void Hears(InputFrom from, bool hears) { if (hears) _hears.Add(from); else _hears.Remove(from); }
    public bool Heard(InputFrom from) => _hears.Contains(from);

    // The devices that can give a kind of use, as listed now.
    public void List(InputFrom from, IEnumerable<string> devices) => _listed[from] = new HashSet<string>(devices, StringComparer.OrdinalIgnoreCase);
    public bool Listed(string device, InputFrom from) => _listed.TryGetValue(from, out var devices) && devices.Contains(device);
    // Whether the device is listed for any kind of use.
    public bool Known(string device) => Kinds.Any(kind => Listed(device, kind));

    // A use of the device.
    public void Use(string device, InputFrom from, long at)
    {
        if (from == InputFrom.Any) return;
        if (!_heardAt.TryGetValue((device, from), out var last) || at > last) _heardAt[(device, from)] = at;
    }

    // Whether the device's use is told apart: it is listed for that kind and the kind is heard. A device taken as any use needs
    // every kind it is listed for heard, or its use may go unseen.
    public bool Tells(string device, InputFrom from)
    {
        if (from != InputFrom.Any) return Listed(device, from) && _hears.Contains(from);
        bool any = false;
        foreach (var kind in Kinds)
        {
            if (!Listed(device, kind)) continue;
            if (!_hears.Contains(kind)) return false;
            any = true;
        }
        return any;
    }

    // When the device was last used that way; Never if it has not been.
    public long LastUse(string device, InputFrom from)
    {
        if (from != InputFrom.Any) return _heardAt.TryGetValue((device, from), out var at) ? at : Never;
        long last = Never;
        foreach (var kind in Kinds) last = Math.Max(last, LastUse(device, kind));
        return last;
    }

    // Whether a device due on the reader's timer is to be asked now: one the reader never asked, one not told apart, or one used
    // since the reader last asked it. The asking is noted when it is.
    public bool Due(string device, InputFrom from, string reader, long now)
    {
        if (!_askedAt.TryGetValue((device, from, reader), out var asked) || !Tells(device, from) || LastUse(device, from) > asked)
        {
            _askedAt[(device, from, reader)] = now;
            return true;
        }
        return false;
    }

    // A device the reader asks now whatever its use (read at once: it came, the computer woke): its next use is waited for from
    // now.
    public void Asked(string device, InputFrom from, string reader, long now) => _askedAt[(device, from, reader)] = now;

    // Whether a kind of use is still wanted: a device listed for it is waited for by a reader and has not been used since. Once
    // every such device has been used, nothing more is learnt from that kind until one of them is asked again.
    public bool Wants(InputFrom kind)
    {
        foreach (var ((device, from, _), asked) in _askedAt)
            if ((from == kind || from == InputFrom.Any) && Listed(device, kind) && Tells(device, from) && LastUse(device, from) <= asked) return true;
        return false;
    }

    // Whether any device was used that way since the time given.
    public bool UsedSince(InputFrom kind, long since)
    {
        foreach (var ((_, from), at) in _heardAt)
            if (from == kind && at > since) return true;
        return false;
    }

    public void Clear() { _heardAt.Clear(); _listed.Clear(); _askedAt.Clear(); }
}

// #539: on some computers Windows counts a game controller's raw input as the user's input, so sampling the controllers (DeviceUse
// in the app) kept the idle timer from running and the screen from turning off. The time of the last input Windows knows of is
// looked at as the next sample starts: when it fell within the last sample, with no input since, three samples in a row, the
// sampling is what moved it, and the sampling stops. Input from the user between the samples starts the count again. Times are
// GetTickCount's (GetLastInputInfo), which wraps.
public sealed class PadSampleCheck
{
    public const int Strikes = 3;
    // Input Windows takes from a report just before the registration went.
    public const uint Margin = 250;
    private uint _start, _end;
    private bool _sampled;
    private int _strikes;
    public bool Stopped { get; private set; }

    // A sample taken from start to end.
    public void Sampled(uint start, uint end) { _start = start; _end = end; _sampled = true; }

    // As the next sample is due: the time of the last input (null: not read). True once the sampling is to stop.
    public bool Judge(uint? lastInput)
    {
        if (Stopped) return true;
        bool within = _sampled && lastInput is { } last && unchecked(last - _start) <= unchecked(_end - _start) + Margin;
        _sampled = false;
        _strikes = within ? _strikes + 1 : 0;
        return Stopped = _strikes >= Strikes;
    }
}

// The use that counts for a device of each kind (DeviceUseBook); null for a kind that gives none, which is asked as before.
public static class DeviceUses
{
    public static InputFrom? Of(DeviceKind kind) => kind switch
    {
        DeviceKind.Mouse => InputFrom.Pointer,
        DeviceKind.Keyboard => InputFrom.Keys,
        DeviceKind.Controller => InputFrom.Pad,
        DeviceKind.Headphones or DeviceKind.Earbuds => InputFrom.Sound,
        _ => null,
    };

    // The use that counts for one device among those sharing its receiver: any use when it is alone there, or every device there
    // gives the same kind; its own kind when the receiver carries devices of different kinds (a mouse and a keyboard on one
    // Logitech receiver), so typing does not count as the mouse's use. A keyboard alone on its receiver counts its touchpad.
    public static InputFrom? Among(DeviceKind kind, IEnumerable<DeviceKind> receiver)
    {
        if (Of(kind) is not { } own) return null;
        return receiver.Select(Of).Where(from => from is not null).Distinct().Count() > 1 ? own : InputFrom.Any;
    }

    // A game controller's state as heard: its buttons down and its axes. Used when its buttons change, or an axis moves by more
    // than an eighth of its range (a stick at rest drifts, and a controller sends its state even untouched).
    public static bool Moved(IReadOnlyCollection<int> buttonsBefore, IReadOnlyCollection<int> buttons, IReadOnlyDictionary<int, (long Value, int Bits)> before, IReadOnlyDictionary<int, (long Value, int Bits)> now)
    {
        if (buttonsBefore.Count != buttons.Count || !buttonsBefore.All(buttons.Contains)) return true;
        foreach (var (usage, (value, bits)) in now)
        {
            if (!before.TryGetValue(usage, out var was)) continue;
            // The hat switch: any change of direction.
            if (usage == 0x39) { if (value != was.Value) return true; continue; }
            long range = bits is > 0 and < 32 ? 1L << bits : 1L << 16;
            if (Math.Abs(value - was.Value) > range / 8) return true;
        }
        return false;
    }
}
