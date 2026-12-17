using BrimDeck.Core.ClipboardSync;
using BrimDeck.Native;

namespace BrimDeck;

// The copies made on this computer lately (LocalCopies), shared by the clipboard's history and its sync. With an input
// method's own client syncing here as well as BrimDeck, a copy goes to the service twice, once from each: what comes back
// from the other one is the user's own copy, not to be written to the clipboard or kept in the history again. Kept only
// while BrimDeck syncs with an input method; otherwise nothing is kept.
internal static class RecentCopies
{
    public static readonly LocalCopies Store = new();
    // Whether an input method's sync runs: set by ClipboardSyncService.
    public static Func<bool> Active { get; set; } = () => false;

    // Written to the clipboard by an input method's own client: something it received, not a copy made here.
    public static bool FromInputMethod(string path) =>
        path.Contains("\\WeType\\", StringComparison.OrdinalIgnoreCase) || path.Contains("\\DoubaoIME\\", StringComparison.OrdinalIgnoreCase);

    public static void Remember(ClipCopy copy)
    {
        if (!Active() || FromInputMethod(copy.SourcePath)) return;
        if (copy.Png is { } png) Store.RememberPicture(png, copy.PixelWidth, copy.PixelHeight, copy);
        else if (copy.Text.Length > 0) Store.RememberText(copy.Text, copy);
    }
}
