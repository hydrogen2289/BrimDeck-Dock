using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// The menu of a row of the notices list, opened by a right click or the menu key. A notice's row: first what its focus offers
// (opening its application, copying it, adding it to the planner) and marking it unread; then its source's switches, the same as
// its row in the settings has ("岛上提示", "接收"), and the way to that row; last deleting it. A session's row: its turns and
// deleting it, as the buttons of its focus.
public partial class MainWindow
{
    // The conversation marked unread while it is in the focus: the focus shows it without reading it, until it is picked again or
    // another notice takes the focus (MarkReadOnPage).
    private string? _keptUnread;

    private ContextMenu? RowMenu(Notice notice)
    {
        var center = _app.Notices;
        var menu = NewMenu();
        if (IsSession(notice))
        {
            if (SessionOf(notice) is not { } session) return null;
            menu.Items.Add(Item(Loc.T("查看各轮记录", "Show the turns"), () => ShowTurnsOf(notice, session), RowMenuIcons.Turns));
            menu.Items.Add(Separator());
            menu.Items.Add(Item(RowDeleteName(notice), () => ForgetSession(session, center), MenuIcons.Delete, danger: true));
            return menu;
        }
        var members = RowMembers(notice);

        if (center.CanOpen(notice) && !center.CanAnswer(notice))
            menu.Items.Add(Item(Loc.T("打开应用", "Open app"), () => _ = OpenFromPage(notice), MenuIcons.Open));
        if (CopyText(notice, members) is { Length: > 0 } text)
            menu.Items.Add(Item(Loc.T("复制内容", "Copy text"), () => CopyWords(text), MenuIcons.Copy));
        if (!ConversationOf(notice).Fresh)
            menu.Items.Add(Item(Loc.T("标为未读", "Mark as unread"), () => MarkRowUnread(notice), RowMenuIcons.Unread));
        if (NoticeTodoOffer(notice) is { } todo)
        {
            menu.Items.Add(Item(Loc.T("加入日程", "Add event"), () => AddEventFromRow(notice), RowMenuIcons.AddEvent));
            menu.Items.Add(Item(Loc.T("加入待办", "Add to to-dos"), () => AddNoticeTodo(notice, todo), RowMenuIcons.AddTodo));
        }

        var source = SourceItems(notice, center);
        if (source.Count > 0)
        {
            if (menu.Items.Count > 0) menu.Items.Add(Separator());
            foreach (var item in source) menu.Items.Add(item);
        }

        if (menu.Items.Count > 0) menu.Items.Add(Separator());
        menu.Items.Add(Item(RowDeleteName(notice), () => DeleteRow(members), MenuIcons.Delete, danger: true));
        return menu;
    }

    // The session's turns in place of the list, with the session in the focus, as its clock button shows them.
    private void ShowTurnsOf(Notice notice, AgentSession session)
    {
        _noticeFocus = notice.Id;
        _turnsOf = SessionNoticeKey(session); _turnShown = 0;
        RenderNotices();
    }

    // The notices a row stands for: its conversation's (one notice where it is not a chat's).
    private List<Notice> RowMembers(Notice notice)
    {
        string conversation = Conversation(notice);
        var members = _app.Notices.Hub.Notices.Where(n => Conversation(n) == conversation).ToList();
        return members.Count == 0 ? [notice] : members;
    }

    // What deleting a row does, as its menu names it and its bin (Row) tells a screen reader.
    private string RowDeleteName(Notice notice)
    {
        if (IsSession(notice)) return Loc.T("从列表中删除这个会话", "Delete this session from the list");
        int count = RowMembers(notice).Count;
        return count > 1 ? Loc.T($"删除这个会话的 {count} 条记录", $"Delete this conversation's {count} notices") : Loc.T("删除这条记录", "Delete this notice");
    }

    // The row's bin: what the delete of its menu does, for a session's row or a notice's.
    private void DeleteFromRow(Notice notice)
    {
        if (IsSession(notice)) { if (SessionOf(notice) is { } session) ForgetSession(session, _app.Notices); return; }
        DeleteRow(RowMembers(notice));
    }

    // Deletes the conversation the row stands for, as the delete button of its focus does: from BrimDeck's records only.
    private void DeleteRow(List<Notice> members)
    {
        var center = _app.Notices;
        bool focused = _noticeFocus is { } id && members.Any(member => member.Id == id);
        center.Delete(members);
        if (focused) _noticeFocus = null;
        RenderNotices();
    }

    // The conversation's newest notice is not seen again: the row has its dot back, and the collapsed count and the page switch's
    // dot count it. In the focus it stays unread until picked again (_keptUnread).
    private void MarkRowUnread(Notice notice)
    {
        var center = _app.Notices;
        string conversation = Conversation(notice);
        var newest = center.Hub.Notices.FirstOrDefault(n => Conversation(n) == conversation) ?? notice;
        _readOnPage.Remove(newest.Id);
        _freshNotices.Add(newest.Id);
        if (FocusedNotice(center) is { } focus && Conversation(focus) == conversation) _keptUnread = conversation;
        center.Hub.MarkUnviewed(newest.Id);
        RenderNotices();
    }

    // "加入日程": the planner's editor opens in the focus, so the notice is put there first.
    private void AddEventFromRow(Notice notice)
    {
        if (FocusedNotice(_app.Notices) is not { } focus || Conversation(focus) != Conversation(notice)) PickNotice(notice);
        OpenNoticeForm(notice);
    }

    // ----- The source's switches -----

    // "岛上提示" and "接收" of the source's row in the settings, and the way to it; none for a source without one
    // (NoticeSourceRules.PageOf). "岛上提示" is left out while the notices are not received, as the settings dim it then.
    private List<MenuItem> SourceItems(Notice notice, NoticeCenter center)
    {
        var settings = _app.Settings;
        string key = notice.AppKey;
        var page = NoticeSourceRules.PageOf(settings, key, NoticeSourceRules.AgentSource(center.Hub.KnownApps, key));
        if (page == NoticeSourcePage.None) return [];
        bool mail = page == NoticeSourcePage.Mail;
        string name = SourceName(notice, center);
        string shown = Cut(name);
        bool receives = NoticeSourceRules.Receives(settings, key), island = NoticeSourceRules.OnIsland(settings, key);
        var items = new List<MenuItem>();
        if (receives)
            items.Add(island
                ? Item(mail ? Loc.T("不在岛上提示这个邮箱的邮件", "Keep this mailbox's mail off the island") : Loc.T($"不在岛上提示“{shown}”的通知", $"Keep {shown} off the island"),
                    () => ChangeSource(key, s => NoticeSourceRules.SetOnIsland(s, key, name, false),
                        mail ? Loc.T("这个邮箱的邮件不再在岛上提示", "This mailbox's mail no longer shows on the island") : Loc.T($"“{shown}”的通知不再在岛上提示", $"{shown} no longer shows on the island")),
                    RowMenuIcons.IslandOff)
                : Item(mail ? Loc.T("在岛上提示这个邮箱的邮件", "Show this mailbox's mail on the island") : Loc.T($"在岛上提示“{shown}”的通知", $"Show {shown} on the island"),
                    () => ChangeSource(key, s => NoticeSourceRules.SetOnIsland(s, key, name, true),
                        mail ? Loc.T("这个邮箱的邮件恢复在岛上提示", "This mailbox's mail shows on the island again") : Loc.T($"“{shown}”的通知恢复在岛上提示", $"{shown} shows on the island again")),
                    RowMenuIcons.Island));
        items.Add(receives
            ? Item(mail ? Loc.T("不再接收这个邮箱的邮件", "Stop receiving this mailbox") : Loc.T($"不再接收“{shown}”的通知", $"Stop receiving {shown}"),
                () => ChangeSource(key, s => NoticeSourceRules.SetReceives(s, key, name, false),
                    mail ? Loc.T("已停止接收这个邮箱的邮件", "Stopped receiving this mailbox") : Loc.T($"已停止接收“{shown}”的通知", $"Stopped receiving {shown}")),
                RowMenuIcons.Stop)
            : Item(mail ? Loc.T("恢复接收这个邮箱的邮件", "Receive this mailbox again") : Loc.T($"恢复接收“{shown}”的通知", $"Receive {shown} again"),
                () => ChangeSource(key, s => NoticeSourceRules.SetReceives(s, key, name, true),
                    mail ? Loc.T("已恢复接收这个邮箱的邮件", "Receiving this mailbox again") : Loc.T($"已恢复接收“{shown}”的通知", $"Receiving {shown} again")),
                RowMenuIcons.Receive));
        items.Add(Item(mail ? Loc.T("邮箱设置", "Mailbox settings") : Loc.T($"“{shown}”的通知设置", $"{shown} notice settings"), () => OpenSourceSettings(key, name, mail), RowMenuIcons.Settings));
        return items;
    }

    // The source as its row in the settings names it: the name it was listed under (the common apps' own), else the one its
    // notices carry.
    private static string SourceName(Notice notice, NoticeCenter center)
    {
        var settings = center.Settings;
        if (settings.NoticeRule(notice.AppKey) is { Name.Length: > 0 } rule) return rule.Name;
        if (center.Hub.KnownApps.FirstOrDefault(app => app.Key == notice.AppKey) is { Name.Length: > 0 } known) return known.Name;
        return notice.AppName.Length > 0 ? notice.AppName : notice.AppKey;
    }

    // The widest a source's name is drawn in the menu's words, so that a long name in any script takes about the same room: about
    // ten Chinese characters or twenty Latin letters.
    private const double SourceNameWidth = 120;

    // The name as the menu draws it: whole where it fits, else cut at a whole character with "…" after it.
    private string Cut(string text)
    {
        const double size = 12;
        if (TextWidth(text, size, FontWeights.Normal) <= SourceNameWidth) return text;
        var starts = System.Globalization.StringInfo.ParseCombiningCharacters(text);
        for (int count = starts.Length - 1; count > 0; count--)
        {
            string kept = text[..starts[count]] + NoticeSearch.Ellipsis;
            if (TextWidth(kept, size, FontWeights.Normal) <= SourceNameWidth) return kept;
        }
        return NoticeSearch.Ellipsis;
    }

    // Changes the settings as the source's row in the settings does, and says what changed where the head's count is, for as long
    // as a sync's result.
    private void ChangeSource(string key, Action<DeckSettings> change, string said)
    {
        var settings = _app.Settings.Copy();
        change(settings);
        _app.UpdateSettings(settings);
        _app.NoticeSourcesChanged();
        ShowNoticeSync(said);
        HoldNoticeSaid();
    }

    // The settings on the source's row: an application or a program not listed yet is listed first, as "添加应用" lists it, so
    // that the row is there.
    private void OpenSourceSettings(string key, string name, bool mail)
    {
        if (!mail && _app.Settings.NoticeRule(key) is null)
        {
            var settings = _app.Settings.Copy();
            NoticeSourceRules.List(settings, key, name);
            _app.UpdateSettings(settings);
        }
        _app.OpenNoticeSource(key, mail ? SettingsWindow.MailSettingsPage : SettingsWindow.NoticeAppsSettingsPage);
    }

    // The menu's icons, drawn as its others are: 14 DIP lines on a 16 grid (MenuIcons). After Lucide's mail-dot, calendar-plus,
    // list-plus, bell, bell-off, circle-slash, circle-check, sliders-horizontal and history.
    private static class RowMenuIcons
    {
        public const string Unread = "M 13.5,7.5 V 12 A 1.5,1.5 0 0 1 12,13.5 H 3.5 A 1.5,1.5 0 0 1 2,12 V 5 A 1.5,1.5 0 0 1 3.5,3.5 H 9 M 2,5 L 7.75,9 L 10.5,7.1 M 11,4 A 2,2 0 1 0 15,4 A 2,2 0 1 0 11,4 Z";
        public const string AddEvent = "M 5,1.5 V 3.5 M 11,1.5 V 3.5 M 8,13.5 H 4 A 1.5,1.5 0 0 1 2.5,12 V 4 A 1.5,1.5 0 0 1 4,2.5 H 12 A 1.5,1.5 0 0 1 13.5,4 V 8 M 2.5,6.5 H 13.5 M 12,10 V 15 M 9.5,12.5 H 14.5";
        public const string AddTodo = "M 2.5,4 H 11.5 M 2.5,8 H 11.5 M 2.5,12 H 7.5 M 12,10 V 15 M 9.5,12.5 H 14.5";
        public const string Island = "M 2.3,12.3 H 13.7 M 3.5,12.3 V 6 A 4.5,4.5 0 0 1 12.5,6 V 12.3 M 6.4,13 A 1.6,1.6 0 0 0 9.6,13";
        public const string IslandOff = "M 2.3,12.3 H 13.7 M 3.5,12.3 V 6 A 4.5,4.5 0 0 1 12.5,6 V 12.3 M 6.4,13 A 1.6,1.6 0 0 0 9.6,13 M 1.5,1.5 L 14.5,14.5";
        public const string Stop = "M 2.5,8 A 5.5,5.5 0 1 1 13.5,8 A 5.5,5.5 0 1 1 2.5,8 Z M 4.1,4.1 L 11.9,11.9";
        public const string Receive = "M 2.5,8 A 5.5,5.5 0 1 1 13.5,8 A 5.5,5.5 0 1 1 2.5,8 Z M 5.5,8.2 L 7.2,9.9 L 10.6,6.3";
        public const string Settings = "M 2,4.5 H 7 M 10,4.5 H 14 M 7,3 V 6 M 2,11.5 H 5 M 8,11.5 H 14 M 5,10 V 13";
        public const string Turns = "M 2.5,8 A 5.5,5.5 0 1 0 4.1,4.1 L 2.5,5.7 M 2.5,2.5 V 5.7 H 5.7 M 8,5 V 8 L 10,9.5";
    }
}
