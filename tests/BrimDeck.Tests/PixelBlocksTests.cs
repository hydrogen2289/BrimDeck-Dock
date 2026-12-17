using BrimDeck.Core;

// The pixel blocks theme and its pixel-art effects: texture contrast stops, clamping/inheritance,
// template/editor preservation, pixel clock normalization, and device-pixel stepped outlines.
internal static class PixelBlocksTests
{
    internal static void Run(string root, Action<string, bool> check)
    {
        var pixelTheme = PanelThemes.BuiltIn(PanelThemes.PixelBlocks)!;
        var pixel = PanelThemes.Resolve(pixelTheme);
        var lightSquare = ThemeColor.Parse("#FFFFFF").WithAlpha((byte)Math.Round(255 * .05)).Over(pixel.Surface);
        var darkSquare = ThemeColor.Black.WithAlpha((byte)Math.Round(255 * .05)).Over(pixel.Surface);
        var grain = PanelThemes.Build("grain", new PanelThemeFile { Colors = new() { ["surface"] = "#3A3A3A", ["textTertiary"] = "#B8B8B8" }, Effects = new() { Pixel = 2, Texture = .12 } });
        var plain = PanelThemes.Build("plain", new PanelThemeFile { Colors = new() { ["surface"] = "#3A3A3A", ["textTertiary"] = "#B8B8B8" } });
        check("Texture grain squares act as contrast surfaces and adjust faint text over grain",
            pixel.SurfaceStops.Count == 3 && pixel.SurfaceStops.Contains(lightSquare) && pixel.SurfaceStops.Contains(darkSquare)
            && PanelThemes.Tokens.Where(token => token.Against is PanelThemeBackdrop.Surface or PanelThemeBackdrop.SurfaceAndPopup)
                .All(token => pixel[token.Key].MinimumContrast(pixel.SurfaceStops) >= token.Minimum - .001)
            && plain.Adjustments.All(a => a.Key != "textTertiary")
            && grain["textTertiary"].MinimumContrast(grain.SurfaceStops) >= PanelThemes.TextContrast - .001 && grain.Adjustments.Any(a => a.Key == "textTertiary"));

        PanelThemeEffectValues PixelEffects(double? size, double? texture) => PanelThemes.Build("p", new PanelThemeFile { Effects = new() { Pixel = size, Texture = texture } }).Effects;
        var inheritsPixel = PanelThemes.Build("child", new PanelThemeFile { Base = PanelThemes.PixelBlocks, Effects = new() { Texture = 0 } });
        check("Pixel size and texture clamp cleanly, require pixel art for texture, and inherit from base",
            PixelEffects(2.5, null).Pixel == 3 && PixelEffects(1.4, null).Pixel == 1 && PixelEffects(9, null).Pixel == 4
            && PixelEffects(-1, null).Pixel == 0 && PixelEffects(double.NaN, null).Pixel == 0
            && PixelEffects(2, .5).Texture == .12 && PixelEffects(2, -1).Texture == 0 && PixelEffects(0, .05).Texture == 0
            && !PanelThemes.Build("t", new PanelThemeFile { Effects = new() { Texture = .05 } }).HasOverlay
            && inheritsPixel.Effects.Pixel == 2 && inheritsPixel.Effects.Texture == 0 && inheritsPixel.SurfaceStops.Count == 1);

        var pixelCopy = PanelThemes.Build("copy", PanelThemes.Parse(PanelThemes.FillTemplate("copy", pixel, PanelThemes.PixelBlocks)));
        var pixelDraft = new PanelThemeDraft(pixelTheme.Id); pixelDraft.SetEffect(pixelTheme.File, "rimWidth", 3);
        var pixelSaved = PanelThemes.SaveDraftAsNew(Path.Combine(root, "pixel-draft"), pixelTheme, pixelDraft);
        var pixelSavedPalette = PanelThemes.Resolve(PanelThemes.LoadFolder(Path.Combine(root, "pixel-draft")).Single(theme => theme.Path == pixelSaved));
        check("Template copy and editor draft save preserve pixel size, texture, rim gradient and pixel clock",
            pixelCopy.Effects.Pixel == 2 && pixelCopy.Effects.Texture == .05 && pixelCopy.Clock is { Style: "pixel" } && pixelCopy.Adjustments.Count == 0
            && pixelSavedPalette.Effects is { Pixel: 2, Texture: .05, RimWidth: 3 } && pixelSavedPalette.Effects.RimGradient.SequenceEqual(pixel.Effects.RimGradient));

        var pixelClockSettings = new DeckSettings { ClockStyle = ClockStyle.Pixel }; pixelClockSettings.Normalize();
        var beyondClockSettings = new DeckSettings { ClockStyle = (ClockStyle)((int)Enum.GetValues<ClockStyle>().Max() + 1) }; beyondClockSettings.Normalize();
        check("Settings keep ClockStyle.Pixel and reset out-of-range styles to Minimal",
            pixelClockSettings.ClockStyle == ClockStyle.Pixel && beyondClockSettings.ClockStyle == ClockStyle.Minimal);

        check("PixelStairs.Step rounds to whole device pixels (>=1) and handles invalid inputs",
            PixelStairs.Step(2, 1) == 2 && PixelStairs.Step(2, 1.25) == 3 / 1.25 && PixelStairs.Step(2, 1.75) == 4 / 1.75
            && PixelStairs.Step(.1, 1) == 1 && PixelStairs.Step(0, 1.5) == 0 && PixelStairs.Step(double.NaN, 1) == 0 && PixelStairs.Step(2, 0) == 2);

        bool whole = true, square = true, mirrored = true, stepped = true;
        foreach (var dpi in new[] { 1, 1.25, 1.5, 1.75 })
            foreach (var (w, h, topRadius, bottomRadius) in new[] { (200.0, 32.0, 0.0, 12.0), (160.0, 32.0, 16.0, 16.0), (236.0, 36.0, 0.0, 10.0) })
            {
                var step = PixelStairs.Step(2, dpi);
                var stairs = PixelStairs.Build(RoundedEdges(w, h, topRadius, bottomRadius), 0, 0, w, h, Math.Max(topRadius, bottomRadius), step);
                stepped &= stairs.Count > 4;
                for (int i = 0; i < stairs.Count; i++)
                {
                    var (a, b) = (stairs[i], stairs[(i + 1) % stairs.Count]);
                    square &= Math.Abs(a.X - b.X) < 1e-9 || Math.Abs(a.Y - b.Y) < 1e-9;
                    whole &= Math.Abs(a.X * dpi - Math.Round(a.X * dpi)) < 1e-6 && Math.Abs(a.Y * dpi - Math.Round(a.Y * dpi)) < 1e-6;
                }
                var points = stairs.Select(p => (Math.Round(p.X, 6), Math.Round(p.Y, 6))).ToHashSet();
                mirrored &= stairs.All(p => points.Contains((Math.Round(w - p.X, 6), Math.Round(p.Y, 6))));
                if (topRadius == bottomRadius) mirrored &= stairs.All(p => points.Contains((Math.Round(p.X, 6), Math.Round(h - p.Y, 6))));
            }
        check("Stepped outlines are orthogonal, symmetric, and aligned to whole device pixels across 100-175% DPI",
            stepped && square && whole && mirrored);
    }

    private static List<((double X, double Y) A, (double X, double Y) B)> RoundedEdges(double w, double h, double topRadius, double bottomRadius)
    {
        var points = new List<(double X, double Y)>();
        void Arc(double cx, double cy, double r, double from)
        {
            for (int i = 0; i <= 32; i++)
            {
                double angle = (from + 90.0 * i / 32) * Math.PI / 180;
                points.Add((cx + r * Math.Cos(angle), cy + r * Math.Sin(angle)));
            }
        }
        Arc(topRadius, topRadius, topRadius, 180); Arc(w - topRadius, topRadius, topRadius, 270);
        Arc(w - bottomRadius, h - bottomRadius, bottomRadius, 0); Arc(bottomRadius, h - bottomRadius, bottomRadius, 90);
        return [.. points.Select((p, i) => (p, points[(i + 1) % points.Count]))];
    }
}
