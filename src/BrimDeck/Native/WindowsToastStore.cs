using System.Globalization;
using System.IO;
using BrimDeck.Core.Notices;

namespace BrimDeck.Native;

// UserNotificationListener.GetNotification(s) can make WpnUserService rewrite registration settings
// for each returned toast. Use one read-only SQLite snapshot for both the list and individual lookups.
// A failed query must never be reported as an empty notification center.
internal sealed class WindowsToastStore(string database, Func<bool> allowed)
{
    internal sealed class Unavailable(string message, Exception? inner = null) : InvalidOperationException(message, inner);

    internal void RequireAccess()
    {
        if (!allowed()) throw new UnauthorizedAccessException();
    }

    private readonly DesktopSources _sqlite = new();

    internal static string Database => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Microsoft", "Windows", "Notifications", "wpndatabase.db");

    internal sealed record Toast(uint Id, string AppId, DateTimeOffset Created, long Version, string? Payload)
    {
        public WindowsNoticeVersion Stamp => new(Created.UtcTicks, Version);
        public Dictionary<string, string> Data { get; } = new(StringComparer.Ordinal);
    }

    private IReadOnlyList<string?[]> Query(string sql, int timeout)
    {
        RequireAccess();
        try
        {
            var rows = _sqlite.QueryDatabase(database, sql, timeout, out bool busy);
            if (busy) throw new InvalidOperationException("The Windows notification database is busy.");
            return rows ?? throw new Unavailable("The Windows notification database is unavailable.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            throw new Unavailable("Could not read the Windows notification database.", ex);
        }
    }

    private static string Active => FormattableString.Invariant(
        $"n.Type = 'toast' AND (n.ExpiryTime IS NULL OR n.ExpiryTime <= 0 OR n.ExpiryTime > {DateTimeOffset.UtcNow.ToFileTime()})");

    // No payloads or waiting on a writer during a burst. An unavailable database can wait for the log or reconciliation.
    public IReadOnlySet<uint> Candidates(uint newest)
    {
        var ids = new HashSet<uint>();
        try
        {
            long end = (long)newest + WindowsNoticePace.WideIds;
            foreach (var row in Query(FormattableString.Invariant(
                $"SELECT n.Id FROM Notification n WHERE n.Id > {newest} AND n.Id <= {end} AND {Active}"), 0))
                if (uint.TryParse(row[0], CultureInfo.InvariantCulture, out uint id)) ids.Add(id);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException) { }
        return ids;
    }

    // A change to the payload, handler or data tables need not break id-only reconciliation.
    public IReadOnlyList<uint> Ids()
    {
        var rows = Query($"SELECT n.Id FROM Notification n WHERE {Active} ORDER BY n.Id", 250);
        return rows.Select(row => uint.TryParse(row[0], CultureInfo.InvariantCulture, out uint id) && id > 0
            ? id : throw new Unavailable("Invalid Windows notification id.")).ToArray();
    }

    public Toast? One(uint id) => Read(id).SingleOrDefault();

    public IReadOnlyList<Toast> Read(uint? id = null)
    {
        string filter = id.HasValue ? FormattableString.Invariant($"AND n.Id = {id.Value}") : "";
        var rows = Query($"""
            SELECT n.Id, h.PrimaryId, n.ArrivalTime, n.DataVersion,
                   CASE WHEN length(n.Payload) <= 1048576 THEN n.Payload END, d.[Key], d.Value
            FROM Notification n LEFT JOIN NotificationHandler h ON h.RecordId = n.HandlerId
            LEFT JOIN NotificationData d ON d.NotificationId = n.Id
            WHERE {Active} {filter}
            ORDER BY n.Id
            """, id.HasValue ? 50 : 250);
        var result = new List<Toast>();
        foreach (var row in rows)
        {
            if (!uint.TryParse(row[0], CultureInfo.InvariantCulture, out uint key) || key == 0)
                throw new Unavailable("Invalid Windows notification id.");
            if (result.Count == 0 || result[^1].Id != key)
            {
                if (!long.TryParse(row[2], CultureInfo.InvariantCulture, out long time) || time <= 0 || time > DateTimeOffset.MaxValue.ToFileTime())
                    throw new Unavailable("Invalid Windows notification arrival time.");
                if (!long.TryParse(row[3] ?? "0", CultureInfo.InvariantCulture, out long version))
                    throw new Unavailable("Invalid Windows notification data version.");
                string app = row[1] is { Length: > 0 } name && !name.Any(char.IsControl) ? name : "";
                result.Add(new(key, app, DateTimeOffset.FromFileTime(time).ToUniversalTime(), version, row[4]));
            }
            if (row[5] is { Length: > 0 } field) result[^1].Data[field] = row[6] ?? "";
        }
        return result;
    }
}
