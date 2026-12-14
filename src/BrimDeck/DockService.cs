using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The dock's owner, as ShelfService owns the clipboard: App creates it once and calls Apply on every settings
// change, and it shows, updates or puts away the one dock window to match. Disabled (the default) there is no
// window, no timer and no window enumeration, so an existing user pays nothing for the feature.
internal sealed class DockService(App app) : IDisposable
{
    private DockWindow? _window;
    private bool _disposed;

    public void Apply(DeckSettings settings)
    {
        if (_disposed) return;
        if (!settings.DockEnabled)
        {
            _window?.Dispose();
            _window = null;
            return;
        }
        SeedOnce(settings);
        _window ??= new DockWindow(app);
        _window.Apply(settings);
        _window.ShowDock();
    }

    // The first enable seeds the pins from the taskbar's pinned shortcuts (DockWindows.SeedPins). It writes into
    // the live settings and queues a save instead of going through App.UpdateSettings: Apply is called from inside
    // UpdateSettings, and re-entering it would apply the whole pipeline again for a change this small. The seeded
    // list is already normalized, and DockPinsSeeded keeps a later empty list empty.
    private void SeedOnce(DeckSettings settings)
    {
        if (settings.DockPinsSeeded) return;
        settings.DockPinsSeeded = true;
        if (settings.DockPinnedApps.Count == 0) settings.DockPinnedApps = DockWindows.SeedPins();
        app.QueueSave();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window?.Dispose();
        _window = null;
    }
}
