using BrimDeck.Core;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace BrimDeck.Native;

// A volume a music gesture adjusts (MainWindow.MusicGestures.cs): the system's (SystemVolume) or the current player's (PlayerVolume).
internal interface IVolumeLevel : IDisposable
{
    // 0 to 1, as the session holds it.
    float Level { get; }
    // Whether it is muted; the level itself is kept, so unmuting restores it.
    bool Muted { get; }
    // Writes answer with what the session holds afterwards: a level it clamped to its own steps, a mute it kept. Null when the
    // write failed, so the caller shows what was taken rather than what was asked for.
    float? TrySetLevel(float level);
    bool? TrySetMuted(bool muted);
}

// A volume used through another holder, which keeps it: letting this go leaves the holder's open. A gesture or the lever writes
// through the music page's watch this way rather than opening the player's sessions again (about 5 ms of CPU each time).
internal sealed class BorrowedVolume(IVolumeLevel held) : IVolumeLevel
{
    public float Level => held.Level;
    public bool Muted => held.Muted;
    public float? TrySetLevel(float level) => held.TrySetLevel(level);
    public bool? TrySetMuted(bool muted) => held.TrySetMuted(muted);
    public void Dispose() { }
}

// The current player's own volume, as the system's volume mixer shows it, on the playback device it is heard on: the sessions
// its processes have there, matched to the player as the level bars match it (AppIdentity.Plays). Windows keeps an application's
// level for each device apart and restores it when the application plays there again (measured 2026-12-12: a session left at
// 0.30 on the earphones and 0.80 on the speakers came back at those levels in a new process), so the player's sessions on the
// other devices are left as they are: turning the player down on the earphones does not change how loud it is on the speakers.
// The system volume is left alone. A player that has not opened an audio session yet, as one that has not played since it
// started, has none to adjust.
internal sealed class PlayerVolume : IVolumeLevel
{
    // A session of the player and the device it belongs to (MMDevice.ID).
    private sealed record Held(AudioSessionControl Session, string Device);

    private readonly MediaAppOwner _owner;
    private readonly bool _watch;
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly List<MMDevice> _devices = [];
    private readonly List<Held> _sessions = [];
    private string? _default;
    private SessionEvents? _events;
    private DeviceEvents? _deviceEvents;
    private int _stale;

    private PlayerVolume(MediaAppOwner owner, bool watch) { _owner = owner; _watch = watch; }

    // Raised on a session's own thread whenever one of them changes its volume or starts or stops playing: the listener marshals
    // it and reads the level again, as the device heard may be another one now.
    public event Action? Changed;
    // Raised once, on an audio thread, when the sessions held no longer cover the player: it opened a session this one does not
    // hold (its first one, for a watch that has none yet), or a playback device came, went or became the default. The listener
    // opens the player's sessions again. IsStale says whether it was raised before the listener came.
    public event Action? Stale;
    public bool IsStale => Volatile.Read(ref _stale) != 0;
    // Whether the player has a session to read and write. A watch opened before the player has one holds none: it only waits
    // for the first (Stale), so nothing looks for it again while the page renders.
    public bool HasSessions => _sessions.Count > 0;

    // Null when the sessions cannot be read, and, unless watched, when the player has none. watch: the sessions are listened to
    // for their volume and for the player's new sessions (Changed, Stale), as the speaker on the music page does; a write alone
    // needs neither.
    public static PlayerVolume? Open(MediaAppOwner owner, bool watch = false)
    {
        var volume = new PlayerVolume(owner, watch);
        try
        {
            if (watch)
            {
                // Listened to before the devices are read, so a device that changes while they are read is not missed.
                volume._deviceEvents = new DeviceEvents(volume.MarkStale);
                try { volume._enumerator.RegisterEndpointNotificationCallback(volume._deviceEvents); } catch { volume._deviceEvents = null; }
            }
            // A process has one session on each device it played to: it is matched once.
            Dictionary<uint, bool> mine = [];
            var endpoints = volume._enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int d = 0; d < endpoints.Count; d++)
            {
                var device = endpoints[d]; volume._devices.Add(device);
                string id = device.ID;
                // The manager registers for new sessions when it is made (NAudio's AudioSessionManager), and counting its sessions
                // starts the notices (IAudioSessionManager2::RegisterSessionNotification): handled from before the count, a session
                // the player opens while the devices are read is not missed either. Measured 2026-12-12: the notice comes on an
                // audio thread whether the manager was made on a pumping STA thread, as the window's, or on an MTA one.
                var manager = device.AudioSessionManager;
                if (watch) manager.OnSessionCreated += volume.SessionCreated;
                var listed = manager.Sessions;
                for (int i = 0; i < listed.Count; i++)
                {
                    var session = listed[i]; bool keep = false;
                    try
                    {
                        if (!session.IsSystemSoundsSession)
                        {
                            uint pid = session.GetProcessID;
                            if (!mine.TryGetValue(pid, out keep)) mine[pid] = keep = AppIdentity.Plays(owner, (int)pid);
                        }
                    }
                    catch { }
                    if (keep) volume._sessions.Add(new Held(session, id)); else session.Dispose();
                }
            }
            if (volume._sessions.Count > 0)
            {
                try { using var current = volume._enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia); volume._default = current.ID; } catch { }
                if (watch)
                {
                    // The sessions tell of every change to their volume themselves: the player's own slider and the music gesture's
                    // drag are told the same way as this program's writes.
                    volume._events = new SessionEvents(volume);
                    foreach (var held in volume._sessions) { try { held.Session.RegisterEventClient(volume._events); } catch { } }
                }
                _ = volume.Level;
                return volume;
            }
            if (watch) return volume;
        }
        catch { }
        volume.Dispose();
        return null;
    }

    private static bool Active(Held held) => held.Session.State == AudioSessionState.AudioSessionStateActive;

    // The device the player is heard on: the one a session of it is playing to. With none playing (paused, or between songs),
    // the default playback device when the player has a session there, as a player that follows the default plays there next;
    // otherwise the first device it has a session on, as a player kept to one device in the system's settings has.
    private string Target()
    {
        foreach (var held in _sessions) if (Active(held)) return held.Device;
        if (_default is not null) foreach (var held in _sessions) if (held.Device == _default) return _default;
        return _sessions[0].Device;
    }

    // The session the level is read from: the one playing on that device, or its first.
    private AudioSessionControl Shown()
    {
        string device = Target();
        Held? first = null;
        foreach (var held in _sessions)
        {
            if (held.Device != device) continue;
            if (Active(held)) return held.Session;
            first ??= held;
        }
        return first!.Session;
    }

    // The level of the session heard.
    public float Level => Shown().SimpleAudioVolume.Volume;

    // Whether the session heard is muted, as the system's volume mixer shows it: the level itself is kept, so unmuting
    // restores it.
    public bool Muted => Shown().SimpleAudioVolume.Mute;

    // Every session the player has on the device it is heard on is written, as one process may play through several (Soda
    // Music's main process and its audio process); only these, so the other devices keep the levels the mixer holds for them.
    // The one playing is written first, so a write that fails on another session there has still set the one heard, and the
    // level read back is its. The sessions are looked for inside the catch too: a device that has gone makes the lookup itself
    // throw, which is a failed write like any other, not an exception for the caller.
    public float? TrySetLevel(float level)
    {
        float taken = 0;
        bool written = false;
        try
        {
            var clamp = Math.Clamp(level, 0f, 1f);
            var shown = Shown();
            string device = Target();
            taken = Write(shown, clamp); written = true;
            foreach (var held in _sessions)
                if (held.Device == device && !ReferenceEquals(held.Session, shown)) Write(held.Session, clamp);
        }
        catch { }
        return written ? taken : null;

        static float Write(AudioSessionControl session, float level)
        {
            var volume = session.SimpleAudioVolume;
            volume.Volume = level;
            return volume.Volume;
        }
    }

    public bool? TrySetMuted(bool muted)
    {
        bool? taken = null;
        try
        {
            var shown = Shown();
            string device = Target();
            taken = Write(shown, muted);
            foreach (var held in _sessions)
                if (held.Device == device && !ReferenceEquals(held.Session, shown)) Write(held.Session, muted);
        }
        catch { }
        return taken;

        static bool Write(AudioSessionControl session, bool muted)
        {
            var volume = session.SimpleAudioVolume;
            volume.Mute = muted;
            return volume.Mute;
        }
    }

    // Whether any of the sessions is still there: one that ended is expired and no longer tells of its volume.
    public bool Alive
    {
        get
        {
            foreach (var held in _sessions) { try { if (held.Session.State != AudioSessionState.AudioSessionStateExpired) return true; } catch { } }
            return false;
        }
    }

    // A session made on one of the devices, by any application: only one of the player's makes these sessions stale.
    private void SessionCreated(object sender, IAudioSessionControl created)
    {
        if (IsStale) return;
        bool mine = false;
        try
        {
            var session = new AudioSessionControl(created);
            mine = !session.IsSystemSoundsSession && AppIdentity.Plays(_owner, (int)session.GetProcessID);
        }
        catch { }
        if (mine) MarkStale();
    }

    private void MarkStale()
    {
        if (Interlocked.Exchange(ref _stale, 1) == 0) Stale?.Invoke();
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _stale, 1);
        if (_deviceEvents is not null) { try { _enumerator.UnregisterEndpointNotificationCallback(_deviceEvents); } catch { } }
        if (_events is not null) foreach (var held in _sessions) { try { held.Session.UnRegisterEventClient(_events); } catch { } }
        foreach (var held in _sessions) { try { held.Session.Dispose(); } catch { } }
        _sessions.Clear();
        foreach (var device in _devices)
        {
            try
            {
                if (_watch) device.AudioSessionManager.OnSessionCreated -= SessionCreated;
                device.AudioSessionManager.Dispose(); device.Dispose();
            }
            catch { }
        }
        _devices.Clear();
        _enumerator.Dispose();
    }

    // The volume, and a session starting or stopping playing (the device heard may be another one then); every other session
    // notice is dropped.
    private sealed class SessionEvents(PlayerVolume owner) : IAudioSessionEventsHandler
    {
        public void OnVolumeChanged(float volume, bool isMuted) => owner.Changed?.Invoke();
        public void OnStateChanged(AudioSessionState state) => owner.Changed?.Invoke();
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newChannelVolume, uint changedChannel) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) { }
    }

    // A playback device that came, went, changed its state or became the default: the devices listened to for new sessions,
    // and the device a paused player is taken to be heard on, are those of before. A property change is not one of these.
    private sealed class DeviceEvents(Action changed) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState) => changed();
        public void OnDeviceAdded(string pwstrDeviceId) => changed();
        public void OnDeviceRemoved(string deviceId) => changed();
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId) { if (flow == DataFlow.Render) changed(); }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }
    }
}
