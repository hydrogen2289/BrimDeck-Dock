using System.Globalization;
using BrimDeck.Core.Notices;

namespace BrimDeck.Core.Agenda;

// A reminder: one time of an event (AgendaEvent.Occurrence) and when BrimDeck reminds of it.
public sealed record AgendaReminder(AgendaEvent Event, DateTime At);

// Reminders of events (AgendaEvent.Remind): the choices the forms offer, their words, which reminders fall in a span of time, and
// the notice a reminder is given as. A reminder is a notice of BrimDeck's own (NoticeKeys.Internal), so it shows on the island and
// on the notices page as every other notice does; it stays until handled, as an event's reminder from Outlook does. Nothing here
// reads the clock.
public static class AgendaReminders
{
    // How far before an event a reminder may be: four weeks.
    public const int Largest = 28 * 24 * 60;
    // A new event's reminder: 15 minutes before a timed one, 09:00 of the day of an all-day one.
    public const int DefaultTimed = 15, DefaultAllDay = -9 * 60;
    public static int Default(bool allDay) => allDay ? DefaultAllDay : DefaultTimed;
    // How long the island's button puts a reminder off, in minutes: what the settings offer (DeckSettings.AgendaSnoozeMinutes).
    public static readonly IReadOnlyList<int> SnoozeChoices = [5, 10, 15, 30];
    public const int DefaultSnooze = 5;
    // The minutes the button puts a reminder off: the setting, or DefaultSnooze for one it does not offer.
    public static int SnoozeMinutes(int minutes) => SnoozeChoices.Contains(minutes) ? minutes : DefaultSnooze;
    // The button's words: "5 分钟后再提醒", "Remind in 5 min".
    public static string SnoozeText(int minutes)
    {
        int shown = SnoozeMinutes(minutes);
        return Loc.T($"{shown} 分钟后再提醒", $"Remind in {shown} min");
    }

    // The choices offered besides "不提醒" and "自定义": at the start, 5, 10, 15 and 30 minutes, an hour, a day before; for an all-day
    // event 09:00 of the day, of the day before, two days and a week before.
    public static readonly IReadOnlyList<int> TimedChoices = [0, 5, 10, 15, 30, 60, 24 * 60];
    public static readonly IReadOnlyList<int> AllDayChoices = [-9 * 60, 24 * 60 - 9 * 60, 2 * 24 * 60 - 9 * 60, 7 * 24 * 60 - 9 * 60];
    public static IReadOnlyList<int> Choices(bool allDay) => allDay ? AllDayChoices : TimedChoices;

    // The reminder as kept, or null when there is none or it is out of range: a timed event's from its start to four weeks before;
    // an all-day event's from 23:59 of its first day to four weeks before.
    public static int? Normalize(int? remind, bool allDay) => remind is { } minutes && minutes <= Largest && minutes >= (allDay ? -(24 * 60 - 1) : 0) ? minutes : null;

    // A custom reminder ("提前 25 分钟"): an amount of minutes, hours or days before a timed event; for an all-day event, a number of
    // days before it at 09:00 (0: the day itself). Null when it is out of range.
    public enum Unit { Minutes, Hours, Days }
    public static int? Custom(int amount, Unit unit, bool allDay)
    {
        if (amount < 0) return null;
        long minutes = allDay ? (long)amount * 24 * 60 - 9 * 60 : unit switch { Unit.Hours => amount * 60L, Unit.Days => amount * 24L * 60, _ => amount };
        return minutes > Largest ? null : Normalize((int)minutes, allDay);
    }

    // A reminder taken apart as the custom choice shows it: the amount and its unit (the largest that divides it); for an all-day
    // event, the days before it when it is at 09:00. Null when the custom choice cannot show it.
    public static (int Amount, Unit Unit)? Parts(int remind, bool allDay)
    {
        if (allDay) return (remind + 9 * 60) % (24 * 60) == 0 && remind >= -9 * 60 ? ((remind + 9 * 60) / (24 * 60), Unit.Days) : null;
        if (remind < 0) return null;
        if (remind > 0 && remind % (24 * 60) == 0) return (remind / (24 * 60), Unit.Days);
        if (remind > 0 && remind % 60 == 0) return (remind / 60, Unit.Hours);
        return (remind, Unit.Minutes);
    }

    // An event that becomes all-day or timed in the form takes the other kind's default; none stays none.
    public static int? Switched(int? remind, bool allDay) => remind is null ? null : Default(allDay);
    // The same with the other kind's default as the settings have it (DeckSettings.AgendaRemind): none there makes it none.
    public static int? Switched(int? remind, bool allDay, DeckSettings settings) => remind is null ? null : settings.AgendaRemind(allDay);

    // "不提醒", "开始时", "提前 15 分钟", "提前 2 小时", "提前 1 天"; all day "当天 09:00", "前一天 09:00", "提前 2 天 09:00", "提前 1 周 09:00".
    public static string Text(int? remind, bool allDay)
    {
        if (remind is not { } minutes) return Loc.T("不提醒", "No reminder");
        if (allDay)
        {
            int days = minutes <= 0 ? 0 : (minutes + 24 * 60 - 1) / (24 * 60);
            int ofDay = days * 24 * 60 - minutes;
            string clock = string.Create(CultureInfo.InvariantCulture, $"{ofDay / 60:00}:{ofDay % 60:00}");
            return days switch
            {
                0 => Loc.T($"当天 {clock}", $"On the day at {clock}"),
                1 => Loc.T($"前一天 {clock}", $"The day before at {clock}"),
                7 => Loc.T($"提前 1 周 {clock}", $"1 week before at {clock}"),
                _ => Loc.T($"提前 {days} 天 {clock}", $"{days} days before at {clock}")
            };
        }
        if (minutes == 0) return Loc.T("开始时", "At start");
        var (amount, unit) = Parts(minutes, false)!.Value;
        return unit switch
        {
            Unit.Days => Loc.T($"提前 {amount} 天", $"{Loc.Count(amount, "day", "days")} before"),
            Unit.Hours => Loc.T($"提前 {amount} 小时", $"{Loc.Count(amount, "hour", "hours")} before"),
            _ => Loc.T($"提前 {amount} 分钟", $"{Loc.Count(amount, "minute", "minutes")} before")
        };
    }

    // The reminders after after and up to upTo, earliest first.
    public static List<AgendaReminder> Due(IEnumerable<AgendaEvent> events, DateTime after, DateTime upTo)
    {
        var due = new List<AgendaReminder>();
        if (upTo <= after) return due;
        foreach (var item in events)
            if (item.Remind is { } minutes) due.AddRange(InRange(item, minutes, after, upTo));
        due.Sort((a, b) => a.At.CompareTo(b.At));
        return due;
    }

    // The first reminder after after, or null when there is none within four weeks and a day.
    public static DateTime? Next(IEnumerable<AgendaEvent> events, DateTime after)
    {
        DateTime? next = null;
        var limit = after.AddDays(Largest / (24 * 60) + 1);
        foreach (var item in events)
            if (item.Remind is { } minutes && InRange(item, minutes, after, next ?? limit).FirstOrDefault() is { } due) next = due.At;
        return next;
    }

    // A series' reminder moves by exactly as many whole days as its start, including reminders after midnight for all-day events.
    // Only occurrences whose reminder falls in (after, upTo] need to be materialized, regardless of the event's duration.
    private static IEnumerable<AgendaReminder> InRange(AgendaEvent item, int minutes, DateTime after, DateTime upTo)
    {
        // The first start can be in year 1 with a lead time before year 1; later occurrences still have valid reminders.
        long at = item.Start.Ticks - (long)minutes * TimeSpan.TicksPerMinute;
        if (!item.Repeats)
        {
            if (at > after.Ticks && at <= upTo.Ticks) yield return new(item, new DateTime(at, item.Start.Kind));
            yield break;
        }
        if (item.Changes.Count > 0)
        {
            // Times changed alone remind by their own times; merged with the others in order.
            var changed = item.Changes.Where(change => item.Occurs(change.Day)).Select(change => item.Occurrence(change.Day))
                .Where(time => time.RemindAt is { } due && due > after && due <= upTo).Select(time => new AgendaReminder(time, time.RemindAt!.Value)).OrderBy(each => each.At).ToList();
            int next = 0;
            foreach (var due in InRange(item with { Changes = [] , Skipped = [.. item.Skipped, .. item.Changes.Select(change => change.Day)] }, minutes, after, upTo))
            {
                while (next < changed.Count && changed[next].At <= due.At) yield return changed[next++];
                yield return due with { Event = due.Event with { Skipped = item.Skipped, Changes = item.Changes } };
            }
            while (next < changed.Count) yield return changed[next++];
            yield break;
        }
        if (at > upTo.Ticks) yield break;

        int first = at > after.Ticks ? 0 : (int)((after.Ticks - at) / TimeSpan.TicksPerDay) + 1;
        var firstDay = item.FirstDay;
        int last = Math.Min((int)((upTo.Ticks - at) / TimeSpan.TicksPerDay), (item.Until ?? DateOnly.MaxValue).DayNumber - firstDay.DayNumber);
        for (int offset = first; offset <= last; offset++)
        {
            var day = firstDay.AddDays(offset);
            if (item.Occurs(day)) yield return new(item.Occurrence(day), new DateTime(at + offset * TimeSpan.TicksPerDay, item.Start.Kind));
        }
    }

    // ---- The notice ----

    public static string AppKey { get; } = NoticeKeys.Internal("agenda");
    // Its buttons: "查看日程" shows the event on the planner page; "5 分钟后再提醒" (the minutes as the settings have them,
    // DeckSettings.AgendaSnoozeMinutes) takes it away and reminds again later (the notices page offers other delays too).
    public const string OpenAction = "brimdeck:agenda-open", SnoozeAction = "brimdeck:agenda-snooze";
    public const string IconRef = "glyph:calendar";

    public static bool Owns(Notice notice) => notice.Origin == NoticeOrigin.Internal && notice.AppKey == AppKey;

    // One time of an event names its notice: a second reminder of it (after "稍后提醒") takes the first one's place.
    public static string InstanceKey(AgendaEvent time) => "agenda:" + time.Id + ":" + time.Start.ToString("yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture);

    // The event and the start of its time a reminder's notice is about, or null for any other key.
    public static (string Id, DateTime Start)? Parse(string instanceKey)
    {
        if (!instanceKey.StartsWith("agenda:", StringComparison.Ordinal)) return null;
        int split = instanceKey.LastIndexOf(':');
        if (split <= 7) return null;
        if (!DateTime.TryParseExact(instanceKey[(split + 1)..], "yyyyMMdd'T'HHmm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)) return null;
        return (instanceKey[7..split], DateTime.SpecifyKind(start, DateTimeKind.Unspecified));
    }

    // The time of the event that starts at start, or null when the event has no such time any more (deleted, moved, skipped).
    public static AgendaEvent? Find(AgendaEvent? item, DateTime start)
    {
        if (item is null) return null;
        var day = DateOnly.FromDateTime(start);
        foreach (var time in item.Occurrences(day, day)) if (time.Start == start) return time;
        return null;
    }

    // The notice of a reminder. A timed event's carries its times, so the notice says "15 分钟后开始" and counts down as an event's
    // reminder from Outlook does; it is not BrimDeck's own timing (Native), so it reminds once and not again at the start. An
    // all-day event's says which day. missed: given late (BrimDeck was not running at its time); it is listed unread, not shown.
    // snoozeMinutes: what its second button puts it off by (SnoozeText).
    public static NoticeInput Notice(AgendaEvent time, DateTime now, bool missed, TimeZoneInfo zone, int snoozeMinutes = DefaultSnooze)
    {
        string body = time.Detail ?? (time.Source is { } source ? AgendaText.Source(source) : "");
        return new NoticeInput
        {
            Origin = NoticeOrigin.Internal, AppKey = AppKey, AppName = Loc.T("计划", "Planner"), IconRef = IconRef,
            InstanceKey = InstanceKey(time), Title = time.Title, Body = body, Context = AgendaText.When(time, DateOnly.FromDateTime(now)),
            CreatedAt = Offset(now, zone), Category = NoticeCategory.Message, Level = NoticeLevel.Persistent, Missed = missed,
            Timing = time.AllDay ? null : new NoticeTiming
            {
                Kind = NoticeTimeKind.Event, StartsAt = Offset(time.Start, zone), EndsAt = Offset(time.End, zone),
                RemindAt = time.RemindAt is { } at ? Offset(at, zone) : null
            },
            Actions = [new(OpenAction, Loc.T("查看日程", "View event"), NoticeActionKind.Reply, Primary: true), new(SnoozeAction, SnoozeText(snoozeMinutes))]
        };
    }

    // A wall time of the planner as a moment, read in zone.
    public static DateTimeOffset Offset(DateTime wall, TimeZoneInfo zone)
    {
        var time = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(time)) time = time.AddHours(1);
        return new DateTimeOffset(time, zone.GetUtcOffset(time));
    }
}
