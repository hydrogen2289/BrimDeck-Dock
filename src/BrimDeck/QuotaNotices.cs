using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// A quota that rose to its warning or critical level (QuotaLevels), as a level-1 notice of BrimDeck's own: shown once across the
// island with the other notices, and listed on the notices page. It shows a ring of the quota's share in the application's color in
// place of an icon (IslandMark, PagePlate).
internal static class QuotaNotices
{
    public static readonly string AppKey = NoticeKeys.Internal("usage");
    private const string Prefix = "quota:";

    // The notice of a rise. label: the quota's name as the panel shows it ("5 小时"). The words say what is left or what is used, as
    // the rings do (DeckSettings.QuotaRingRemaining), and the reset as a time of day: the notice stays in the list, where "in 2 hours"
    // would soon be wrong.
    public static NoticeInput Input(QuotaLevels.Rise rise, string label, DeckSettings settings)
    {
        var entry = rise.Entry;
        double used = Math.Clamp(rise.Used, 0, 100);
        string share = settings.QuotaRingRemaining
            ? Loc.T($"{label} 剩余 {100 - used:0}%", $"{label} {100 - used:0}% left")
            : Loc.T($"{label} 已用 {used:0}%", $"{label} {used:0}% used");
        string reset = Reset(rise.Metric.ResetAt);
        var now = DateTimeOffset.Now;
        return new NoticeInput
        {
            Origin = NoticeOrigin.Internal, AppKey = AppKey, AppName = Loc.T("AI 用量", "AI usage"),
            InstanceKey = $"usage:{entry.InstanceId:N}:{rise.Metric.Id}:{now.ToUnixTimeMilliseconds()}",
            IconRef = Prefix + entry.InstanceId.ToString("N") + ":" + used.ToString("0", System.Globalization.CultureInfo.InvariantCulture),
            Title = entry.Name, Body = reset.Length > 0 ? share + " · " + reset : share,
            Category = NoticeCategory.Warning, Level = NoticeLevel.Plain, CreatedAt = now
        };
    }

    // "14:30 重置", or with the date when it is not today.
    private static string Reset(DateTimeOffset? at)
    {
        if (at is not { } time) return "";
        var local = time.ToLocalTime();
        string when = local.Date == DateTime.Today ? local.ToString("HH:mm", Loc.Culture) : local.ToString("MM-dd HH:mm", Loc.Culture);
        return Loc.T(when + " 重置", "resets " + when);
    }

    // The application's row and the used share a quota notice names; false for any other notice.
    private static bool Read(Notice notice, out Guid instance, out double used)
    {
        instance = Guid.Empty; used = 0;
        if (notice.Origin != NoticeOrigin.Internal || notice.AppKey != AppKey || notice.IconRef is not { } iconRef || !iconRef.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = iconRef[Prefix.Length..].Split(':');
        return parts.Length == 2 && Guid.TryParseExact(parts[0], "N", out instance)
            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out used);
    }

    // The ring: the share as the rings show it now (used or left), in the application's color; the accent for a row since removed.
    // thickness: the stroke's share of the ring's size, at least 1.5 DIP.
    private static Grid? Ring(Notice notice, DeckSettings settings, PanelLook look, double size, double thickness)
    {
        if (!Read(notice, out var instance, out double used)) return null;
        var entry = settings.Apps.FirstOrDefault(app => app.InstanceId == instance);
        double share = settings.QuotaRingRemaining ? 100 - used : used;
        return UI.Ring(share, entry is null ? look.Hex("accent") : look.QuotaTheme(entry), size, Math.Max(1.5, size * thickness), look: look);
    }

    // On the island: the ring alone, centred in the icon's box, at the size and stroke the collapsed quota alert had (14 and 2.2 DIP
    // in a 20 DIP box at the default height). Its box is the icon's, so the ring's middle is the box's.
    public static FrameworkElement? IslandMark(Notice notice, DeckSettings settings, PanelLook look, double size)
    {
        if (Ring(notice, settings, look, Math.Round(size * .7), .157) is not { } ring) return null;
        ring.HorizontalAlignment = HorizontalAlignment.Center; ring.VerticalAlignment = VerticalAlignment.Center;
        return new Grid { Width = size, Height = size, Children = { ring } };
    }


    // On the notices page: the ring on a plate tinted with its color, as an application without an icon shows its letter
    // (NoticeLetter.Plate).
    public static FrameworkElement? PagePlate(Notice notice, DeckSettings settings, PanelLook look, double size)
    {
        if (Ring(notice, settings, look, Math.Round(size * .6), .12) is not { } ring) return null;
        var entry = Read(notice, out var instance, out _) ? settings.Apps.FirstOrDefault(app => app.InstanceId == instance) : null;
        var color = (Color)ColorConverter.ConvertFromString(entry is null ? look.Hex("accent") : look.QuotaTheme(entry));
        var (bg, border) = NoticeLetter.TintBrushes(color);
        var plate = new Grid { Width = size, Height = size };
        plate.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(Math.Round(size * .28)),
            Background = bg,
            BorderBrush = border,
            BorderThickness = new Thickness(size >= 40 ? 1 : 0)
        });
        ring.HorizontalAlignment = HorizontalAlignment.Center; ring.VerticalAlignment = VerticalAlignment.Center;
        plate.Children.Add(ring);
        return plate;
    }
}
