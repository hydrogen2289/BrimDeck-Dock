namespace BrimDeck.Core;

// The pages of the open panel, in one place: their order in the page switch, whether each is shown, the size each asks for,
// and which page the panel falls back to. The panel and the settings window ask here instead of comparing pages themselves.
public static class DeckPages
{
    // The page switch, left to right, until the order is changed in the settings (DeckSettings.PageOrder). The clipboard comes
    // before the devices, as their groups do in the settings' list; the recent notices and the planner come last.
    public static readonly IReadOnlyList<DeckPage> Order = [DeckPage.Usage, DeckPage.Music, DeckPage.Monitor, DeckPage.Clipboard, DeckPage.Devices, DeckPage.Weather, DeckPage.Notices, DeckPage.Agenda];
    // Each known page once, in the saved order; a page missing from the file takes its default place after the others.
    public static List<DeckPage> Normalize(IEnumerable<DeckPage>? order) => [.. (order ?? []).Where(page => Enum.IsDefined(page)).Concat(Order).Distinct()];

    // The notices page shows while the profile's switch for it is on.
    public static bool Shown(DeckSettings settings, DeckPage page) => page switch
    {
        DeckPage.Usage => settings.UsagePage, DeckPage.Music => settings.MusicPage, DeckPage.Monitor => settings.MonitorPage, DeckPage.Devices => settings.DevicesPage,
        DeckPage.Weather => settings.WeatherPage, DeckPage.Clipboard => settings.ClipboardPage, DeckPage.Notices => settings.NoticesPage, DeckPage.Agenda => settings.AgendaPage, _ => false
    };

    public static IReadOnlyList<DeckPage> Visible(DeckSettings settings) => settings.PageOrder.Where(page => Shown(settings, page)).ToList();

    public static DeckPage FirstVisible(DeckSettings settings)
    {
        foreach (var page in settings.PageOrder)
            if (Shown(settings, page)) return page;
        return DeckPage.Usage;
    }

    // The page shown when wanted is asked for: wanted while it is shown, otherwise the first shown page in switch order.
    // With every page switched off it is the usage page, which then says that it is off.
    public static DeckPage Resolve(DeckSettings settings, DeckPage wanted)
        => Shown(settings, wanted) ? wanted : FirstVisible(settings);

    // The page the panel opens on; null keeps the last viewed page. Hover follows the part under the pointer, which the panel
    // itself finds (MainWindow.Hover.cs), and keeps the last viewed page elsewhere.
    public static DeckPage? Opening(DefaultDeckPage choice) => choice switch
    {
        DefaultDeckPage.Usage => DeckPage.Usage, DefaultDeckPage.Music => DeckPage.Music, DefaultDeckPage.Monitor => DeckPage.Monitor, DefaultDeckPage.Devices => DeckPage.Devices,
        DefaultDeckPage.Weather => DeckPage.Weather, DefaultDeckPage.Clipboard => DeckPage.Clipboard, DefaultDeckPage.Notices => DeckPage.Notices, DefaultDeckPage.Agenda => DeckPage.Agenda, _ => null
    };

    // Every page's size lies within these; the usage page is also at least as wide as its columns need (MinimumWidth).
    // Sizes are before the scale (PanelScales): drawn at 150 %, a page of the largest size is 1800 x 600 DIP.
    public const double MinWidth = 440, MaxWidth = 1200, MinHeight = 140, MaxHeight = 400;
    // The widest a page can be on a monitor with this work area: drawn at the scale, the work area's width less 12 DIP each side.
    public static double MaxWidthOn(double workWidth, double scale = 1) => Math.Max(MinWidth, Math.Min(MaxWidth, Math.Floor((workWidth - 24) / scale)));

    public static (double MinWidth, double MaxWidth, double MinHeight, double MaxHeight) Limits(DeckSettings settings, DeckPage page)
        => (page == DeckPage.Usage ? Math.Max(MinWidth, settings.MinimumWidth) : MinWidth, MaxWidth, MinHeight, MaxHeight);

    // Sets a page's size, as dragging an edge of the open panel does; the values are kept within the page's limits.
    public static void SetSize(DeckSettings settings, DeckPage page, double width, double height)
    {
        var (minWidth, maxWidth, minHeight, maxHeight) = Limits(settings, page);
        width = Math.Clamp(width, minWidth, Math.Max(minWidth, maxWidth)); height = Math.Clamp(height, minHeight, maxHeight);
        switch (page)
        {
            case DeckPage.Weather:
                if (settings.Weather.Style == WeatherViewStyle.DotMatrix) { settings.WeatherDotWidth = width; settings.WeatherDotHeight = height; }
                else { settings.WeatherWidth = width; settings.WeatherHeight = height; }
                break;
            case DeckPage.Music: settings.MusicWidth = width; settings.MusicHeight = height; break;
            case DeckPage.Monitor: settings.MonitorWidth = width; settings.MonitorHeight = height; break;
            case DeckPage.Devices: settings.DevicesWidth = width; settings.DevicesHeight = height; break;
            case DeckPage.Clipboard: settings.ClipboardWidth = width; settings.ClipboardHeight = height; break;
            case DeckPage.Notices: settings.NoticesWidth = width; settings.NoticesHeight = height; break;
            case DeckPage.Agenda: settings.AgendaWidth = width; settings.AgendaHeight = height; break;
            default: settings.Width = width; settings.Height = height; break;
        }
    }

    public static (double Width, double Height) Size(DeckSettings settings, DeckPage page) => page switch
    {
        DeckPage.Weather => settings.Weather.Style == WeatherViewStyle.DotMatrix
            ? (settings.WeatherDotWidth, settings.WeatherDotHeight)
            : (settings.WeatherWidth, settings.WeatherHeight),
        DeckPage.Music => (settings.MusicWidth, settings.MusicHeight),
        DeckPage.Monitor => (settings.MonitorWidth, settings.MonitorHeight),
        DeckPage.Devices => (settings.DevicesWidth, settings.DevicesHeight),
        DeckPage.Clipboard => (settings.ClipboardWidth, settings.ClipboardHeight),
        DeckPage.Notices => (settings.NoticesWidth, settings.NoticesHeight),
        DeckPage.Agenda => (settings.AgendaWidth, settings.AgendaHeight),
        _ => (Math.Max(settings.Width, settings.MinimumWidth), settings.Height)
    };

    // The largest width and height among the shown pages (the usage page when none is): the window holds any of them, so
    // switching pages never resizes the window itself.
    public static (double Width, double Height) Largest(DeckSettings settings)
    {
        (double Width, double Height)? largest = null;
        foreach (var page in settings.PageOrder)
        {
            if (!Shown(settings, page)) continue;
            var size = Size(settings, page);
            largest = largest is { } previous ? (Math.Max(previous.Width, size.Width), Math.Max(previous.Height, size.Height)) : size;
        }
        return largest ?? Size(settings, DeckPage.Usage);
    }
}

// The scale BrimDeck is drawn at (DeckSettings.PanelScale), in percent: one of Choices; any other value is the default.
public static class PanelScales
{
    public const int Default = 100;
    public static readonly IReadOnlyList<int> Choices = [100, 150];
    public static int Fit(int percent) => Choices.Contains(percent) ? percent : Default;
    public static double Factor(DeckSettings settings) => Fit(settings.PanelScale) / 100d;
}
