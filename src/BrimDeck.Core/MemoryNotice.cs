using BrimDeck.Core.Notices;

namespace BrimDeck.Core;

// The level-1 notice of a release of memory the user asked for (the tray menu, the ReleaseMemory hotkey, a triple click on the open
// panel's clock; App.Memory.cs): how far the figure Task Manager shows went down, or why the release waits or was turned down. Shown
// once on the island with the other notices and not kept in the notice history, as the clipboard's copy notice.
public static class MemoryNotice
{
    public static readonly string AppKey = NoticeKeys.Internal("memory");
    public const string ReplaceKey = "memory";
    public const string IconRef = "glyph:system";
    // How long after a release another request is turned down: each release stops the interface for a moment.
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(10);

    // Released: done, with what it gave back. Recent: turned down, within Cooldown of the last. AfterSettings: waits for the settings
    // window to close (a panel's own wait needs no notice: an open panel shows none).
    public enum Kind { Released, Recent, AfterSettings }

    public static bool Owns(Notice? notice) => notice is { Origin: NoticeOrigin.Internal } && notice.AppKey == AppKey;

    // Whether a request at now is turned down, the last release having run at last.
    public static bool Cooling(DateTime last, DateTime now) => now - last < Cooldown;

    // What a release gave back, from the private working set before and after it: whole megabytes, under one said as such. A
    // negative figure is unknown (Windows gave none), and the words then say only that memory was freed.
    public static string Title(Kind kind, long freedBytes) => kind switch
    {
        Kind.Recent => Loc.T("刚刚已回收内存，请稍后再试", "Memory was just freed; try again shortly"),
        Kind.AfterSettings => Loc.T("关闭设置后回收内存", "Memory will be freed when the settings close"),
        _ when freedBytes < 0 => Loc.T("已回收内存", "Memory freed"),
        _ when freedBytes < 1L << 20 => Loc.T("已回收不到 1 MB", "Freed less than 1 MB"),
        _ => Loc.T($"已回收 {Megabytes(freedBytes)} MB", $"Freed {Megabytes(freedBytes)} MB")
    };

    public static long Megabytes(long bytes) => (long)Math.Round(Math.Max(0, bytes) / 1048576.0, MidpointRounding.AwayFromZero);

    public static NoticeInput Input(Kind kind, long freedBytes, DateTimeOffset now) => new()
    {
        Origin = NoticeOrigin.Internal,
        AppKey = AppKey,
        AppName = Loc.T("内存", "Memory"),
        InstanceKey = $"memory:{kind}:{now.ToUnixTimeMilliseconds()}",
        ReplaceKey = ReplaceKey,
        IconRef = IconRef,
        HideIcon = true,
        Title = Title(kind, freedBytes),
        Category = NoticeCategory.Info,
        Level = NoticeLevel.Plain,
        CreatedAt = now,
        Unlisted = true
    };
}
