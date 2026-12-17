using System.Globalization;
using System.Text;

namespace BrimDeck.Core.Agenda;

// iCalendar text (RFC 5545) as far as the planner needs it: content lines unfolded and split, components as a tree, and the tree
// written back with CRLF and lines folded at 75 octets without splitting a character. Properties keep their order, parameters
// and values as they were read, so whatever the planner does not understand is written back as it came.

public sealed class IcsProperty(string name, string value)
{
    // Upper case.
    public string Name { get; } = name.ToUpperInvariant();
    // The value as written in the file, still escaped (Ics.Unescape reads a TEXT value).
    public string Value { get; set; } = value;
    // Each parameter's name (upper case) and its value as written, quotes and commas included.
    public List<KeyValuePair<string, string>> Parameters { get; } = [];

    // The first value of a parameter, without its quotes; null when there is no such parameter.
    public string? Param(string name)
    {
        foreach (var (key, value) in Parameters)
            if (key == name) return Ics.FirstParamValue(value);
        return null;
    }

    public IcsProperty SetParam(string name, string? value)
    {
        int at = Parameters.FindIndex(pair => pair.Key == name);
        if (value is null) { if (at >= 0) Parameters.RemoveAt(at); return this; }
        var pair = KeyValuePair.Create(name, Ics.QuoteParam(value));
        if (at >= 0) Parameters[at] = pair; else Parameters.Add(pair);
        return this;
    }
}

public sealed class IcsComponent(string name)
{
    public string Name { get; } = name.ToUpperInvariant();
    public List<IcsProperty> Properties { get; } = [];
    public List<IcsComponent> Components { get; } = [];

    public IcsProperty? Get(string name) => Properties.Find(property => property.Name == name);
    public IEnumerable<IcsProperty> All(string name) => Properties.Where(property => property.Name == name);
    public string? Text(string name) => Get(name) is { } property ? Ics.Unescape(property.Value) : null;

    // Sets the one property of the name to value with no parameters, where it was or at the end; null removes every one of the name.
    public IcsProperty? Set(string name, string? value)
    {
        int at = Properties.FindIndex(property => property.Name == name);
        if (value is null) { Properties.RemoveAll(property => property.Name == name); return null; }
        var made = new IcsProperty(name, value);
        if (at < 0) { Properties.Add(made); return made; }
        Properties[at] = made;
        Properties.RemoveAll(property => property.Name == name && !ReferenceEquals(property, made));
        return made;
    }

    public IcsProperty? SetText(string name, string? text) => Set(name, text is null ? null : Ics.Escape(text));
    public void Remove(string name) => Properties.RemoveAll(property => property.Name == name);
}

public static class Ics
{
    // The components of the text: usually one VCALENDAR. Throws FormatException when the lines do not nest.
    public static List<IcsComponent> Parse(byte[] bytes)
    {
        var text = Unfold(bytes);
        var top = new List<IcsComponent>();
        var open = new Stack<IcsComponent>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            var property = Line(line) ?? throw new FormatException("not a content line");
            if (property.Name == "BEGIN")
            {
                var component = new IcsComponent(property.Value.Trim());
                if (open.TryPeek(out var parent)) parent.Components.Add(component); else top.Add(component);
                open.Push(component);
            }
            else if (property.Name == "END")
            {
                if (!open.TryPop(out var closed) || !string.Equals(closed.Name, property.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("END does not match");
            }
            else if (open.TryPeek(out var owner)) owner.Properties.Add(property);
            else throw new FormatException("property outside a component");
        }
        if (open.Count > 0) throw new FormatException("component not closed");
        return top;
    }

    // Removes the folds (CRLF or LF followed by a space or tab) before decoding, so a fold made in the middle of a character's
    // bytes still gives the character back (RFC 5545 §3.1).
    private static string Unfold(byte[] bytes)
    {
        int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var kept = new List<byte>(bytes.Length);
        for (int i = start; i < bytes.Length; i++)
        {
            byte b = bytes[i];
            if (b == (byte)'\r' && i + 2 < bytes.Length && bytes[i + 1] == (byte)'\n' && bytes[i + 2] is (byte)' ' or (byte)'\t') { i += 2; continue; }
            if (b == (byte)'\n' && i + 1 < bytes.Length && bytes[i + 1] is (byte)' ' or (byte)'\t') { i += 1; continue; }
            kept.Add(b);
        }
        return new UTF8Encoding(false, false).GetString(kept.ToArray());
    }

    // name *(";" param) ":" value; a parameter's value may be quoted and hold ";", ":" and ",".
    private static IcsProperty? Line(string line)
    {
        int i = 0;
        while (i < line.Length && line[i] is not (';' or ':')) i++;
        if (i == 0 || i >= line.Length) return null;
        var name = line[..i];
        var parameters = new List<KeyValuePair<string, string>>();
        while (i < line.Length && line[i] == ';')
        {
            int at = ++i;
            while (i < line.Length && line[i] is not ('=' or ';' or ':')) i++;
            if (i >= line.Length || line[i] != '=') return null;
            var key = line[at..i].ToUpperInvariant();
            int from = ++i;
            bool quoted = false;
            while (i < line.Length && (quoted || line[i] is not (';' or ':')))
            {
                if (line[i] == '"') quoted = !quoted;
                i++;
            }
            if (quoted || i >= line.Length) return null;
            parameters.Add(KeyValuePair.Create(key, line[from..i]));
        }
        if (i >= line.Length || line[i] != ':') return null;
        var property = new IcsProperty(name, line[(i + 1)..]);
        property.Parameters.AddRange(parameters);
        return property;
    }

    internal static string FirstParamValue(string raw)
    {
        if (raw.StartsWith('"'))
        {
            int end = raw.IndexOf('"', 1);
            return end < 0 ? raw[1..] : raw[1..end];
        }
        int comma = raw.IndexOf(',');
        return comma < 0 ? raw : raw[..comma];
    }

    internal static string QuoteParam(string value) => value.IndexOfAny([';', ':', ',']) >= 0 ? "\"" + value.Replace("\"", "") + "\"" : value;

    // Writes the components, lines ending in CRLF and folded at 75 octets.
    public static string Write(IEnumerable<IcsComponent> components)
    {
        var text = new StringBuilder();
        foreach (var component in components) Write(component, text);
        return text.ToString();
    }

    public static string Write(IcsComponent component) => Write([component]);

    private static void Write(IcsComponent component, StringBuilder text)
    {
        Fold("BEGIN:" + component.Name, text);
        foreach (var property in component.Properties)
        {
            var line = new StringBuilder(property.Name);
            foreach (var (key, value) in property.Parameters) line.Append(';').Append(key).Append('=').Append(value);
            line.Append(':').Append(property.Value);
            Fold(line.ToString(), text);
        }
        foreach (var child in component.Components) Write(child, text);
        Fold("END:" + component.Name, text);
    }

    // At most 75 octets a line, the leading space of a continuation counted; never in the middle of a character's bytes.
    private static void Fold(string line, StringBuilder text)
    {
        var bytes = Encoding.UTF8.GetBytes(line);
        int at = 0, limit = 75;
        while (bytes.Length - at > limit)
        {
            int cut = at + limit;
            while (cut > at && (bytes[cut] & 0xC0) == 0x80) cut--;
            if (at > 0) text.Append(' ');
            text.Append(Encoding.UTF8.GetString(bytes, at, cut - at)).Append("\r\n");
            at = cut;
            limit = 74;
        }
        if (at > 0) text.Append(' ');
        text.Append(Encoding.UTF8.GetString(bytes, at, bytes.Length - at)).Append("\r\n");
    }

    // TEXT values (RFC 5545 §3.3.11): backslash, semicolon, comma and line breaks are escaped.
    public static string Escape(string text)
    {
        var made = new StringBuilder(text.Length + 8);
        foreach (char c in text.Replace("\r\n", "\n").Replace('\r', '\n'))
            made.Append(c switch { '\\' => "\\\\", ';' => "\\;", ',' => "\\,", '\n' => "\\n", _ => c.ToString() });
        return made.ToString();
    }

    public static string Unescape(string value)
    {
        if (!value.Contains('\\')) return value;
        var made = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' && i + 1 < value.Length)
            {
                char next = value[++i];
                made.Append(next is 'n' or 'N' ? '\n' : next);
            }
            else made.Append(c);
        }
        return made.ToString();
    }

    // The values of a list property (EXDATE, CATEGORIES): split at the commas that are not escaped.
    public static IEnumerable<string> Values(string value)
    {
        int from = 0;
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\') { i++; continue; }
            if (value[i] == ',') { yield return value[from..i]; from = i + 1; }
        }
        yield return value[from..];
    }

    // ---- Durations (RFC 5545 §3.3.6) ----

    // A duration in whole minutes ("-PT15M" is -15, "P1D" is 1440); null when the text is not one.
    public static int? Minutes(string text)
    {
        text = text.Trim();
        int sign = 1, i = 0;
        if (i < text.Length && text[i] is '+' or '-') { if (text[i] == '-') sign = -1; i++; }
        if (i >= text.Length || text[i] != 'P') return null;
        i++;
        long seconds = 0;
        bool time = false, any = false;
        while (i < text.Length)
        {
            if (text[i] == 'T') { time = true; i++; continue; }
            int from = i;
            while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
            if (from == i || i >= text.Length || !long.TryParse(text[from..i], NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            seconds += (text[i], time) switch
            {
                ('W', false) => n * 7 * 86400,
                ('D', false) => n * 86400,
                ('H', true) => n * 3600,
                ('M', true) => n * 60,
                ('S', true) => n,
                _ => long.MinValue
            };
            if (seconds < 0) return null;
            any = true;
            i++;
        }
        if (!any || seconds / 60 > int.MaxValue) return null;
        return sign * (int)(seconds / 60);
    }

    // "-PT15M", "PT0M", "PT540M".
    public static string Duration(int minutes) => (minutes < 0 ? "-" : "") + "PT" + Math.Abs(minutes).ToString(CultureInfo.InvariantCulture) + "M";
}

// How a date or date-time is written: a date (all-day), a time with no zone (the reader's own wall time), a UTC time, or a
// time in a named zone (TZID).
public enum IcsForm { Date, Floating, Utc, Zoned }

// One DATE or DATE-TIME value: Wall is the value as written, Kind Unspecified; Zone is the TZID of a zoned one.
public readonly record struct IcsWhen(DateTime Wall, IcsForm Form, string? Zone = null)
{
    public static IcsWhen? Parse(string value, string? tzid = null, string? valueType = null)
    {
        value = value.Trim();
        if (value.Length == 8 || string.Equals(valueType, "DATE", StringComparison.OrdinalIgnoreCase))
            return DateTime.TryParseExact(value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                ? new IcsWhen(DateTime.SpecifyKind(day, DateTimeKind.Unspecified), IcsForm.Date) : null;
        bool utc = value.EndsWith('Z') || value.EndsWith('z');
        var body = utc ? value[..^1] : value;
        if (!DateTime.TryParseExact(body, ["yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return null;
        time = DateTime.SpecifyKind(time, DateTimeKind.Unspecified);
        if (utc) return new IcsWhen(time, IcsForm.Utc);
        return string.IsNullOrWhiteSpace(tzid) ? new IcsWhen(time, IcsForm.Floating) : new IcsWhen(time, IcsForm.Zoned, tzid);
    }

    public static IcsWhen? Of(IcsProperty? property)
        => property is null ? null : Parse(property.Value, property.Param("TZID"), property.Param("VALUE"));

    public string Text => Form switch
    {
        IcsForm.Date => Wall.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        IcsForm.Utc => Wall.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture) + "Z",
        _ => Wall.ToString("yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture)
    };

    // The property holding this value, with VALUE=DATE or TZID as its form needs.
    public IcsProperty Property(string name)
    {
        var property = new IcsProperty(name, Text);
        if (Form == IcsForm.Date) property.SetParam("VALUE", "DATE");
        if (Form == IcsForm.Zoned && Zone is not null) property.SetParam("TZID", Zone);
        return property;
    }
}

// Turns IcsWhen values into the wall time of the PC's zone and back. A TZID is looked for among the system's zones (Windows
// names and, from .NET 6, IANA names), then as the last part of a path ("/mozilla.org/…/Europe/Berlin"), then in the file's own
// VTIMEZONE when that keeps one offset all year. A zone not found is taken as the wall time it says.
public sealed class IcsZones(TimeZoneInfo local, IEnumerable<IcsComponent>? timezones = null)
{
    private readonly Dictionary<string, TimeZoneInfo?> _found = new(StringComparer.Ordinal);
    private readonly List<IcsComponent> _timezones = timezones?.ToList() ?? [];
    public TimeZoneInfo Local { get; } = local;

    public TimeZoneInfo? Find(string tzid)
    {
        if (_found.TryGetValue(tzid, out var known)) return known;
        var zone = System(tzid);
        if (zone is null && tzid.Contains('/'))
        {
            var parts = tzid.Trim('/').Split('/');
            for (int take = Math.Min(3, parts.Length); zone is null && take >= 2; take--) zone = System(string.Join('/', parts[^take..]));
        }
        zone ??= Fixed(tzid);
        _found[tzid] = zone;
        return zone;
    }

    private static TimeZoneInfo? System(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException) { return null; }
    }

    // A VTIMEZONE whose parts all have the same TZOFFSETTO is that offset all year.
    private TimeZoneInfo? Fixed(string tzid)
    {
        var timezone = _timezones.Find(each => each.Text("TZID") == tzid);
        if (timezone is null) return null;
        var offsets = timezone.Components.Select(part => part.Get("TZOFFSETTO")?.Value.Trim()).Distinct().ToList();
        if (offsets.Count != 1 || offsets[0] is not { } offset || Offset(offset) is not { } span) return null;
        try { return TimeZoneInfo.CreateCustomTimeZone(tzid, span, tzid, tzid); }
        catch (ArgumentException) { return null; }
    }

    private static TimeSpan? Offset(string text)
    {
        if (text.Length is not (5 or 7) || text[0] is not ('+' or '-')) return null;
        if (!int.TryParse(text[1..3], NumberStyles.None, CultureInfo.InvariantCulture, out var hours) || !int.TryParse(text[3..5], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)) return null;
        var span = new TimeSpan(hours, minutes, 0);
        return text[0] == '-' ? -span : span;
    }

    // The wall time here of a value; a date stays its date at 00:00.
    public DateTime ToLocal(IcsWhen when)
    {
        try
        {
            return when.Form switch
            {
                IcsForm.Utc => DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(when.Wall, DateTimeKind.Utc), Local), DateTimeKind.Unspecified),
                IcsForm.Zoned when when.Zone is not null && Find(when.Zone) is { } zone && zone.Id != Local.Id
                    => DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(when.Wall, zone, Local), DateTimeKind.Unspecified),
                _ => when.Wall
            };
        }
        catch (ArgumentException) { return when.Wall; }
    }

    // A wall time here written in the form of like: a date, a time with no zone, UTC, or in like's zone.
    public IcsWhen FromLocal(DateTime local, IcsWhen like) => FromLocal(local, like, retry: true);

    private IcsWhen FromLocal(DateTime local, IcsWhen like, bool retry)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        try
        {
            return like.Form switch
            {
                IcsForm.Date => new IcsWhen(local.Date, IcsForm.Date),
                IcsForm.Utc => new IcsWhen(DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, Local), DateTimeKind.Unspecified), IcsForm.Utc),
                IcsForm.Zoned when like.Zone is not null && Find(like.Zone) is { } zone && zone.Id != Local.Id
                    => new IcsWhen(DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(local, Local, zone), DateTimeKind.Unspecified), IcsForm.Zoned, like.Zone),
                _ => like with { Wall = local }
            };
        }
        // A wall time the clock skips (moving forward): written as the time an hour later.
        catch (ArgumentException) { return like.Form == IcsForm.Date || !retry ? like with { Wall = local } : FromLocal(local.AddHours(1), like, retry: false); }
    }

    public DateTime ToUtc(DateTime local)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        try { return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local, Local), DateTimeKind.Unspecified); }
        catch (ArgumentException) { return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeToUtc(local.AddHours(1), Local), DateTimeKind.Unspecified); }
    }
}
