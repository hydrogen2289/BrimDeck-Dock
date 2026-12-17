using System.Text.Json;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

internal static class ClipboardNoticeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        Summarize(check);
        NoticeInputBuilding(check);
        SettingsAndProfiles(check);
        CoordinatorFlow(check);
    }

    private static void Summarize(Action<string, bool> check)
    {
        check("copy notice flattens whitespace", ClipboardNotice.Summarize("  hello\r\n\tworld  ") == "hello world");
        check("copy notice removes direction controls", ClipboardNotice.Summarize("a\u202eb\u0000c") == "abc");
        check("copy notice preserves emoji clusters", ClipboardNotice.Summarize("你好 👨‍👩‍👧‍👦 e\u0301") == "你好 👨‍👩‍👧‍👦 e\u0301");
        check("copy notice bounds long input", ClipboardNotice.Summarize(new string('字', 1000000)) == new string('字', ClipboardNotice.MaxLength) + "…");
        check("copy notice whitespace-only input stays empty", ClipboardNotice.Summarize(new string(' ', 1000000)) == "");
        check("copy notice empty and null input stay empty", ClipboardNotice.Summarize("") == "" && ClipboardNotice.Summarize(null) == "");
        check("copy notice leading whitespace does not consume body budget", ClipboardNotice.Summarize(new string(' ', 1024) + "订单123") == "订单123");
        check("copy notice skips mixed leading whitespace", ClipboardNotice.Summarize(new string('\u3000', 2048) + "\r\n\t订单123") == "订单123");
        check("copy notice long leading whitespace keeps emoji intact", ClipboardNotice.Summarize(new string(' ', 10000) + "👨‍👩‍👧‍👦 订单") == "👨‍👩‍👧‍👦 订单");
        check("copy notice still truncates long bodies after whitespace", ClipboardNotice.Summarize(new string(' ', 1024) + new string('字', 31), 30) == new string('字', 30) + "…");
        check("copy notice bounds combining sequences", ClipboardNotice.Summarize("e" + new string('\u0301', 10000)) == "…");
        check("copy notice exact limit", ClipboardNotice.Summarize(new string('a', 20), 20) == new string('a', 20));
        check("copy notice ignores trailing space at limit", ClipboardNotice.Summarize("1234567890  ", 10) == "1234567890");
        check("copy notice keeps whole emoji at limit", ClipboardNotice.Summarize("123456789👨‍👩‍👧‍👦x", 10) == "123456789👨‍👩‍👧‍👦…");
    }

    private static void NoticeInputBuilding(Action<string, bool> check)
    {
        var textEntry = new ClipEntry { Kind = ClipKind.Text, Text = "  hello\r\nworld  " };
        var input = ClipboardNotice.Input(textEntry, T0);
        check("copy notice text input uses level-1 unlisted internal notice",
            input.Origin == NoticeOrigin.Internal
            && input.AppKey == NoticeKeys.Internal("clipboard")
            && input.AppName == Loc.T("剪贴板", "Clipboard")
            && input.Level == NoticeLevel.Plain
            && input.Unlisted
            && input.ReplaceKey == ClipboardNotice.CopyReplaceKey
            && input.IconRef == ClipboardNotice.IconRef
            && input.HideIcon
            && input.Title == Loc.T("已复制", "Copied")
            && input.Body == "hello world");

        var imageEntry = new ClipEntry { Kind = ClipKind.Image, PixelWidth = 1920, PixelHeight = 1080 };
        var imageInput = ClipboardNotice.Input(imageEntry, T0);
        check("copy notice image input shows pixel dimensions",
            imageInput.Body == Loc.T("图片 1920 × 1080", "Image 1920 × 1080")
            && imageInput.Level == NoticeLevel.Plain
            && imageInput.HideIcon
            && imageInput.Unlisted);

        var blankEntry = new ClipEntry { Kind = ClipKind.Text, Text = "   \t\r\n  " };
        check("copy notice whitespace-only text keeps empty body", ClipboardNotice.Input(blankEntry, T0).Body == "");
    }

    private static void SettingsAndProfiles(Action<string, bool> check)
    {
        check("copy notice defaults enabled", new DeckSettings().ClipboardCopyNotice);
        var disabled = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(new DeckSettings { ClipboardCopyNotice = false }))!;
        check("copy notice persists opt out", !disabled.ClipboardCopyNotice);
        check("copy notice missing in old settings defaults enabled", JsonSerializer.Deserialize<DeckSettings>("{}")!.ClipboardCopyNotice);
        check("copy notice is shared across profiles", Profiles.GlobalKeys.Contains(nameof(DeckSettings.ClipboardCopyNotice)));
        check("copy notice source has no apps settings page", NoticeSourceRules.PageOf(new DeckSettings(), ClipboardNotice.AppKey, false) == NoticeSourcePage.None);
    }

    private static void CoordinatorFlow(Action<string, bool> check)
    {
        var hub = new NoticeHub();
        var coordinator = new AttentionCoordinator();

        var first = hub.Receive(ClipboardNotice.Input(new ClipEntry { Text = "first copy" }, T0), T0);
        var n1 = first.Notice!;
        check("copy notice accepted unlisted at level 1",
            first.Receipt == NoticeReceipt.Accepted && first.Present
            && NoticeLevels.Resolve(n1, null, T0) == NoticeLevel.Plain
            && hub.Notices.Count == 0 && hub.UnviewedCount == 0 && hub.Find(n1.Id) is not null);

        var start = coordinator.Submit(new AttentionItem
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = n1.Id, Group = AttentionCoordinator.GroupOf(n1.AppKey, n1.Title),
            Level = NoticeLevel.Plain, Duration = TimeSpan.FromSeconds(3), Payload = n1
        }, T0);
        check("copy notice starts on island", start is [{ Started.Key: var k }] && k == n1.Id);

        // Rapid second copy replaces the active copy notice in place without merging count.
        var t1 = T0.AddMilliseconds(400);
        var second = hub.Receive(ClipboardNotice.Input(new ClipEntry { Text = "second copy" }, t1), t1);
        var n2 = second.Notice!;
        var updated = coordinator.Submit(new AttentionItem
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = n2.Id, Group = AttentionCoordinator.GroupOf(n2.AppKey, n2.Title),
            Level = NoticeLevel.Plain, Duration = TimeSpan.FromSeconds(3), Payload = n2, Refresh = true
        }, t1);
        check("rapid copy updates active notice in place without merging",
            second.Receipt == NoticeReceipt.Updated && second.Present && n2.Id == n1.Id
            && updated is [{ Updated: { Key: var uk, Count: 1, Payload: Notice shown } }] && uk == n1.Id && shown.Body == "second copy");

        // After the previous notice ends and is deleted from hub, copying the same text again shows anew.
        coordinator.Dismiss("main", T0.AddSeconds(4));
        hub.Delete(n2.Id);
        var t2 = T0.AddSeconds(5);
        var repeat = hub.Receive(ClipboardNotice.Input(new ClipEntry { Text = "second copy" }, t2), t2);
        check("copying same text after notice ended shows anew",
            repeat.Receipt == NoticeReceipt.Accepted && repeat.Present && repeat.Notice is not null);

        // Queued copy behind a level-2 notice updates in place without growing the queue.
        var queuedHub = new NoticeHub();
        var queuedCoord = new AttentionCoordinator();
        var chat = queuedHub.Receive(new NoticeInput { Origin = NoticeOrigin.Windows, AppKey = "windows:Chat", AppName = "Chat", InstanceKey = "c1", Title = "Alice", Body = "Hi" }, T0).Notice!;
        queuedCoord.Submit(new AttentionItem
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = chat.Id, Group = AttentionCoordinator.GroupOf(chat.AppKey, chat.Title),
            Level = NoticeLevel.Glow, Duration = TimeSpan.FromSeconds(3), Payload = chat
        }, T0);
        var q1 = queuedHub.Receive(ClipboardNotice.Input(new ClipEntry { Text = "queued one" }, T0.AddMilliseconds(100)), T0.AddMilliseconds(100)).Notice!;
        queuedCoord.Submit(new AttentionItem
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = q1.Id, Group = AttentionCoordinator.GroupOf(q1.AppKey, q1.Title),
            Level = NoticeLevel.Plain, Duration = TimeSpan.FromSeconds(3), Payload = q1
        }, T0.AddMilliseconds(100));
        var q2 = queuedHub.Receive(ClipboardNotice.Input(new ClipEntry { Text = "queued two" }, T0.AddMilliseconds(200)), T0.AddMilliseconds(200)).Notice!;
        queuedCoord.Submit(new AttentionItem
        {
            Lane = "main", Kind = AttentionKind.Notice, Key = q2.Id, Group = AttentionCoordinator.GroupOf(q2.AppKey, q2.Title),
            Level = NoticeLevel.Plain, Duration = TimeSpan.FromSeconds(3), Payload = q2, Refresh = true
        }, T0.AddMilliseconds(200));
        check("rapid copy while queued updates queued item in place",
            q2.Id == q1.Id && queuedCoord.Queued("main").Count == 1
            && queuedCoord.Queued("main")[0].Payload is Notice qp && qp.Body == "queued two");
    }
}
