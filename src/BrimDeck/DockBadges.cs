using BrimDeck.Core.Notices;

namespace BrimDeck;

// How many notices an application has that the person hasn't seen, for the dock's badges, following PixelPerch's
// badges.rs: counted from the ones the notice centre already mirrors (NoticeHub), until they go away in Windows or
// the application is brought to the front.
internal static class DockBadges
{
    private const int MaxShown = 99;

    // Notice id → (app key lower-cased, already seen).
    private static readonly Dictionary<string, (string App, bool Seen)> Items = new(StringComparer.Ordinal);

    // The notice centre's mirror changed; the badges follow it. A notice that was already counted as seen stays seen.
    public static void Update(IReadOnlyList<Notice> notices)
    {
        var next = new Dictionary<string, (string App, bool Seen)>(StringComparer.Ordinal);
        foreach (var notice in notices)
        {
            if (notice.AppId.Length == 0) continue;
            string app = notice.AppId.ToLowerInvariant();
            bool seen = Items.TryGetValue(notice.Id, out var known) && known.App == app && known.Seen;
            next[notice.Id] = (app, seen);
        }
        Items.Clear();
        foreach (var pair in next) Items[pair.Key] = pair.Value;
    }

    // The application these keys belong to (its AppUserModelID, its executable, lower-cased) is in front: all of its
    // notices are seen.
    public static void Saw(IEnumerable<string> appKeys)
    {
        var keys = appKeys.Where(key => key.Length > 0).Select(key => key.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        if (keys.Count == 0) return;
        var ids = new List<string>();
        foreach (var (id, (app, seen)) in Items)
        {
            if (seen || !keys.Any(key => app.Contains(key, StringComparison.Ordinal) || key.Contains(app, StringComparison.Ordinal))) continue;
            ids.Add(id);
        }
        foreach (var id in ids) Items[id] = (Items[id].App, true);
    }

    // The unread count of the application with these keys; 0 when none.
    public static int Count(string appId, string exePath)
    {
        int count = 0;
        foreach (var (app, seen) in Items.Values)
        {
            if (seen) continue;
            if (appId.Length > 0 && (app.Contains(appId.ToLowerInvariant(), StringComparison.Ordinal) || appId.ToLowerInvariant().Contains(app, StringComparison.Ordinal))) { count++; continue; }
            if (exePath.Length > 0 && app.Contains(exePath.ToLowerInvariant(), StringComparison.Ordinal)) count++;
        }
        return count;
    }

    // What a badge says; nothing for none.
    public static string? Label(int count) => count switch
    {
        0 => null,
        > MaxShown => $"{MaxShown}+",
        _ => count.ToString()
    };
}
