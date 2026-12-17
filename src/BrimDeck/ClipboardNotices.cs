using BrimDeck.Core;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// A copy recorded by ShelfService, shown once on the island as a level-1 notice and not kept in the notice history.
// Rapid copies replace the showing or waiting copy notice in place; a copy after the previous one ended starts fresh so
// copying the same text or image dimensions again still shows.
internal sealed class ClipboardNotices
{
    private readonly App _app;
    private string? _lastId;

    public ClipboardNotices(App app) => _app = app;

    public static bool Owns(Notice? notice)
        => notice is { Origin: NoticeOrigin.Internal } && notice.AppKey == ClipboardNotice.AppKey;

    private bool HasClipboardPage(DeckSettings settings)
        => _app.Deck is null ? settings.ClipboardPage : _app.ShownSettings.Any(shown => shown.ClipboardPage);

    public void Observe(ClipEntry entry)
    {
        var settings = _app.Settings;
        if (!settings.ClipboardCopyNotice || !settings.ClipboardRecord || !HasClipboardPage(settings)
            || _app.Notices is not { } notices || !settings.NoticesEnabled) return;
        if (_lastId is { } previous && !notices.IsPending(previous))
        {
            notices.Hub.Delete(previous);
            _lastId = null;
        }
        var outcome = notices.Post(ClipboardNotice.Input(entry, DateTimeOffset.Now));
        if (outcome.Notice is { } notice) _lastId = notice.Id;
    }

    public void ApplySettings()
    {
        if (_lastId is not { } previous || _app.Notices is not { } notices) return;
        var settings = _app.Settings;
        if (settings.ClipboardCopyNotice && settings.ClipboardRecord && HasClipboardPage(settings) && settings.NoticesEnabled) return;
        notices.Withdraw(previous);
        notices.Hub.Delete(previous);
        _lastId = null;
    }
}
