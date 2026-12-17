namespace BrimDeck.Core.Notices;

// The glow in the application's color behind the focus column of the notices page, and in the weather's color behind the weather
// page's left column. A glow that fades evenly from its center is mostly in the darkest shades, which an ordinary LCD shows as the
// same black as the surface (its black is lit, and the room is reflected on it); a panel whose black is truly dark (OLED, miniLED)
// shows them. So the glow holds most of its strength across the inner half and fades over the outer part.
// On a light surface the same opacity shows far more than on a dark one, and a blue glow more than any other. There the glow may
// differ from the surface only so much (LightDifference, a distance in OKLab, which looks about the same for every color), and
// make it only so much bluer (LightBlue, on OKLab's blue-yellow axis): a blue glow is held down further, a purple one partly.
// The limits follow the surface's lightness, not the theme, so a theme the user made, or a dark theme whose surface the user
// made light, gets them too.
public static class NoticeGlow
{
    // The center's opacity (0 to 255): Bright where the text on the glow keeps 4.5:1, never less than Faint (the glow's earlier
    // strength, which every color may keep) unless a light surface holds it.
    public const byte Bright = 48, Faint = 36;

    // How different from a light surface the center may be, and how much bluer: the distance in OKLab, and the fall of OKLab's b
    // from the surface to the center.
    public const double LightDifference = .05, LightBlue = .012;

    // The surface lightness (OKLab) from which the limits begin, and from which they are whole. Between them the limits fall
    // smoothly from no limit at all, so a surface of middle lightness gets no sudden step.
    private const double LimitFrom = .55, LimitFull = .85;

    // The glow's shape: at each share of its radius, its opacity as a share of the center's.
    public static readonly IReadOnlyList<(double Offset, double Share)> Stops = [(0, 1), (.55, .68), (.85, .26), (1, 0)];

    // The text drawn on the glow, the faintest first: the category and where a notice came from, the application and its time.
    private static readonly string[] Inks = ["textTertiary", "textSecondary"];

    // The center's opacity for a glow of this color: the brightest from Faint to Bright under which every text on it keeps 4.5:1
    // on each stop of the surface, or Faint where even Faint does not (the text keeps the contrast it already had); then lowered
    // until it differs from no light stop of the surface, nor makes it bluer, by more than that stop's limits.
    public static byte Center(ThemeColor color, PanelPalette palette)
    {
        color = color.WithAlpha(255);
        byte center = Faint;
        for (int alpha = Bright; alpha > Faint; alpha--)
        {
            var glow = color.WithAlpha((byte)alpha);
            var grounds = palette.SurfaceStops.Select(stop => glow.Over(stop)).ToList();
            if (Inks.All(ink => palette[ink].MinimumContrast(grounds) >= PanelThemes.TextContrast - .001)) { center = (byte)alpha; break; }
        }
        var surfaces = palette.SurfaceStops.Select(stop => stop.Over(ThemeColor.Black)).ToList();
        while (center > 0 && surfaces.Any(ground =>
        {
            var glow = color.WithAlpha(center).Over(ground);
            double share = Share(ground);
            return ThemeColor.Difference(glow, ground) * share > LightDifference || Bluer(glow, ground) * share > LightBlue;
        })) center--;
        return center;
    }

    // How much bluer the first opaque color is than the second, on OKLab's blue-yellow axis.
    public static double Bluer(ThemeColor color, ThemeColor than) => than.Oklab.B - color.Oklab.B;

    // How much of the light limits holds on this opaque surface: none on a dark one, all on a light one. A limit divided by it
    // is the limit there.
    public static double Share(ThemeColor surface)
    {
        double t = Math.Clamp((surface.Oklab.L - LimitFrom) / (LimitFull - LimitFrom), 0, 1);
        return t * t * (3 - 2 * t);
    }
}
