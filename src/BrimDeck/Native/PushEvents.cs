using BrimDeck.Core;

namespace BrimDeck.Native;

// Keeps the collections of the receivers that send their battery unasked open (Pushes: Attack Shark, DELUX, Inphic ZHEN,
// Rapoo, AULA G9, the Steam Controller puck, JBL Quantum 910, PULSE 3D, Cloud Flight 2) and reads every report they send, as
// HaloBattery's jbl.py listens to its headset: some of them speak only when something changes, and a report sent while the
// collection is closed is lost. Each report is applied to the device's last state (Pushes.Apply), and a state that changed
// is handed on as the device's reading, which then stands until the device says otherwise: a device that goes quiet (a Rapoo
// mouse at rest) keeps it. Nothing is ever written. Handles of its own, on a thread of its own at below normal priority; the
// battery worker (HidBatteries) hands it the collections after each pass and takes the readings on its own thread.
internal sealed class PushEvents : IDisposable
{
    public sealed record Collection(HidInfo Info, Pushes.Kind Kind);

    private readonly Action<string, DeviceBattery> _received;
    private readonly HidEventLoop<Collection, Collection> _loop;
    // The listener's own: each collection's last state and the name its reports gave, kept while the collection is wanted
    // (a collection reopened after a failed read goes on from where it was).
    private readonly Dictionary<string, (BatteryRead? State, string? Name)> _states = new(StringComparer.OrdinalIgnoreCase);

    public PushEvents(Action<string, DeviceBattery> received)
    {
        _received = received;
        _loop = new("BrimDeck pushed batteries",
            (a, b) => a.Info.Path == b.Info.Path,
            OpenAll,
            HandleReport,
            () => _states.Clear());
    }

    // The collections to listen to, from the worker's latest pass; the same set again changes nothing.
    public void Watch(IReadOnlyList<Collection> collections) => _loop.Watch(collections);
    public void Stop() => _loop.Stop();
    public void Dispose() => _loop.Dispose();

    private void OpenAll(IReadOnlyList<Collection> reopen, List<(HidDevice Device, Collection Tag)> open)
    {
        foreach (var path in _states.Keys.Where(path => reopen.All(each => !string.Equals(each.Info.Path, path, StringComparison.OrdinalIgnoreCase))).ToList())
            _states.Remove(path);
        foreach (var each in reopen) try { open.Add((new HidDevice(each.Info), each)); } catch { }
    }

    private void HandleReport(Collection collection, byte[] data)
    {
        _states.TryGetValue(collection.Info.Path, out var last);
        if (Pushes.Apply(collection.Kind, last.State, data) is not { } state) return;
        string? name = Pushes.Names(collection.Kind) ? Pushes.Name(collection.Kind, data) : last.Name;
        if (state == last.State && name == last.Name) return;
        _states[collection.Info.Path] = (state, name);
        _received(collection.Info.Path, HidBatteries.Pushed(collection.Info, collection.Kind, state, name));
    }
}
