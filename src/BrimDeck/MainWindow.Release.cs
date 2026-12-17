using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

public partial class MainWindow
{
    // Lets go of what the pages switched off in the settings built (App.ReleaseUnused, a while after the switch): their content and
    // what was kept to show them again without building. A page switched on later is built when it is first shown, as at the start.
    // The page on screen is never one of them: with every page off the usage page stays, to say so. False when nothing was held.
    internal bool ReleaseHiddenPages()
    {
        bool released = ReleaseUnusedMusicWash();
        foreach (var page in DeckPages.Order)
        {
            if (DeckPages.Shown(Settings, page) || page == CurrentPage) continue;
            var content = (Panel)PageContent(page);
            bool held = content.Children.Count > 0;
            content.Children.Clear();
            switch (page)
            {
                case DeckPage.Usage:
                    held |= _usageBuilt is not null;
                    ModelToolbar.Children.Clear(); ApplicationPages.Children.Clear();
                    _usageBuilt = null; _usageForm = ""; _modelScroll = null;
                    ReleaseUsagePageState();
                    break;
                case DeckPage.Music:
                    ReleaseVolume();
                    _musicControls = null; _musicFullControl = null; _musicSmtcHint = null; _musicControlButtons.Clear();
                    _musicVolume = null;
                    _musicSeek = null; _musicElapsed = null; _musicDuration = null; _musicEqualizer = null; _musicTitle = null; _musicMessage = null; _musicInfo = null;
                    _lyricCurrent = null; _lyricNext = null; _lyricBefore.Clear(); _lyricAfter.Clear(); _lyricView = null; _lyricStack = null; _lyricLeaving = null;
                    _lyricRest = null; _lyricShift = null; _lyricCurrShift = null; _lyricRestShift = null; _lyricMeetsBars = null;
                    _musicSplitInfo = null; _musicSplitLyrics = null; _musicSplitGrip = null; _musicSplitTitles = null;
                    _musicRenderKey = ""; _musicSong = null; _musicForm = ""; _musicCoverShown = null; _coverFadeAt = 0; _coverFadeUnder = null; _musicHadLyrics = false;
                    ReleaseMusicPageState();
                    break;
                case DeckPage.Monitor:
                    held |= _monitorView is not null;
                    _monitorView?.CloseCard();
                    _monitorView = null; _monitorKey = ""; _monitorPlan = null;
                    break;
                case DeckPage.Devices:
                    held |= _devicesView is not null;
                    _devicesView = null; _devicesKey = ""; _devicesLayout = null;
                    break;
                case DeckPage.Clipboard:
                    held |= _shelfBuilt is not null;
                    ClearShelfRows();
                    ShelfToolbar.Children.Clear(); _deck = null; _shelfBuiltFront = null; _searchBox = null; _editBox = null;
                    if (_shelfNotice is { } shelfNotice)
                    {
                        _shelfNoticeTimer?.Stop(); _shelfNoticeTimer = null; _shelfNotice = null;
                        ContentCanvas.Children.Remove(shelfNotice);
                    }
                    _shelfBuilt = null; _shelfStale = true;
                    ReleaseShelfPageState();
                    break;
                case DeckPage.Weather:
                    held |= ReleaseWeatherView();
                    break;
                case DeckPage.Agenda:
                    held |= _agenda is not null;
                    ReleaseAgendaPage();
                    break;
                case DeckPage.Notices:
                    held |= _pageRows.Count > 0 || _pageEmpty is not null;
                    ClearNoticeColumns();
                    _pageListed.Clear(); _rowsFocus = null; _pageKey = ""; _noticeLayout = default;
                    _sessionNotices.Clear(); _sessionPlaces.Clear(); _sessionsUnread.Clear(); _conversations.Clear();
                    _agendaReads.Clear(); _agendaAdded = null; _stripChip = null;
                    NoticeToolbar.Children.Clear(); _noticeSearchHost = null; _noticeSearchBox = null; _noticeSearchHint = null; _noticeSearchClear = null; _noticeFilter = null; _noticeFilterKey = "";
                    ReleaseNoticeFilterMeasurements();
                    ReleaseNoticePageState();
                    break;
            }
            released |= held;
        }
        ReleaseNoticeWindowIfDisabled();
        // A picture of a page that was leaving is not kept either.
        if (released) _handover.Drop();
        return released;
    }
}
