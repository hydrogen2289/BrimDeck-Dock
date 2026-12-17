using BrimDeck.Core.Notices;

namespace BrimDeck.Native;

// Probes are speculative and can be triggered by Windows' own writes. Only a delivered id, or
// a new row in a committed snapshot, may fall back to a single WinRT lookup. The list API is
// supplied only by the manual sync command.
internal sealed class WindowsToastReader(
    WindowsToastStore store,
    Func<WindowsToastStore.Toast, uint, NoticeInput?> convert,
    Func<uint, WindowsToastStore.Toast?, WindowsNoticeNotificationRead> lookup)
{
    private WindowsNoticeNotificationRead FromWindows(uint id, WindowsToastStore.Toast? row)
    {
        store.RequireAccess();
        var result = lookup(id, row);
        store.RequireAccess();
        return result;
    }

    public WindowsNoticeNotificationRead One(uint id, bool delivered)
    {
        WindowsToastStore.Toast? row;
        try { row = store.One(id); }
        catch (WindowsToastStore.Unavailable)
        {
            return delivered ? FromWindows(id, null) : WindowsNoticeNotificationRead.Missing;
        }
        if (row is null) return WindowsNoticeNotificationRead.Missing;
        if (IsOwn(row)) return new(true, row.AppId, null);
        if (row.AppId.Length > 0 && convert(row, id) is { } input) return new(true, row.AppId, input);
        return delivered ? FromWindows(id, row) : WindowsNoticeNotificationRead.Missing;
    }

    private static bool IsOwn(WindowsToastStore.Toast row)
        => string.Equals(row.AppId, WindowsNoticeSource.OwnAppId, StringComparison.OrdinalIgnoreCase);

    public async Task<WindowsNoticeReadSnapshot> SnapshotAsync(IReadOnlyDictionary<uint, WindowsNoticeVersion> known,
        bool baseline, CancellationToken token, Func<CancellationToken, Task<WindowsNoticeReadSnapshot>>? manual = null)
    {
        token.ThrowIfCancellationRequested();
        IReadOnlyList<WindowsToastStore.Toast> rows;
        try { rows = store.Read(); }
        catch (WindowsToastStore.Unavailable)
        {
            if (manual is not null)
            {
                store.RequireAccess();
                var snapshot = await manual(token);
                store.RequireAccess();
                return snapshot;
            }
            // Never enumerate the whole center through WinRT in the background. Establish the
            // starting set silently, even when only the ids are readable.
            IReadOnlyList<uint> ids;
            try { ids = store.Ids(); }
            catch (WindowsToastStore.Unavailable) { return WindowsNoticeReadSnapshot.Unavailable; }
            return WindowsNoticeSnapshot.Build(ids, id => id,
                (_, id) => baseline ? null : FromWindows(id, null).Input, known.Keys.ToHashSet(), token);
        }

        // A valid empty result means the user cleared their notifications. A malformed row
        // is isolated from the rest and does not switch future queries to WinRT.
        var unchanged = rows.Where(row => known.TryGetValue(row.Id, out var version)
            && (version == row.Stamp || version == default)).Select(row => row.Id).ToHashSet();
        return WindowsNoticeSnapshot.Build(rows, row => row.Id, (row, id) =>
        {
            if (IsOwn(row)) return null;
            var input = convert(row, id);
            if (baseline || (input is not null && row.AppId.Length > 0)) return input;
            var fallback = FromWindows(id, row);
            return fallback.Found ? fallback.Input : input;
        }, unchanged, token);
    }
}
