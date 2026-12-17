using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BrimDeck.Core.Agenda;

public enum AgendaFileKind { Event, Todo, Note }

// What one file of the planner's folder holds: an event (VEVENT), a to-do (VTODO) or a day's note (VJOURNAL). Order is the
// place BrimDeck gave the item among the others (X-BRIMDECK-ORDER), null for an item written elsewhere.
public sealed record AgendaFileItem
{
    public required AgendaFileKind Kind { get; init; }
    public AgendaEvent? Event { get; init; }
    public AgendaTodo? Todo { get; init; }
    public DateOnly Day { get; init; }
    public string? Note { get; init; }
    // A note's pictures, in order (AgendaPicture: what the planner keeps of each).
    public IReadOnlyList<AgendaPicture> Pictures { get; init; } = [];
    // For writing a note: the bytes of its pictures that its file does not hold yet (added here, or read from an import), and the
    // other files of the day (From) whose pictures are taken into this one as they are removed (AgendaLedger.Plan).
    // For reading an import: the bytes of its pictures.
    public IReadOnlyDictionary<string, byte[]>? Bytes { get; init; }
    public IReadOnlyList<string>? From { get; init; }
    public long? Order { get; init; }

    public static AgendaFileItem Of(AgendaEvent item, long? order = null) => new() { Kind = AgendaFileKind.Event, Event = item, Order = order };
    public static AgendaFileItem Of(AgendaTodo item, long? order = null) => new() { Kind = AgendaFileKind.Todo, Todo = item, Order = order };
    public static AgendaFileItem Of(DateOnly day, string note) => new() { Kind = AgendaFileKind.Note, Day = day, Note = note };
    public static AgendaFileItem Of(DateOnly day, AgendaNote note) => new() { Kind = AgendaFileKind.Note, Day = day, Note = note.Text, Pictures = note.Pictures };
}

// The planner's items as iCalendar (RFC 5545), one item a file as the vdir layout has it (dev-docs/planner-storage.md §4).
// Times are the PC's wall times as the planner keeps them: written with no zone for an item of BrimDeck's own; an item written
// elsewhere keeps the form its file had (UTC, a TZID), its times turned into and out of this PC's wall time. What the planner
// does not understand (another rule, more alarms, places, people, properties of other programs) stays in the file as it was:
// writing an item changes only the properties the planner keeps. BrimDeck's own fields have X-BRIMDECK- properties; the local
// creation and completion times are kept beside CREATED and COMPLETED, which are UTC, so a change of the PC's zone moves nothing.
public static class AgendaIcsItems
{
    private const string XCreated = "X-BRIMDECK-CREATED", XDone = "X-BRIMDECK-DONE", XOrder = "X-BRIMDECK-ORDER", XExtra = "X-BRIMDECK-EXTRA";
    private const string XNotice = "X-BRIMDECK-SOURCE-NOTICE", XApp = "X-BRIMDECK-SOURCE-APP", XAppName = "X-BRIMDECK-SOURCE-APPNAME",
        XSender = "X-BRIMDECK-SOURCE-SENDER", XIcon = "X-BRIMDECK-SOURCE-ICON";
    private static readonly string[] Kinds = ["VEVENT", "VTODO", "VJOURNAL"];
    public static string ProductId => "-//BrimDeck//Planner//" + (Loc.IsEnglish ? "EN" : "ZH");

    private static string Untitled => Loc.T("（无标题）", "(No title)");

    // ---- Reading ----

    // The item of one file, or null when it holds nothing the planner shows (a blank note, only time zones). fallbackId is the
    // item's Id when the file gives no UID (its name). Throws FormatException when the file is not iCalendar or holds more than
    // one item (vdir has one a file).
    public static AgendaFileItem? Read(byte[] bytes, TimeZoneInfo local, string fallbackId)
    {
        var calendar = Ics.Parse(bytes).Find(each => each.Name == "VCALENDAR") ?? throw new FormatException("no VCALENDAR");
        return ReadCalendar(calendar, local, fallbackId);
    }

    // The bytes of the note pictures a file holds, by Key; none when the file cannot be read.
    public static Dictionary<string, byte[]> PictureBytes(byte[] file)
    {
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            foreach (var calendar in Ics.Parse(file).Where(each => each.Name == "VCALENDAR"))
                foreach (var note in calendar.Components.Where(each => each.Name == "VJOURNAL"))
                    foreach (var (_, bytes, _, _, _) in Pictures(note)) found.TryAdd(AgendaPicture.KeyOf(bytes), bytes);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or System.Text.DecoderFallbackException) { }
        return found;
    }

    // The pictures of a note the planner shows and keeps: an ATTACH of an image type with its bytes inline (BASE64, BINARY). Other
    // attachments (a link, a document) are not the planner's and stay in the file as they are.
    private static bool IsPicture(IcsProperty property)
        => property.Name == "ATTACH" && property.Param("FMTTYPE")?.Trim().StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true
            && string.Equals(property.Param("ENCODING")?.Trim(), "BASE64", StringComparison.OrdinalIgnoreCase)
            && string.Equals(property.Param("VALUE")?.Trim(), "BINARY", StringComparison.OrdinalIgnoreCase);

    // Where BrimDeck puts a picture among the note's words and how wide (AgendaPicture.Line, Width), as parameters of its ATTACH.
    private const string XLine = "X-BRIMDECK-LINE", XColumn = "X-BRIMDECK-COLUMN", XWidth = "X-BRIMDECK-WIDTH";

    private static IEnumerable<(string Type, byte[] Bytes, int? Line, double? Width, int? Column)> Pictures(IcsComponent note)
    {
        foreach (var property in note.Properties)
        {
            if (!IsPicture(property)) continue;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(property.Value.Trim()); }
            catch (FormatException) { continue; }
            int? line = int.TryParse(property.Param(XLine)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var at) ? at : null;
            int? column = line is not null && int.TryParse(property.Param(XColumn)?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var letters) ? letters : null;
            double? width = double.TryParse(property.Param(XWidth)?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var part) && part > 0 && part <= 1 ? part : null;
            if (bytes.Length > 0) yield return (property.Param("FMTTYPE")!.Trim().ToLowerInvariant(), bytes, line, width, column);
        }
    }

    private static AgendaFileItem? ReadCalendar(IcsComponent calendar, TimeZoneInfo local, string fallbackId, bool keepBytes = false)
    {
        var items = calendar.Components.Where(each => Kinds.Contains(each.Name)).ToList();
        if (items.Count == 0) return null;
        if (items.Select(each => each.Text("UID")?.Trim() ?? fallbackId).Distinct(StringComparer.Ordinal).Count() > 1) throw new FormatException("more than one item");
        var main = items.Find(each => each.Get("RECURRENCE-ID") is null) ?? items[0];
        var id = main.Text("UID")?.Trim() is { Length: > 0 } uid ? uid : fallbackId;
        var zones = new IcsZones(local, calendar.Components.Where(each => each.Name == "VTIMEZONE"));
        long? order = long.TryParse(main.Get(XOrder)?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var place) ? place : null;
        return main.Name switch
        {
            "VEVENT" => AgendaFileItem.Of(ReadEvent(main, id, zones, items.Where(each => each != main && each.Name == "VEVENT" && each.Get("RECURRENCE-ID") is not null)), order),
            "VTODO" => AgendaFileItem.Of(ReadTodo(main, id, zones), order),
            _ => ReadNote(main, zones, keepBytes)
        };
    }

    private static AgendaEvent ReadEvent(IcsComponent main, string id, IcsZones zones, IEnumerable<IcsComponent> overrides)
    {
        var (start, end, allDay) = Times(main, zones) ?? throw new FormatException("event without DTSTART");
        var (repeat, rule, until, _, _) = Rule(main, start, allDay, zones);
        bool repeats = repeat != AgendaRepeat.None || rule is not null;
        var skipped = repeats ? Skipped(main, zones) : [];
        int? remind = Alarm(main, allDay).Minutes;
        var title = main.Text("SUMMARY")?.Trim() is { Length: > 0 } words ? words : Untitled;
        var detail = main.Text("DESCRIPTION");
        var created = Created(main, zones) ?? start;
        var changes = new List<AgendaChange>();
        if (repeats)
            foreach (var one in overrides)
            {
                if (Due(one, zones) is not { } due || changes.Any(each => each.Day == due)) continue;
                // A time cancelled alone is one deleted alone.
                if (string.Equals(one.Get("STATUS")?.Value.Trim(), "CANCELLED", StringComparison.OrdinalIgnoreCase)) { skipped.Add(due); continue; }
                if (Times(one, zones) is not var (changedStart, changedEnd, changedAllDay)) continue;
                var shaped = AgendaBook.Shape(id, one.Text("SUMMARY")?.Trim() is { Length: > 0 } named ? named : title, changedStart, changedEnd, changedAllDay,
                    one.Get("DESCRIPTION") is null ? detail : one.Text("DESCRIPTION"), null, created,
                    remind: one.Components.Any(each => each.Name == "VALARM") ? Alarm(one, changedAllDay).Minutes : remind);
                if (shaped is null) continue;
                changes.Add(new AgendaChange { Day = due, Title = shaped.Title, Detail = shaped.Detail, Start = shaped.Start, End = shaped.End, AllDay = shaped.AllDay, Remind = shaped.Remind });
            }
        var item = AgendaBook.Shape(id, title, start, end, allDay, detail, Source(main), created, repeat, until, skipped.Distinct().ToList(), remind, rule, changes)
            ?? throw new FormatException("event refused");
        return item with { Extra = Extra(main) };
    }

    // An event's start, end (null: a timed one with no length, which lasts an hour, AgendaBook.Shape) and whether it is all-day, in
    // the planner's terms; null without DTSTART.
    private static (DateTime Start, DateTime? End, bool AllDay)? Times(IcsComponent component, IcsZones zones)
    {
        if (IcsWhen.Of(component.Get("DTSTART")) is not { } startWhen) return null;
        bool allDay = startWhen.Form == IcsForm.Date;
        var start = zones.ToLocal(startWhen);
        DateTime? end = null;
        if (IcsWhen.Of(component.Get("DTEND")) is { } endWhen)
        {
            var at = zones.ToLocal(endWhen);
            // An all-day event's DTEND is the day after its last (RFC 5545 §3.6.1).
            end = allDay ? (endWhen.Form == IcsForm.Date ? at.AddDays(-1) : at.Date) : at;
        }
        else if (component.Get("DURATION") is { } duration && Ics.Minutes(duration.Value) is { } minutes)
            end = allDay ? start.AddMinutes(minutes).AddDays(-1) : start.AddMinutes(minutes);
        else if (allDay) end = start;
        if (allDay && end < start) end = start;
        if (!allDay && end <= start) end = null;
        return (start, end, allDay);
    }

    // The day by the series' rule of a time changed alone (its RECURRENCE-ID), in the planner's time zone.
    private static DateOnly? Due(IcsComponent change, IcsZones zones)
        => change.Get("RECURRENCE-ID") is { } property && IcsWhen.Parse(property.Value.Trim(), property.Param("TZID"), property.Param("VALUE")) is { } when
            ? DateOnly.FromDateTime(zones.ToLocal(when)) : null;

    private static AgendaTodo ReadTodo(IcsComponent main, string id, IcsZones zones)
    {
        var text = main.Text("SUMMARY")?.Trim() is { Length: > 0 } words ? words : Untitled;
        var dayWhen = IcsWhen.Of(main.Get("DUE")) ?? IcsWhen.Of(main.Get("DTSTART"));
        DateOnly? day = dayWhen is { } when ? DateOnly.FromDateTime(zones.ToLocal(when)) : null;
        var status = main.Text("STATUS")?.Trim().ToUpperInvariant();
        bool done = status == "COMPLETED" || status is null && main.Get("COMPLETED") is not null;
        var created = Created(main, zones) ?? DateTime.MinValue;
        DateTime? doneAt = null;
        if (done) doneAt = AgendaTime.Parse(main.Text(XDone)?.Trim()) ?? (IcsWhen.Of(main.Get("COMPLETED")) is { } completed ? zones.ToLocal(completed) : created);
        return new AgendaTodo
        {
            Id = id, Text = text, Day = day, Done = done, DoneAt = doneAt is { } at ? AgendaTime.Second(at) : null,
            Source = Source(main), Created = AgendaTime.Second(created), Extra = Extra(main)
        };
    }

    // A note's words and pictures. The pictures' bytes are kept with it only when asked (an import): the planner reads them from
    // the file when it shows them.
    private static AgendaFileItem? ReadNote(IcsComponent main, IcsZones zones, bool keepBytes)
    {
        if (IcsWhen.Of(main.Get("DTSTART")) is not { } when) return null;
        var text = string.Join("\n", main.All("DESCRIPTION").Select(each => Ics.Unescape(each.Value)));
        if (string.IsNullOrWhiteSpace(text)) text = main.Text("SUMMARY") ?? "";
        var pictures = new List<AgendaPicture>();
        var bytes = keepBytes ? new Dictionary<string, byte[]>(StringComparer.Ordinal) : null;
        foreach (var (type, data, line, width, column) in Pictures(main))
        {
            // The same picture twice is the note's picture in two places (one ATTACH each).
            var picture = AgendaPicture.Of(type, data) with { Line = line, Width = width, Column = column };
            pictures.Add(picture);
            if (bytes is not null) bytes[picture.Key] = data;
        }
        if (string.IsNullOrWhiteSpace(text) && pictures.Count == 0) return null;
        return new AgendaFileItem
        {
            Kind = AgendaFileKind.Note, Day = DateOnly.FromDateTime(zones.ToLocal(when)), Note = string.IsNullOrWhiteSpace(text) ? "" : text,
            Pictures = pictures, Bytes = bytes
        };
    }

    private static DateTime? Created(IcsComponent main, IcsZones zones)
        => AgendaTime.Parse(main.Text(XCreated)?.Trim()) ?? (IcsWhen.Of(main.Get("CREATED")) is { } created ? zones.ToLocal(created) : null);

    private static AgendaSource? Source(IcsComponent main)
    {
        if (main.Text(XNotice)?.Trim() is not { Length: > 0 } notice) return null;
        return new AgendaSource { NoticeId = notice, AppKey = main.Text(XApp) ?? "", AppName = main.Text(XAppName) ?? "", Sender = main.Text(XSender), Icon = main.Text(XIcon) };
    }

    private static JsonObject? Extra(IcsComponent main)
    {
        if (main.Text(XExtra) is not { Length: > 0 } text) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    // How the event's RRULE reads: as one of the planner's rules (Repeat), or as a rule of another application the planner shows
    // (Rule). Known: the planner can show it (no rule is known as None); Present: the event has a rule (or RDATE) at all. A rule
    // that is not known shows the event once, at its first time, and is written back as it was.
    private static (AgendaRepeat Repeat, AgendaRule? Rule, DateOnly? Until, bool Known, bool Present) Rule(IcsComponent main, DateTime start, bool allDay, IcsZones zones)
    {
        var rules = main.All("RRULE").ToList();
        bool extra = main.Get("RDATE") is not null || main.Get("EXRULE") is not null;
        if (rules.Count == 0) return (AgendaRepeat.None, null, null, !extra, extra);
        if (rules.Count > 1 || extra || AgendaRule.Parse(rules[0].Value) is not var (rule, untilText, count)) return (AgendaRepeat.None, null, null, false, true);
        var first = DateOnly.FromDateTime(start);
        var repeat = Plain(rule, first);
        DateOnly? until = null;
        if (untilText is not null)
        {
            if (IcsWhen.Parse(untilText) is not { } when) return (AgendaRepeat.None, null, null, false, true);
            var at = zones.ToLocal(when);
            until = DateOnly.FromDateTime(at);
            // A time of the series starts at most at UNTIL: on the last day only when it starts by then.
            if (when.Form != IcsForm.Date && !allDay && at.TimeOfDay < start.TimeOfDay) until = until.Value.AddDays(-1);
        }
        else if (count is { } times)
        {
            until = rule.CountedUntil(first, times);
            if (until is null) return (AgendaRepeat.None, null, null, false, true);
        }
        return repeat == AgendaRepeat.None ? (repeat, rule, until, true, true) : (repeat, null, until, true, true);
    }

    // The planner's own rule that says the same as rule, or None.
    private static AgendaRepeat Plain(AgendaRule rule, DateOnly first)
    {
        if (rule.Interval != 1 || rule.Positions.Count > 0 || rule.Days.Any(each => each.Nth != 0)) return AgendaRepeat.None;
        var days = rule.Days.Select(each => each.Day).Distinct().ToList();
        bool Only(IReadOnlyList<int> list, int value) => list.Count == 0 || list.Count == 1 && list[0] == value;
        return rule.Frequency switch
        {
            AgendaFrequency.Daily when days.Count == 0 && rule.MonthDays.Count == 0 && rule.Months.Count == 0 => AgendaRepeat.Daily,
            AgendaFrequency.Weekly when rule.Months.Count == 0 && (days.Count == 0 || days.Count == 1 && days[0] == first.DayOfWeek) => AgendaRepeat.Weekly,
            AgendaFrequency.Weekly when rule.Months.Count == 0 && days.Count == 5 && !days.Contains(DayOfWeek.Saturday) && !days.Contains(DayOfWeek.Sunday) => AgendaRepeat.Weekdays,
            AgendaFrequency.Monthly when days.Count == 0 && rule.Months.Count == 0 && Only(rule.MonthDays, first.Day) => AgendaRepeat.Monthly,
            AgendaFrequency.Yearly when days.Count == 0 && Only(rule.Months, first.Month) && Only(rule.MonthDays, first.Day) => AgendaRepeat.Yearly,
            _ => AgendaRepeat.None
        };
    }

    private static List<DateOnly> Skipped(IcsComponent main, IcsZones zones)
    {
        var days = new List<DateOnly>();
        foreach (var property in main.All("EXDATE"))
        {
            var tzid = property.Param("TZID");
            var type = property.Param("VALUE");
            foreach (var value in Ics.Values(property.Value))
                if (IcsWhen.Parse(value, tzid, type) is { } when) days.Add(DateOnly.FromDateTime(zones.ToLocal(when)));
        }
        return days.Distinct().ToList();
    }

    // The planner's reminder: the first alarm set some minutes from the start (not from the end, not at a fixed time) that the
    // planner can offer (AgendaReminders.Normalize). The other alarms are kept as they are.
    private static (int? Minutes, IcsComponent? Alarm) Alarm(IcsComponent main, bool allDay)
    {
        foreach (var alarm in main.Components.Where(each => each.Name == "VALARM"))
        {
            if (alarm.Get("TRIGGER") is not { } trigger) continue;
            if (string.Equals(trigger.Param("VALUE"), "DATE-TIME", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trigger.Param("RELATED"), "END", StringComparison.OrdinalIgnoreCase)) continue;
            if (Ics.Minutes(trigger.Value) is not { } minutes || AgendaReminders.Normalize(-minutes, allDay) is not { } remind) continue;
            return (remind, alarm);
        }
        return (null, null);
    }

    // ---- Writing ----

    // The file for item. original: the file's bytes as they are now, or null for a new file; everything of it the planner does not
    // keep is written back as it was. utcNow stamps the file (DTSTAMP, LAST-MODIFIED). carried: the bytes of a note's pictures
    // that neither the file nor the item holds (taken from the day's other files, which are removed).
    public static string Write(AgendaFileItem item, byte[]? original, TimeZoneInfo local, DateTime utcNow, IReadOnlyDictionary<string, byte[]>? carried = null)
        => Ics.Write(Build(item, original, local, utcNow, carried));

    private static IcsComponent Build(AgendaFileItem item, byte[]? original, TimeZoneInfo local, DateTime utcNow, IReadOnlyDictionary<string, byte[]>? carried = null)
    {
        string name = item.Kind switch { AgendaFileKind.Event => "VEVENT", AgendaFileKind.Todo => "VTODO", _ => "VJOURNAL" };
        IcsComponent? calendar = null, main = null;
        if (original is not null)
        {
            try
            {
                calendar = Ics.Parse(original).Find(each => each.Name == "VCALENDAR");
                main = calendar?.Components.Find(each => each.Name == name && each.Get("RECURRENCE-ID") is null);
            }
            catch (FormatException) { calendar = null; }
            if (main is null) calendar = null;
        }
        if (calendar is null || main is null)
        {
            calendar = new IcsComponent("VCALENDAR");
            calendar.Set("VERSION", "2.0");
            calendar.Set("PRODID", ProductId);
            main = new IcsComponent(name);
            calendar.Components.Add(main);
        }
        var zones = new IcsZones(local, calendar.Components.Where(each => each.Name == "VTIMEZONE"));
        string uid = item.Kind switch { AgendaFileKind.Event => item.Event!.Id, AgendaFileKind.Todo => item.Todo!.Id, _ => Guid.NewGuid().ToString("N") };
        if (main.Get("UID") is null) main.Properties.Insert(0, new IcsProperty("UID", uid));
        main.Set("DTSTAMP", Utc(utcNow));
        switch (item.Kind)
        {
            case AgendaFileKind.Event: FillEvent(main, item.Event!, zones); FillChanges(calendar, main, item.Event!, zones, utcNow); break;
            case AgendaFileKind.Todo: FillTodo(main, item.Todo!, zones); break;
            default: FillNote(main, item, zones, carried); break;
        }
        if (item.Order is { } order) main.Set(XOrder, order.ToString(CultureInfo.InvariantCulture));
        main.Set("LAST-MODIFIED", Utc(utcNow));
        if (main.Get("SEQUENCE") is { } sequence && int.TryParse(sequence.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count))
            sequence.Value = (count + 1).ToString(CultureInfo.InvariantCulture);
        return calendar;
    }

    private static string Utc(DateTime utc) => new IcsWhen(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), IcsForm.Utc).Text;

    // Puts the property where the first of its name was (or at the end) and removes the others of the name.
    private static void Put(IcsComponent component, IcsProperty property)
    {
        int at = component.Properties.FindIndex(each => each.Name == property.Name);
        component.Remove(property.Name);
        if (at < 0 || at > component.Properties.Count) component.Properties.Add(property); else component.Properties.Insert(at, property);
    }

    private static void FillEvent(IcsComponent main, AgendaEvent item, IcsZones zones)
    {
        // What the file said before, read the way the planner reads it, to tell what the planner wrote from what it keeps.
        var oldStart = IcsWhen.Of(main.Get("DTSTART"));
        bool wasAllDay = oldStart?.Form == IcsForm.Date;
        var oldRule = oldStart is { } before ? Rule(main, zones.ToLocal(before), wasAllDay, zones) : (AgendaRepeat.None, null, null, true, false);
        var oldAlarm = Alarm(main, wasAllDay).Alarm;

        main.SetText("SUMMARY", item.Title);
        main.SetText("DESCRIPTION", item.Detail);
        var like = item.AllDay ? new IcsWhen(default, IcsForm.Date) : oldStart is { Form: not IcsForm.Date } timed ? timed : new IcsWhen(default, IcsForm.Floating);
        var start = zones.FromLocal(item.Start, like);
        Put(main, start.Property("DTSTART"));
        var end = item.AllDay ? new IcsWhen(item.End.Date.AddDays(1), IcsForm.Date) : zones.FromLocal(item.End, like);
        Put(main, end.Property("DTEND"));
        main.Remove("DURATION");

        if (item.Repeats)
        {
            // A rule of another application is written back as it was while its last day stays.
            if (item.Rule is null || oldRule.Rule?.Text != item.Rule.Text || oldRule.Until != item.Until)
                Put(main, new IcsProperty("RRULE", RuleText(item, start, zones)));
            main.Remove("EXDATE");
            foreach (var day in item.Skipped.Order())
                main.Properties.Add((item.AllDay ? new IcsWhen(AgendaTime.Midnight(day), IcsForm.Date) : zones.FromLocal(day.ToDateTime(TimeOnly.FromDateTime(item.Start)), start)).Property("EXDATE"));
        }
        else if (!(oldRule.Present && !oldRule.Known))
        {
            main.Remove("RRULE");
            main.Remove("EXDATE");
        }

        if (item.Remind is not { } remind) { if (oldAlarm is not null) main.Components.Remove(oldAlarm); }
        else if (oldAlarm?.Get("TRIGGER") is { } trigger)
        {
            trigger.Value = Ics.Duration(-remind);
            trigger.SetParam("RELATED", null);
        }
        else
        {
            var alarm = new IcsComponent("VALARM");
            alarm.Set("ACTION", "DISPLAY");
            alarm.SetText("DESCRIPTION", item.Title);
            alarm.Set("TRIGGER", Ics.Duration(-remind));
            main.Components.Add(alarm);
        }
        Common(main, item.Created, item.Source, item.Extra, zones);
    }

    // The times changed alone (RECURRENCE-ID) as the event has them: one the event no longer has (deleted, or the series ended
    // before it) is removed; one the file does not have yet (an import, an export) is added. The others stay as they are: the
    // planner does not change a time alone.
    private static void FillChanges(IcsComponent calendar, IcsComponent main, AgendaEvent item, IcsZones zones, DateTime utcNow)
    {
        var have = new HashSet<DateOnly>();
        foreach (var one in calendar.Components.Where(each => each.Name == "VEVENT" && each != main && each.Get("RECURRENCE-ID") is not null).ToList())
        {
            if (Due(one, zones) is { } due && item.Changes.Any(change => change.Day == due) && have.Add(due)) continue;
            calendar.Components.Remove(one);
        }
        var start = IcsWhen.Of(main.Get("DTSTART"))!.Value;
        foreach (var change in item.Changes.Where(change => !have.Contains(change.Day)).OrderBy(change => change.Day))
        {
            var one = new IcsComponent("VEVENT");
            one.Set("UID", main.Get("UID")!.Value);
            one.Set("DTSTAMP", Utc(utcNow));
            one.Properties.Add((item.AllDay ? new IcsWhen(AgendaTime.Midnight(change.Day), IcsForm.Date)
                : zones.FromLocal(change.Day.ToDateTime(TimeOnly.FromDateTime(item.Start)), start)).Property("RECURRENCE-ID"));
            one.SetText("SUMMARY", change.Title);
            one.SetText("DESCRIPTION", change.Detail);
            var like = change.AllDay ? new IcsWhen(default, IcsForm.Date) : start.Form == IcsForm.Date ? new IcsWhen(default, IcsForm.Floating) : start;
            one.Properties.Add(zones.FromLocal(change.Start, like).Property("DTSTART"));
            one.Properties.Add((change.AllDay ? new IcsWhen(change.End.Date.AddDays(1), IcsForm.Date) : zones.FromLocal(change.End, like)).Property("DTEND"));
            if (change.Remind is { } remind)
            {
                var alarm = new IcsComponent("VALARM");
                alarm.Set("ACTION", "DISPLAY");
                alarm.SetText("DESCRIPTION", change.Title);
                alarm.Set("TRIGGER", Ics.Duration(-remind));
                one.Components.Add(alarm);
            }
            int at = calendar.Components.IndexOf(main);
            calendar.Components.Insert(at + 1, one);
        }
    }

    private static string RuleText(AgendaEvent item, IcsWhen start, IcsZones zones)
    {
        var text = item.Rule?.Text ?? item.Repeat switch
        {
            AgendaRepeat.Daily => "FREQ=DAILY",
            AgendaRepeat.Weekdays => "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR",
            AgendaRepeat.Weekly => "FREQ=WEEKLY",
            AgendaRepeat.Monthly => "FREQ=MONTHLY",
            _ => "FREQ=YEARLY"
        };
        if (item.Until is { } until)
        {
            // UNTIL has the form of DTSTART: a date, a time with no zone, or UTC for a zoned or UTC start (RFC 5545 §3.3.10).
            var last = until.ToDateTime(new TimeOnly(23, 59, 59));
            var value = start.Form switch
            {
                IcsForm.Date => new IcsWhen(AgendaTime.Midnight(until), IcsForm.Date),
                IcsForm.Floating => new IcsWhen(last, IcsForm.Floating),
                _ => new IcsWhen(zones.ToUtc(last), IcsForm.Utc)
            };
            text += ";UNTIL=" + value.Text;
        }
        return text;
    }

    private static void FillTodo(IcsComponent main, AgendaTodo item, IcsZones zones)
    {
        main.SetText("SUMMARY", item.Text);
        string field = main.Get("DUE") is not null || main.Get("DTSTART") is null ? "DUE" : "DTSTART";
        if (item.Day is not { } day) main.Remove(field);
        else
        {
            var old = IcsWhen.Of(main.Get(field));
            var when = old is { Form: not IcsForm.Date } timed
                ? zones.FromLocal(day.ToDateTime(TimeOnly.FromDateTime(zones.ToLocal(timed))), timed)
                : new IcsWhen(AgendaTime.Midnight(day), IcsForm.Date);
            Put(main, when.Property(field));
        }
        var status = main.Text("STATUS")?.Trim().ToUpperInvariant();
        if (item.Done)
        {
            main.Set("STATUS", "COMPLETED");
            var at = item.DoneAt ?? item.Created;
            if (at.Year > 1)
            {
                main.Set("COMPLETED", Utc(zones.ToUtc(at)));
                main.SetText(XDone, AgendaTime.Text(at));
            }
            if (main.Get("PERCENT-COMPLETE") is not null) main.Set("PERCENT-COMPLETE", "100");
        }
        else
        {
            if (status is null or "COMPLETED") main.Set("STATUS", "NEEDS-ACTION");
            main.Remove("COMPLETED");
            main.Remove(XDone);
            if (main.Get("PERCENT-COMPLETE") is not null) main.Set("PERCENT-COMPLETE", "0");
        }
        Common(main, item.Created, item.Source, item.Extra, zones);
    }

    private static void FillNote(IcsComponent main, AgendaFileItem item, IcsZones zones, IReadOnlyDictionary<string, byte[]>? carried)
    {
        var day = item.Day;
        var text = item.Note ?? "";
        var old = IcsWhen.Of(main.Get("DTSTART"));
        var when = old is { Form: not IcsForm.Date } timed
            ? zones.FromLocal(day.ToDateTime(TimeOnly.FromDateTime(zones.ToLocal(timed))), timed)
            : new IcsWhen(AgendaTime.Midnight(day), IcsForm.Date);
        Put(main, when.Property("DTSTART"));
        main.SetText("DESCRIPTION", string.IsNullOrWhiteSpace(text) ? null : text);
        // The pictures in the note's order, after the file's other properties; each from the file itself, the item or carried.
        // A picture whose bytes are nowhere is left out (it cannot be written).
        var kept = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var (_, bytes, _, _, _) in Pictures(main)) kept.TryAdd(AgendaPicture.KeyOf(bytes), bytes);
        main.Properties.RemoveAll(IsPicture);
        foreach (var picture in item.Pictures)
        {
            byte[]? bytes = kept.GetValueOrDefault(picture.Key) ?? item.Bytes?.GetValueOrDefault(picture.Key) ?? carried?.GetValueOrDefault(picture.Key);
            if (bytes is null) continue;
            var attach = new IcsProperty("ATTACH", Convert.ToBase64String(bytes));
            attach.SetParam("FMTTYPE", picture.Type).SetParam("ENCODING", "BASE64").SetParam("VALUE", "BINARY");
            if (picture.Line is { } line) attach.SetParam(XLine, line.ToString(CultureInfo.InvariantCulture));
            if (picture is { Line: not null, Column: { } column }) attach.SetParam(XColumn, column.ToString(CultureInfo.InvariantCulture));
            if (picture.Width is { } width) attach.SetParam(XWidth, Math.Round(width, 4).ToString("0.####", CultureInfo.InvariantCulture));
            main.Properties.Add(attach);
        }
    }

    private static void Common(IcsComponent main, DateTime created, AgendaSource? source, JsonObject? extra, IcsZones zones)
    {
        if (created.Year > 1)
        {
            main.SetText(XCreated, AgendaTime.Text(created));
            if (main.Get("CREATED") is null) main.Set("CREATED", Utc(zones.ToUtc(created)));
        }
        main.SetText(XNotice, source?.NoticeId);
        main.SetText(XApp, source is null || source.AppKey.Length == 0 ? null : source.AppKey);
        main.SetText(XAppName, source is null || source.AppName.Length == 0 ? null : source.AppName);
        main.SetText(XSender, source?.Sender);
        main.SetText(XIcon, source?.Icon);
        main.SetText(XExtra, extra is null ? null : extra.ToJsonString());
    }

    // ---- One file of everything: export and import ----

    // Every event, to-do and note in one VCALENDAR, for "导出" and for other calendar applications to import. picture gives the bytes
    // of a note's picture that is in the folder (read from its file); a picture whose bytes are not found is left out.
    public static string Export(AgendaData data, TimeZoneInfo local, DateTime utcNow, Func<DateOnly, AgendaPicture, byte[]?>? picture = null)
    {
        var all = new IcsComponent("VCALENDAR");
        all.Set("VERSION", "2.0");
        all.Set("PRODID", ProductId);
        long order = 0;
        IEnumerable<AgendaFileItem> items = [.. data.Events.Select(item => AgendaFileItem.Of(item, ++order)), .. data.Todos.Select(item => AgendaFileItem.Of(item, ++order)),
            .. data.Notes.Keys.Concat(data.NotePictures.Keys).Distinct().Order().Select(day => (Day: day, Note: data.Note(day)))
                .Where(pair => pair.Note is not null).Select(pair => AgendaFileItem.Of(pair.Day, pair.Note!) with { Bytes = ExportBytes(data, pair.Day, pair.Note!, picture) })];
        foreach (var item in items) all.Components.AddRange(Build(item, null, local, utcNow).Components);
        return Ics.Write(all);
    }

    private static Dictionary<string, byte[]> ExportBytes(AgendaData data, DateOnly day, AgendaNote note, Func<DateOnly, AgendaPicture, byte[]?>? picture)
    {
        var bytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var each in note.Pictures)
            if ((data.PictureBytes.GetValueOrDefault(each.Key) ?? picture?.Invoke(day, each)) is { } found) bytes.TryAdd(each.Key, found);
        return bytes;
    }

    // The events, to-dos and notes of an iCalendar file of any number of items (an export, a calendar saved by another
    // application). An item that cannot be read is left out; notes of one day are put together. Throws FormatException when the
    // text is not iCalendar at all.
    public static AgendaData Import(byte[] bytes, TimeZoneInfo local)
    {
        var data = new AgendaData();
        var calendars = Ics.Parse(bytes).Where(each => each.Name == "VCALENDAR").ToList();
        if (calendars.Count == 0) throw new FormatException("no VCALENDAR");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var calendar in calendars)
        {
            var timezones = calendar.Components.Where(each => each.Name == "VTIMEZONE").ToList();
            var groups = calendar.Components.Where(each => Kinds.Contains(each.Name))
                .GroupBy(each => each.Text("UID")?.Trim() is { Length: > 0 } uid ? uid : Guid.NewGuid().ToString("N"), StringComparer.Ordinal);
            foreach (var group in groups)
            {
                var one = new IcsComponent("VCALENDAR");
                one.Components.AddRange(timezones);
                one.Components.AddRange(group);
                AgendaFileItem? item;
                try { item = ReadCalendar(one, local, group.Key, keepBytes: true); }
                catch (FormatException) { continue; }
                if (item is null) continue;
                switch (item.Kind)
                {
                    case AgendaFileKind.Event when ids.Add(item.Event!.Id): data.Events.Add(item.Event); break;
                    case AgendaFileKind.Todo when ids.Add(item.Todo!.Id): data.Todos.Add(item.Todo); break;
                    case AgendaFileKind.Note:
                        if (!string.IsNullOrWhiteSpace(item.Note))
                            data.Notes[item.Day] = data.Notes.TryGetValue(item.Day, out var before) ? before.TrimEnd() + "\n" + item.Note.Trim() : item.Note;
                        if (item.Pictures.Count > 0)
                        {
                            var have = data.NotePictures.GetValueOrDefault(item.Day) ?? [];
                            data.NotePictures[item.Day] = [.. have, .. item.Pictures.Where(each => have.All(kept => kept.Key != each.Key))];
                            foreach (var (key, picture) in item.Bytes ?? new Dictionary<string, byte[]>()) data.PictureBytes.TryAdd(key, picture);
                        }
                        break;
                }
            }
        }
        return data;
    }
}
