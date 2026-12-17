using System.Text.Json;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

// The release of memory the user asks for (App.ReleaseMemoryNow): its notice, its cooldown and its hotkey.
internal static class MemoryNoticeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        Titles(check);
        InputBuilding(check);
        Cooldown(check);
        Hotkey(check);
    }

    private static void Titles(Action<string, bool> check)
    {
        check("memory notice rounds to whole megabytes", MemoryNotice.Megabytes(120L << 20) == 120 && MemoryNotice.Megabytes((3L << 20) / 2) == 2 && MemoryNotice.Megabytes(-5) == 0);
        check("memory notice says the freed megabytes",
            MemoryNotice.Title(MemoryNotice.Kind.Released, 120L << 20) == Loc.T("已回收 120 MB", "Freed 120 MB"));
        check("memory notice under one megabyte says so",
            MemoryNotice.Title(MemoryNotice.Kind.Released, 0) == Loc.T("已回收不到 1 MB", "Freed less than 1 MB")
            && MemoryNotice.Title(MemoryNotice.Kind.Released, (1L << 20) - 1) == Loc.T("已回收不到 1 MB", "Freed less than 1 MB"));
        check("memory notice without a figure names no amount",
            MemoryNotice.Title(MemoryNotice.Kind.Released, -1) == Loc.T("已回收内存", "Memory freed"));
        check("memory notice turned down and waiting have their own words",
            MemoryNotice.Title(MemoryNotice.Kind.Recent, 0) == Loc.T("刚刚已回收内存，请稍后再试", "Memory was just freed; try again shortly")
            && MemoryNotice.Title(MemoryNotice.Kind.AfterSettings, 0) == Loc.T("关闭设置后回收内存", "Memory will be freed when the settings close"));
    }

    private static void InputBuilding(Action<string, bool> check)
    {
        var input = MemoryNotice.Input(MemoryNotice.Kind.Released, 64L << 20, T0);
        check("memory notice is a level-1 unlisted internal notice",
            input.Origin == NoticeOrigin.Internal
            && input.AppKey == NoticeKeys.Internal("memory")
            && input.AppKey.StartsWith(NoticeKeys.InternalPrefix, StringComparison.Ordinal)
            && input.Level == NoticeLevel.Plain
            && input.Unlisted
            && input.HideIcon
            && input.ReplaceKey == MemoryNotice.ReplaceKey
            && input.Title == Loc.T("已回收 64 MB", "Freed 64 MB"));
        check("memory notices made apart have distinct instance keys",
            MemoryNotice.Input(MemoryNotice.Kind.Released, 0, T0).InstanceKey != MemoryNotice.Input(MemoryNotice.Kind.Released, 0, T0.AddMilliseconds(1)).InstanceKey);
        check("memory notice icon is a known glyph", NoticeGlyphs.Kind(MemoryNotice.IconRef["glyph:".Length..]) is not null);
        check("memory notice owns only its own notices",
            MemoryNotice.Owns(new Notice { Origin = NoticeOrigin.Internal, AppKey = MemoryNotice.AppKey })
            && !MemoryNotice.Owns(new Notice { Origin = NoticeOrigin.Internal, AppKey = ClipboardNotice.AppKey })
            && !MemoryNotice.Owns(new Notice { Origin = NoticeOrigin.Cli, AppKey = MemoryNotice.AppKey })
            && !MemoryNotice.Owns(null));
        check("memory notice source has no apps settings page", NoticeSourceRules.PageOf(new DeckSettings(), MemoryNotice.AppKey, false) == NoticeSourcePage.None);
    }

    private static void Cooldown(Action<string, bool> check)
    {
        var last = new DateTime(2026, 12, 8, 10, 0, 0, DateTimeKind.Utc);
        check("memory release is turned down within the cooldown", MemoryNotice.Cooling(last, last + MemoryNotice.Cooldown - TimeSpan.FromMilliseconds(1)));
        check("memory release is allowed after the cooldown", !MemoryNotice.Cooling(last, last + MemoryNotice.Cooldown));
        check("memory release never run is allowed", !MemoryNotice.Cooling(DateTime.MinValue, last));
    }

    private static void Hotkey(Action<string, bool> check)
    {
        var settings = new DeckSettings();
        check("memory hotkey is unset by default", settings.Hotkey(HotkeyKind.ReleaseMemory) == "");
        settings.SetHotkey(HotkeyKind.ReleaseMemory, "Ctrl+Alt+M");
        var read = JsonSerializer.Deserialize<DeckSettings>(JsonSerializer.Serialize(settings))!;
        check("memory hotkey persists", read.ReleaseMemoryHotkey == "Ctrl+Alt+M" && read.Hotkey(HotkeyKind.ReleaseMemory) == "Ctrl+Alt+M");
        check("memory hotkey is shared across profiles", Profiles.GlobalKeys.Contains(nameof(DeckSettings.ReleaseMemoryHotkey)));
        check("memory hotkey is not an arrow shortcut and needs a modifier", !HotkeyText.IsArrows(HotkeyKind.ReleaseMemory) && !HotkeyText.AllowsBareKey(HotkeyKind.ReleaseMemory));
    }
}
