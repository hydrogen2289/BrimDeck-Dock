namespace BrimDeck.Core;

// Whether the session's display is off, and whether the session is locked: either way nothing the panel draws can be seen (many
// power plans turn the screen off after a few minutes and never lock; a locked session has its lock screen over the panel). The
// app pauses what runs only to be looked at (the scrolling title, the equalizer and the audio levels behind it, the carousels,
// the system readings) and its periodic memory clean-ups while Unseen, until the user is back.
// Windows reports the display as GUID_SESSION_DISPLAY_STATUS and the lock as a session switch (Native.DisplayPower); a report can
// be missed, so the display also comes back on by itself whenever the user is plainly there (the pointer on the island, an unlock
// or a sign-in), and both are asked again every Recheck while Unseen.
public sealed class DisplayWatch
{
    public static readonly TimeSpan Recheck = TimeSpan.FromSeconds(60);
    public bool Off { get; private set; }
    public bool Locked { get; private set; }
    public bool Unseen => Off || Locked;

    // The session's lock screen came up (true) or went (false). Returns whether Locked changed.
    public bool Lock(bool locked)
    {
        if (locked == Locked) return false;
        Locked = locked; return true;
    }

    // A report's data: 0 off, 1 on, 2 dimmed (still seen). Data shorter than a DWORD is not a report. Returns whether Off changed.
    public bool Report(int length, int value) => length >= 4 && Set(value == 0);

    // The user is there: whatever was last reported, the display is on. Returns whether Off changed.
    public bool Seen() => Set(false);

    private bool Set(bool off)
    {
        if (off == Off) return false;
        Off = off; return true;
    }
}
