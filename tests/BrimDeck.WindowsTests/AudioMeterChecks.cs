using BrimDeck.Core;
using BrimDeck.Native;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

// What the audio level meter does with a player's session whose device has just gone: the session answers with an error, and
// nothing of it may leave the meter's thread, where it would end the process. The render devices are only listed; no application
// matches the target, so nothing is captured.
internal static class AudioMeterChecks
{
    private const int DeviceInvalidated = unchecked((int)0x88890004); // AUDCLNT_E_DEVICE_INVALIDATED
    public static void Run(Action<string, bool> check)
    {
        var gone = new GoneSession(); bool listed = false; int left = -1; Exception? escaped = null;
        // The meter reads the audio on an MTA thread.
        var thread = new Thread(() =>
        {
            listed = CanList();
            if (!listed) return;
            using var meter = new AudioLevelMeter();
            meter.Sessions.Add(new AudioSessionControl(gone));
            try { meter.Enumerate(new MediaAppOwner(null, "\u0001", "\u0001")); }
            catch (Exception ex) { escaped = ex; }
            left = meter.Sessions.Count;
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA); thread.Start();
        check("audio meter: listing the sessions ends", thread.Join(TimeSpan.FromSeconds(20)));
        // Only this machine having no audio service skips; the meter not reaching the session it holds is a failure.
        if (!listed) { Console.WriteLine("SKIP: audio meter: the render devices could not be listed here"); return; }
        check("audio meter: the session held is asked for its state", gone.Asked > 0);
        check("audio meter: a session whose device has gone does not throw out of the meter", escaped is null);
        check("audio meter: nothing of it is kept, so the meter looks again", left == 0);
    }
    // Whether the render devices and their sessions can be listed here, as the meter lists them.
    private static bool CanList()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            for (int d = 0; d < devices.Count; d++)
            {
                using var device = devices[d];
                var manager = device.AudioSessionManager; var sessions = manager.Sessions;
                for (int i = 0; i < sessions.Count; i++) sessions[i].Dispose();
                manager.Dispose();
            }
            return true;
        }
        catch { return false; }
    }

    private sealed class GoneSession : IAudioSessionControl
    {
        public int Asked;
        public int GetState(out AudioSessionState state) { Asked++; state = AudioSessionState.AudioSessionStateInactive; return DeviceInvalidated; }
        public int GetDisplayName(out string displayName) { displayName = ""; return 0; }
        public int SetDisplayName(string displayName, Guid eventContext) => 0;
        public int GetIconPath(out string iconPath) { iconPath = ""; return 0; }
        public int SetIconPath(string iconPath, Guid eventContext) => 0;
        public int GetGroupingParam(out Guid groupingId) { groupingId = default; return 0; }
        public int SetGroupingParam(Guid groupingId, Guid eventContext) => 0;
        public int RegisterAudioSessionNotification(IAudioSessionEvents client) => 0;
        public int UnregisterAudioSessionNotification(IAudioSessionEvents client) => 0;
    }
}
