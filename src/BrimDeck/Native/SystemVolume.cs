using NAudio.CoreAudioApi;

namespace BrimDeck.Native;

// The default playback device's master volume, held open while a drag adjusts it (MainWindow.MusicGestures.cs). Setting the level
// directly changes it in any amount, unlike the volume keys' fixed steps, and shows no system flyout.
internal sealed class SystemVolume : IVolumeLevel
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDevice _device;
    private SystemVolume(MMDeviceEnumerator enumerator, MMDevice device) { _enumerator = enumerator; _device = device; }

    // Null when there is no playback device or it cannot be read.
    public static SystemVolume? Open()
    {
        var enumerator = new MMDeviceEnumerator();
        try { var volume = new SystemVolume(enumerator, enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)); _ = volume.Level; return volume; }
        catch { enumerator.Dispose(); return null; }
    }

    public float Level => _device.AudioEndpointVolume.MasterVolumeLevelScalar;

    public bool Muted => _device.AudioEndpointVolume.Mute;

    // The device holds the level in its own steps, so the value read back is the one it took.
    public float? TrySetLevel(float level)
    {
        try
        {
            _device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(level, 0f, 1f);
            return _device.AudioEndpointVolume.MasterVolumeLevelScalar;
        }
        catch { return null; }
    }

    public bool? TrySetMuted(bool muted)
    {
        try { _device.AudioEndpointVolume.Mute = muted; return _device.AudioEndpointVolume.Mute; }
        catch { return null; }
    }

    public void Dispose() { try { _device.Dispose(); } catch { } _enumerator.Dispose(); }
}
