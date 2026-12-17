using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Native;

// Cloudy's socket serves the same commands as cloudy-dev. Protocol 4 gained heart and mode commands without a version
// bump, so check the actions advertised by each connection. Only an explicit user action sends a command: polling uses
// passive "state" requests to avoid keeping Cloudy in its automation quiet period. Transport and seeking use SMTC.
//
// Older builds need Windows accessibility. Reading the window's controls is costly (a tree walk and a frame while hidden), so it is
// done once per song, account or window change, and again every ControlsEvery only while the music page shows them
// (ControlsWanted). The state is read every second over one connection kept open.
internal sealed class CloudyMediaConnection(string? socketPath = null,
    Func<int, CloudyWindowControls.Window, bool, CloudyControls>? readControls = null) : IMediaPlayerConnection
{
    internal const int Protocol = 4;
    internal static readonly TimeSpan ControlsEvery = TimeSpan.FromSeconds(2);
    private static readonly Dictionary<string, MusicPlaybackMode> PlayModes = new()
    {
        ["order"] = MusicPlaybackMode.Order, ["loop"] = MusicPlaybackMode.List,
        ["one"] = MusicPlaybackMode.Track, ["shuffle"] = MusicPlaybackMode.Shuffle
    };
    private readonly Func<int, CloudyWindowControls.Window, bool, CloudyControls> _controls = readControls ?? CloudyWindowControls.Read;
    private readonly string _path = socketPath ?? Path.Combine(Path.GetTempPath(), "cloudy-automation.sock");
    private readonly SemaphoreSlim _access = new(1);
    private readonly object _lifetime = new();
    private CancellationTokenSource? _enabled;
    private volatile Reading? _reading;
    private volatile string? _error;
    private volatile int _runningPid;
    private volatile bool _controlsWanted, _controlsDue;
    // Used only while _access is held.
    private Wire? _wire;
    private DateTimeOffset _controlsAt;
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _wokenFor;
    private sealed record Reading(int Pid, State State, CloudyControls? Controls, DesktopMediaSnapshot Track);
    private sealed record Track(string Id, string Name, string? Artist, long DurationMs, bool Local);
    private sealed record State(Track? Track, bool SignedIn, long UserId, bool Playing,
        long PositionMs, long DurationMs, bool NowPlaying, CloudyWindowControls.Window[]? Windows,
        bool CanLike, bool Liked, string? PlayMode);
    private sealed record AppAction(string Name);
    private sealed record AppInfo(int Pid, AppAction[]? Actions);
    private sealed record Reply(int Protocol, AppInfo? App, State? State, string? Error);
    // A read that met a song change between the state and the controls read for it: the last reading stays.
    private readonly record struct Result(Reading? Reading, bool Settled);
    private sealed class UnsupportedException(int protocol) : Exception { public int Protocol { get; } = protocol; }
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public event Action? Changed;
    public DesktopMediaSnapshot? Snapshot => _reading?.Track;
    public int? ProcessId => _reading?.Pid;
    // A Cloudy process that runs while its socket cannot be used, so that its system session can still be told as Cloudy's.
    public int? RunningPid => _reading?.Pid ?? (_runningPid > 0 ? _runningPid : null);
    // Why full control cannot read Cloudy while Cloudy runs; null while it works, or while Cloudy is not running.
    public string? Error => _error;
    public Task StartAsync() => Task.CompletedTask;

    // Opening the music page refreshes the state immediately. On older builds it also enables periodic window reads.
    public bool ControlsWanted
    {
        get => _controlsWanted;
        set
        {
            if (_controlsWanted == value) return;
            _controlsWanted = value;
            if (value) { _controlsDue = true; Wake(); }
        }
    }

    // Reads Cloudy now instead of at the next poll: its system session reported another song (key) than the last reading.
    // A key is read for once, so a session whose song the socket never confirms does not keep the poll running.
    public void Wake(string key)
    {
        if (Volatile.Read(ref _wokenFor) == key) return;
        Volatile.Write(ref _wokenFor, key);
        Wake();
    }
    private void Wake() => Volatile.Read(ref _wake).TrySetResult();

    // Windows can publish several Cloudy sessions under the same app id (a test build beside the listener's own). The session
    // of the current song is Cloudy's; while the socket has not read a song change yet, the only Cloudy session is still
    // Cloudy's, so its route does not split into two entries until the next read. Several sessions without exactly one
    // match stay routes of their own.
    internal static T? ClaimSystemSession<T>(MediaTrack song, IReadOnlyCollection<T> candidates,
        Func<T, MediaTrack?> trackOf, HashSet<T> consumed) where T : class
    {
        T? match = null;
        foreach (var candidate in candidates)
        {
            if (trackOf(candidate) is not { } track || !MediaRouting.SameSong(song, track)) continue;
            if (match is not null) return null;
            match = candidate;
        }
        match ??= candidates.Count == 1 ? candidates.First() : null;
        if (match is not null) consumed.Add(match);
        return match;
    }

    // Playback events arrive before the next poll. Keep the position and its timestamp together so pausing freezes the
    // timeline where Cloudy actually paused. A session already on the next song (Changed: the socket is read again at once)
    // lends only the playback state and the transport, not its timeline, title or seeking: those are the next song's.
    internal static MediaTrack WithSystemPlayback(MediaTrack track, MediaTrack session, out bool songChanged)
    {
        songChanged = !string.IsNullOrWhiteSpace(session.Title) && !MediaRouting.SameSong(track, session);
        var state = session.State == MediaState.Unknown ? track.State : session.State;
        if (songChanged)
            return track with { State = state, CanToggle = session.CanToggle, CanPrevious = session.CanPrevious, CanNext = session.CanNext, CanSeek = false };
        var timeline = session.HasTimeline ? session : track;
        return track with
        {
            Album = session.Album, State = state,
            PositionKnown = timeline.PositionKnown, ReportedPosition = timeline.ReportedPosition, PositionAt = timeline.PositionAt,
            Start = timeline.Start, End = timeline.End, MinSeek = timeline.MinSeek, MaxSeek = timeline.MaxSeek, Rate = timeline.Rate,
            CanToggle = session.CanToggle, CanPrevious = session.CanPrevious, CanNext = session.CanNext, CanSeek = session.CanSeek
        };
    }

    public bool Enabled
    {
        get { lock (_lifetime) return _enabled != null; }
        set
        {
            lock (_lifetime)
            {
                if ((_enabled != null) == value) return;
                if (value)
                {
                    _enabled = new();
                    var token = _enabled.Token;
                    _ = Task.Run(() => PollAsync(token));
                }
                else
                {
                    _enabled!.Cancel();
                    _enabled = null;
                    _reading = null;
                    _error = null;
                    _runningPid = 0;
                }
            }
            Changed?.Invoke();
        }
    }

    private sealed class Wire : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private NetworkStream? _stream;
        private StreamReader? _reader;
        public int Pid { get; private set; }
        public bool CanSetLiked { get; private set; }
        public bool CanSetMode { get; private set; }
        public async Task ConnectAsync(string path, CancellationToken token)
        {
            await _socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token).ConfigureAwait(false);
            _stream = new NetworkStream(_socket);
            _reader = new StreamReader(_stream, Encoding.UTF8, false, 8192, true);
            var hello = await RequestAsync(new { action = "hello" }, token).ConfigureAwait(false);
            if (hello.Protocol != CloudyMediaConnection.Protocol) throw new UnsupportedException(hello.Protocol);
            Pid = hello.App is { Pid: > 0 } app ? app.Pid : throw new InvalidDataException();
            CanSetLiked = app.Actions?.Any(action => action?.Name == "set_liked") == true;
            CanSetMode = app.Actions?.Any(action => action?.Name == "set_play_mode") == true;
        }
        public async Task<Reply> RequestAsync(object request, CancellationToken token)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, Json) + "\n");
            await _stream!.WriteAsync(bytes, token).ConfigureAwait(false);
            string line = await _reader!.ReadLineAsync(token).ConfigureAwait(false) ?? throw new EndOfStreamException();
            return JsonSerializer.Deserialize<Reply>(line, Json) ?? throw new InvalidDataException();
        }
        public void Dispose() { _reader?.Dispose(); _stream?.Dispose(); _socket.Dispose(); }
    }

    // The open connection, made with a hello when there is none. Called with _access held.
    private async Task<Wire> ConnectAsync(CancellationToken token)
    {
        if (_wire is { } open) return open;
        var wire = new Wire();
        try { await wire.ConnectAsync(_path, token).ConfigureAwait(false); }
        catch { wire.Dispose(); throw; }
        return _wire = wire;
    }
    private void Disconnect() { _wire?.Dispose(); _wire = null; }

    private static async Task<State> StateAsync(Wire wire, CancellationToken token) =>
        (await wire.RequestAsync(new { action = "state" }, token).ConfigureAwait(false)).State ?? throw new InvalidDataException();

    // The same song, account, page and windows: the controls read for one apply to the other.
    private static bool SameView(State a, State b) =>
        a.Track == b.Track && a.UserId == b.UserId && a.SignedIn == b.SignedIn && a.NowPlaying == b.NowPlaying &&
        (a.Windows ?? []).SequenceEqual(b.Windows ?? []);

    // force: the controls are read now (a command, or a page that has just come to show them).
    private async Task<Result> ReadAsync(Wire wire, bool force, CancellationToken token, State? state = null)
    {
        state ??= await StateAsync(wire, token).ConfigureAwait(false);
        for (int attempt = 0; ; attempt++)
        {
            if (state.Track is not { } track || string.IsNullOrEmpty(track.Name) || string.IsNullOrEmpty(track.Id)) return new(null, true);
            if (wire.CanSetLiked && wire.CanSetMode) return new(Build(wire, state, null), true);
            var now = DateTimeOffset.UtcNow;
            if (!force && !_controlsDue && _reading is { Controls: not null } last && last.Pid == wire.Pid && SameView(last.State, state) &&
                !(_controlsWanted && now - _controlsAt >= ControlsEvery))
                return new(Build(wire, state, last.Controls), true);
            _controlsDue = false;
            var controls = ReadControls(wire, state);
            // The song can change while the controls are read, and the controls of a list on screen show other songs' hearts.
            // Bind the controls to the song and account on both sides of the read; a change in between is read again.
            var latest = await StateAsync(wire, token).ConfigureAwait(false);
            if (SameView(state, latest)) { _controlsAt = now; return new(Build(wire, latest, controls), true); }
            if (attempt == 2) return new(null, false);
            state = latest;
        }
    }

    private CloudyControls ReadControls(Wire wire, State state)
    {
        var controls = state.Windows?.FirstOrDefault(w => w.Name == "main") is { } main
            ? _controls(wire.Pid, main, state.NowPlaying) : new CloudyControls(null, null);
        if (!wire.CanSetLiked && controls.Heart == null && state.SignedIn && state.Windows?.FirstOrDefault(w => w.Name == "mini") is { } mini)
            controls = controls with { Heart = _controls(wire.Pid, mini, state.NowPlaying).Heart };
        return controls;
    }

    private static Reading Build(Wire wire, State state, CloudyControls? controls)
    {
        var track = state.Track!;
        var mode = controls?.PlaybackMode;
        if (wire.CanSetMode)
            mode = state.PlayMode != null && PlayModes.TryGetValue(state.PlayMode, out var reported) ? reported : null;
        // An explicit can_like=false must win even if the window still contains a heart for a previous track.
        bool matched = long.TryParse(track.Id, out long id) && id > 0;
        bool canLike = state.SignedIn && (wire.CanSetLiked
            ? state.CanLike && matched
            : controls?.Heart != null && (!track.Local || matched));
        bool liked = wire.CanSetLiked ? state.Liked : controls?.Liked == true;
        long duration = state.DurationMs > 0 ? state.DurationMs : track.DurationMs;
        var snapshot = new DesktopMediaSnapshot(track.Name, track.Artist ?? "", "",
            TimeSpan.FromMilliseconds(state.PositionMs), TimeSpan.FromMilliseconds(duration),
            state.Playing ? MediaState.Playing : MediaState.Paused,
            CanToggle: false, CanPrevious: false, CanNext: false, CanSeek: false,
            SongId: "cloudy:" + track.Id, CanShuffle: mode.HasValue, CanRepeat: mode.HasValue,
            Shuffle: mode == MusicPlaybackMode.Shuffle,
            Repeat: mode switch { MusicPlaybackMode.Track => MediaRepeat.Track, MusicPlaybackMode.List => MediaRepeat.List, _ => MediaRepeat.None },
            CanLike: canLike, Liked: canLike && liked,
            PositionAt: DateTimeOffset.UtcNow);
        return new(wire.Pid, state, controls, snapshot);
    }

    private void Publish(Reading? value, CancellationToken token)
    {
        bool changed;
        lock (_lifetime)
        {
            if (token.IsCancellationRequested) return;
            var old = _reading;
            // The position is reported with a new observation time on every read. A paused song that stays where it was, or a
            // playing one that moved on with the clock, is not a change: the panel counts the position on by itself.
            if (old != null && value != null && old.Pid == value.Pid && Unmoved(old.Track, value.Track))
                value = value with { Track = old.Track };
            changed = old?.Pid != value?.Pid || old?.Track != value?.Track;
            _reading = value;
        }
        if (changed) Changed?.Invoke();
    }
    private static bool Unmoved(DesktopMediaSnapshot old, DesktopMediaSnapshot now)
    {
        if (old with { Position = now.Position, PositionAt = now.PositionAt } != now) return false;
        var expected = old.Position!.Value + (old.State == MediaState.Playing ? now.PositionAt!.Value - old.PositionAt!.Value : TimeSpan.Zero);
        return (now.Position!.Value - expected).Duration() < TimeSpan.FromSeconds(1);
    }

    private void SetError(string? error)
    {
        if (_error == error) return;
        _error = error;
        Changed?.Invoke();
    }

    // Cloudy running without a usable socket: an old version without one, or one whose socket another program holds.
    private static int FindRunning()
    {
        var found = Process.GetProcessesByName("Cloudy");
        try { return found.Length > 0 ? found[0].Id : 0; }
        finally { foreach (var process in found) process.Dispose(); }
    }
    private static bool Running(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return !process.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }

    private async Task PollAsync(CancellationToken token)
    {
        int failures = 0;
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wake = Volatile.Read(ref _wake);
                bool unsupported = false;
                await _access.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    var wire = await ConnectAsync(timeout.Token).ConfigureAwait(false);
                    var result = await ReadAsync(wire, force: false, timeout.Token).ConfigureAwait(false);
                    if (result.Settled) Publish(result.Reading, token);
                    failures = 0; _runningPid = 0; SetError(null);
                }
                catch (UnsupportedException ex) when (!token.IsCancellationRequested)
                {
                    Disconnect(); Publish(null, token); unsupported = true;
                    SetError(ex.Protocol < Protocol
                        ? Loc.T("这个版本的 Cloudy 不支持完整控制，请将 Cloudy 更新到最新版本。", "This version of Cloudy does not support full control. Update Cloudy to the latest version.")
                        : Loc.T("这个版本的 Cloudy 比 BrimDeck 新，请将 BrimDeck 更新到最新版本。", "This version of Cloudy is newer than BrimDeck supports. Update BrimDeck to the latest version."));
                }
                catch (Exception ex) when (TransportFailure(ex) && !token.IsCancellationRequested)
                {
                    Disconnect();
                    // One failed read of a Cloudy that still runs keeps its song; Cloudy quitting clears it at once.
                    if (++failures >= 2 || _reading is not { } shown || !Running(shown.Pid)) Publish(null, token);
                    if (_reading == null)
                    {
                        _runningPid = FindRunning();
                        SetError(_runningPid > 0 ? Loc.T("无法连接 Cloudy。请将 Cloudy 更新到最新版本，再重新启动它。",
                            "Cloudy could not be connected. Update Cloudy to the latest version and start it again.") : null);
                    }
                }
                finally { _access.Release(); }
                var delay = unsupported ? 10_000 : _reading == null ? 3000 : 1000;
                await Task.WhenAny(Task.Delay(delay, token), wake.Task).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (wake.Task.IsCompleted)
                    Interlocked.CompareExchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously), wake);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            await _access.WaitAsync().ConfigureAwait(false);
            try { if (!Enabled) Disconnect(); }
            finally { _access.Release(); }
        }
    }

    private static bool TransportFailure(Exception ex) => ex is IOException or InvalidDataException or SocketException or JsonException
        or OperationCanceledException or ArgumentException or OverflowException or ObjectDisposedException;

    public Task<DesktopCommandResult> SeekAsync(TimeSpan position) => Task.FromResult(DesktopCommandResult.Unavailable);
    public Task<DesktopCommandResult> SetPlaybackModeAsync(MusicPlaybackMode mode) => SetControlAsync(mode: mode);
    public Task<DesktopCommandResult> SetLikedAsync(string songId, bool liked) =>
        SetControlAsync(songId: songId, liked: liked);
    public Task<DesktopCommandResult> CommandAsync(MediaCommand command, MediaState state) =>
        command == MediaCommand.Like && Snapshot is { CanLike: true, SongId: { } id } track
            ? SetLikedAsync(id, !track.Liked) : Task.FromResult(DesktopCommandResult.Unavailable);

    private async Task<DesktopCommandResult> SetViaSocketAsync(Wire wire, Reading current, MusicPlaybackMode? mode, bool liked, CancellationToken token)
    {
        object request;
        string? requestedMode = null;
        if (mode is { } target)
        {
            requestedMode = PlayModes.FirstOrDefault(pair => pair.Value == target).Key;
            if (requestedMode == null) return DesktopCommandResult.Unavailable;
            if (current.State.PlayMode == requestedMode) return DesktopCommandResult.Sent;
            request = new { action = "set_play_mode", args = new { mode = requestedMode } };
        }
        else
        {
            if (!current.Track.CanLike || !long.TryParse(current.State.Track?.Id, out long id) || id <= 0)
                return DesktopCommandResult.Unavailable;
            if (current.Track.Liked == liked) return DesktopCommandResult.Sent;
            request = new { action = "set_liked", id, enabled = liked };
        }

        // A rejection (e.g. a skip after the preflight read) carries an error and no state. Refresh without
        // clearing the current track or replaying the command through the window.
        var reply = await wire.RequestAsync(request, token).ConfigureAwait(false);
        bool rejected = !string.IsNullOrEmpty(reply.Error);
        if (rejected || reply.State == null)
        {
            Wake();
            return rejected ? DesktopCommandResult.Unavailable : DesktopCommandResult.Uncertain;
        }

        // The reply already contains the new state. Later polls pick up likes reverted by NetEase.
        var updated = await ReadAsync(wire, force: false, token, reply.State).ConfigureAwait(false);
        if (updated.Settled) Publish(updated.Reading, token);
        bool confirmed = requestedMode != null
            ? reply.State.PlayMode == requestedMode
            : reply.State.Track?.Id == current.State.Track?.Id && reply.State.UserId == current.State.UserId &&
                reply.State.CanLike && reply.State.Liked == liked;
        return confirmed ? DesktopCommandResult.Sent : DesktopCommandResult.Uncertain;
    }

    private async Task<DesktopCommandResult> SetControlAsync(MusicPlaybackMode? mode = null, string? songId = null, bool liked = false)
    {
        var expected = _reading;
        CancellationToken lifetime;
        lock (_lifetime)
        {
            if (_enabled == null || expected == null) return DesktopCommandResult.Unavailable;
            lifetime = _enabled.Token;
        }
        if (songId != null && songId != expected.Track.SongId) return DesktopCommandResult.Unavailable;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        bool entered = false;
        int attempts = 0;
        try
        {
            await _access.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            var wire = await ConnectAsync(token).ConfigureAwait(false);
            MusicPlaybackMode? lastModePressed = null;
            while (true)
            {
                var result = await ReadAsync(wire, force: true, token).ConfigureAwait(false);
                if (!result.Settled) { await Task.Delay(100, token).ConfigureAwait(false); continue; }
                var current = result.Reading;
                Publish(current, lifetime);
                if (current == null || current.Pid != expected.Pid || current.State.Track != expected.State.Track ||
                    current.State.UserId != expected.State.UserId) break;
                if (mode.HasValue ? wire.CanSetMode : wire.CanSetLiked)
                {
                    attempts++;
                    return await SetViaSocketAsync(wire, current, mode, liked, token).ConfigureAwait(false);
                }
                if (current.Controls == null) break;
                CloudyNode button;
                if (mode != null)
                {
                    if (current.Controls.PlaybackMode == mode) return DesktopCommandResult.Sent;
                    if (current.Controls.Mode == null) break;
                    // A hidden window may need another frame before its accessibility tree updates.
                    // Wait for that frame before deciding whether to cycle the mode again.
                    if (current.Controls.PlaybackMode == lastModePressed)
                    {
                        await Task.Delay(100, token).ConfigureAwait(false);
                        continue;
                    }
                    if (attempts >= 3) break;
                    lastModePressed = current.Controls.PlaybackMode;
                    button = current.Controls.Mode;
                }
                else
                {
                    if (!current.Track.CanLike || current.Controls.Heart == null) break;
                    if (current.Track.Liked == liked) return DesktopCommandResult.Sent;
                    if (attempts != 0)
                    {
                        await Task.Delay(100, token).ConfigureAwait(false);
                        continue;
                    }
                    button = current.Controls.Heart;
                }
                token.ThrowIfCancellationRequested();
                attempts++;
                button.Invoke();
            }
        }
        catch (Exception ex) when (TransportFailure(ex) || CloudyWindowControls.Lost(ex) || ex is UnsupportedException)
        {
            if (entered) Disconnect();
            if (attempts > 0) Wake();
        }
        finally { if (entered) _access.Release(); }
        return attempts > 0 ? DesktopCommandResult.Uncertain : DesktopCommandResult.Unavailable;
    }

    public void Dispose() => Enabled = false;
}
