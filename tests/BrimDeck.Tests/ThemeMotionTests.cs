using BrimDeck.Core;

// Theme hover-mark motion configuration, validation warnings, color resolution, gating,
// and visible control shape resolution (merged from InteractionFxTests).
internal static class ThemeMotionTests
{
    internal static void Run(Action<string, bool> check)
    {
        static PanelPalette Palette(string id) => PanelThemes.Resolve(PanelThemes.BuiltIn(id)!);
        static PanelPalette Custom(string json) => PanelThemes.Build("custom", PanelThemes.Parse(json));
        const string Day = "\"motion\": { \"hover\": \"underline\", \"hoverStrength\": 0.24, \"pace\": 0.75, \"color\": \"accent\", \"secondary\": \"#8B949E\" }";
        var own = Custom("{ " + Day + " }").Motion;
        static string WithNight(string motion) => "{ \"id\": \"t\", " + Day + ", \"night\": { \"motion\": " + motion + " } }";
        static ThemeMotion Night(string motion) => PanelThemes.Build("t", PanelThemes.Parse(WithNight(motion)), night: true).Motion;

        check("Built-in themes default to no hover mark; custom themes apply configured motion",
            PanelThemes.BuiltIns.All(theme => Enum.GetValues<DaylightLook>().All(look => PanelThemes.Resolve(theme, look).Motion == ThemeMotion.Default))
            && !ThemeMotion.Default.AnyInteraction
            && own is { Hover: HoverFx.Underline, HoverStrength: .24, Pace: .75, Color: "accent", Secondary: "#8B949E", AnyInteraction: true });

        var child = Night("""{ "hover": "reveal" }""");
        check("Motion inherits field-by-field from day/base, ignores unknown future fields and null sections, and falls back from unknown hover names",
            Custom("""{ "base": "dark", "colors": { "accent": "#FF0000" } }""").Motion == ThemeMotion.Default
            && child is { Hover: HoverFx.Reveal, Pace: .75, Secondary: "#8B949E" } && child.HoverStrength == own.HoverStrength
            && Custom("""{ "motion": { "hover": "brackets", "hoverStrength": 0.2 } }""").Motion.Hover == HoverFx.None
            && Custom("""{ "motion": { "hover": "reveal", "press": "sink", "focus": "ring", "particles": "dust" } }""").Motion.Hover == HoverFx.Reveal
            && Night("null") == own && Custom("""{ "base": "github-dark", "motion": null }""").Motion == ThemeMotion.Default);

        var nightSource = PanelThemes.Parse("""{ "base": "github-dark", "night": { "motion": { "hover": "reveal", "hoverStrength": 0.2 } } }""");
        var nightCopy = PanelThemes.Parse(PanelThemes.FillTemplate("copy", Palette("github-dark"), "github-dark", nightSource));
        var daySource = PanelThemes.Parse("""{ "id": "own", "motion": { "hover": "lift", "hoverStrength": 0.2, "pace": 1.3, "color": "#336699", "secondary": "rim" } }""");
        var dayStart = PanelThemes.Build("own", daySource);
        var copyFolder = Directory.CreateTempSubdirectory("brimdeck-motion-copy").FullName;
        try
        {
            var ownInfo = new PanelThemeInfo("own", PanelThemeKind.Custom, daySource, Path.Combine(copyFolder, "own.json"), null);
            var draft = new PanelThemeDraft("own"); draft.SetColor(daySource, "accent", ThemeColor.Parse("#FF8800"));
            var saved = PanelThemes.Parse(File.ReadAllText(PanelThemes.SaveDraftAsNew(copyFolder, ownInfo, draft)));
            check("Copying and saving drafts preserve both day and night motion sections",
                nightCopy.Night?.Motion is { Hover: "reveal", HoverStrength: .2 } && PanelThemes.Build("c", nightCopy, night: true).Motion.Hover == HoverFx.Reveal
                && PanelThemes.Build("saved", saved).Motion == dayStart.Motion);
        }
        finally { Directory.Delete(copyFolder, true); }

        string Problem(string json)
        {
            var folder = Directory.CreateTempSubdirectory("brimdeck-motion").FullName;
            try { File.WriteAllText(Path.Combine(folder, "t.json"), json); return PanelThemes.LoadFolder(folder).Single().Error ?? ""; }
            finally { Directory.Delete(folder, true); }
        }
        const string NightWrong = """{ "id": "t", "motion": { "hover": "lift", "hoverStrength": 0.2 }, "night": { "motion": { "hover": "confetti", "hoverStrength": "strong", "pace": 1.4 } } }""";
        var nightWrong = PanelThemes.Parse(NightWrong);
        check("Invalid motion values or non-object sections produce warnings without failing the file and fall back per field",
            Problem("""{ "id": "t", "motion": { "hover": "confetti" } }""") == "" && PanelThemes.Warnings(PanelThemes.Parse("""{ "id": "t", "motion": { "hover": "confetti" } }""")).Single().Contains("confetti")
            && Night("\"fast\"") == own && Problem("""{ "id": "t", "motion": 3 }""") == "" && PanelThemes.Warnings(PanelThemes.Parse("""{ "motion": [1] }""")).Count == 1
            && Problem(NightWrong) == "" && PanelThemes.Build("t", nightWrong).Motion is { Hover: HoverFx.Lift, HoverStrength: .2, Pace: 1 }
            && PanelThemes.Build("t", nightWrong, night: true).Motion is { Hover: HoverFx.Lift, HoverStrength: .2, Pace: 1.4 }
            && PanelThemes.Warnings(nightWrong).Count == 2);

        var dark = Palette("dark");
        var reveal = ThemeMotion.Default with { Hover = HoverFx.Reveal };
        check("Motion color resolves keys/hex with graphic contrast, and MotionGate requires animations and active strength",
            ThemeMotion.ResolveColor(dark, "accent") == ThemeMotion.ResolveColor(dark, "ACCENT")
            && ThemeMotion.ResolveColor(dark, "no-such-key") == ThemeMotion.ResolveColor(dark, "accent")
            && ThemeMotion.ResolveColor(dark, "#FFFFFF").R == 255
            && ThemeMotion.ResolveColor(dark, "#101010").MinimumContrast([dark.Surface]) >= PanelThemes.GraphicContrast
            && MotionGate.Interaction(true, reveal) && !MotionGate.Interaction(false, reveal)
            && !MotionGate.Interaction(true, ThemeMotion.Default) && !MotionGate.Interaction(true, reveal with { HoverStrength = 0 }));

        // Hover-mark shape resolution, DPI snapping and viewport clipping (merged from InteractionFxTests).
        static DipRect R(double x, double y, double w, double h) => new(x, y, w, h);
        static bool Near(DipRect a, DipRect b, double e = .01) => Math.Abs(a.X - b.X) < e && Math.Abs(a.Y - b.Y) < e && Math.Abs(a.Width - b.Width) < e && Math.Abs(a.Height - b.Height) < e;
        var glyphButton = new FxNode
        {
            Kind = FxNodeKind.Border, Box = R(0, 0, 32, 28), HasBackground = true, Children =
            {
                new FxNode { Kind = FxNodeKind.Container, Box = R(4, 2, 24, 24), Children =
                {
                    new FxNode { Kind = FxNodeKind.Ink, Box = R(7, 5, 18, 18), Ink = R(8.5, 6.5, 15, 15), Paints = true },
                    new FxNode { Kind = FxNodeKind.Ink, Box = R(4, 2, 24, 24), Paints = true, Visible = false }
                } }
            }
        };
        var iconButton = new FxNode
        {
            Kind = FxNodeKind.Container, Box = R(0, 0, 28, 24), Children =
            {
                new FxNode { Name = "HoverLayer", Kind = FxNodeKind.Border, Box = R(0, 0, 28, 24), Radius = 5, HasBackground = true, Element = "hover" },
                new FxNode { Name = "Chrome", Kind = FxNodeKind.Border, Box = R(0, 0, 28, 24), Radius = 5, HasBackground = true,
                    Children = { new FxNode { Kind = FxNodeKind.Ink, Box = R(6, 4, 16, 16), Paints = true } } }
            }
        };
        var hiddenHover = new FxNode
        {
            Kind = FxNodeKind.Container, Box = R(0, 0, 28, 24), Children =
            {
                new FxNode { Name = "HoverLayer", Kind = FxNodeKind.Border, Box = R(0, 0, 28, 24), Radius = 5, Visible = false },
                new FxNode { Kind = FxNodeKind.Ink, Box = R(6, 4, 16, 16), Paints = true }
            }
        };
        var glyph = FxShapes.Resolve(glyphButton, R(0, 0, 32, 28));
        var icon = FxShapes.Resolve(iconButton, R(0, 0, 28, 24));
        check("FxShapes targets visible HoverLayer or Ink bounds and returns empty when nothing paints",
            glyph.Source == FxShapeSource.Ink && glyph.Bounds.Width < glyphButton.Box.Width
            && icon is { Source: FxShapeSource.HoverLayer, Radius: 5, Element: "hover" } && Near(icon.Bounds, R(0, 0, 28, 24))
            && FxShapes.Resolve(hiddenHover, R(0, 0, 28, 24)).Source == FxShapeSource.Ink
            && FxShapes.Resolve(new FxNode { Kind = FxNodeKind.Container, Box = R(0, 0, 20, 20) }, R(0, 0, 20, 20)).IsEmpty);

        var half = FxShapes.Snap(R(6, 0, 36, 36), 1.75, 1.75);
        check("FxShapes preserves device-pixel width on fractional DPI and clips to viewport",
            Math.Abs(half.Width * 1.75 - 63) < 1e-9 && Math.Abs(half.Height * 1.75 - 63) < 1e-9
            && Near(FxShapes.Clip(R(0, 90, 50, 20), R(0, 0, 100, 100)), R(0, 90, 50, 10))
            && FxShapes.Clip(R(0, 120, 50, 20), R(0, 0, 100, 100)).Width == 0);
    }
}
