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
            NumKeys.Uninstall();
            _window?.Dispose();
            _window = null;
            // Never leave the system taskbar hidden once the dock is off.
            SystemTaskbar.Apply(false);
            return;
        }
        SeedOnce(settings);
        // The window kind (layered over the desktop or an acrylic system-backdrop window) is fixed when a window is
        // created, so switching "icons only" starts the dock over.
        if (_window is not null && _window.IconOnly != settings.DockIconOnly) { _window.Dispose(); _window = null; }
        _window ??= new DockWindow(app, settings.DockIconOnly);
        _window.Apply(settings);
        _window.ShowDock();
        // Win+1…9 reach the dock's applications while it shows, and nothing else while it doesn't.
        NumKeys.Install(_window.OrderedApps);
        // Hide the Windows taskbar only while the dock is shown and the user asked for it; the first hide spawns the
        // watchdog that restores the taskbar if this process dies without a clean exit.
        bool wasHidden = SystemTaskbar.IsHidden;
        SystemTaskbar.Apply(settings.DockHideSystemTaskbar);
        if (SystemTaskbar.IsHidden && !wasHidden) SystemTaskbar.SpawnWatchdog();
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
        NumKeys.Uninstall();
        _window?.Dispose();
        _window = null;
        // Restoring here covers an app exit while the dock was hidden, so the taskbar is never left gone.
        SystemTaskbar.Restore();
    }
}
