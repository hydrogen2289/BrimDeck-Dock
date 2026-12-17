using System.Windows;
using System.Windows.Media;
using BrimDeck;
using BrimDeck.Core;

// PanelLook surface transparency publishing (4f976b06) and reload signature sensitivity to motion edits (286ce076, merged from ThemeLookChecks).
internal static class SurfaceGlassChecks
{
    public static void Run(Action<string, bool> check)
    {
        var resources = new ResourceDictionary();
        var look = new PanelLook(resources);
        var settings = new DeckSettings { PanelTheme = PanelThemes.Dark, ExpandedSurfaceTransparency = 40, CompactSurfaceTransparency = 80 };
        look.Use(settings);
        byte popup = look.ColorOf("popup").A, tooltip = look.ColorOf("tooltip").A;
        Color Published(string key) => ((SolidColorBrush)resources[key]).Color;
        bool at40 = Published("PanelPopup").A == (byte)Math.Round(popup * (1 - 40 / 100d))
            && Published("PanelToolTip").A == (byte)Math.Round(tooltip * (1 - 40 / 100d))
            && Published("PanelPopup").R == look.ColorOf("popup").R && Published("PanelPopup").B == look.ColorOf("popup").B
            && look.Glass("popup") == Hex(Published("PanelPopup"));
        settings.ExpandedSurfaceTransparency = 70; look.Use(settings);
        bool at70 = Published("PanelPopup").A == (byte)Math.Round(popup * (1 - 70 / 100d));
        settings.ExpandedSurfaceTransparency = 100; look.Use(settings);
        bool capped = Published("PanelPopup").A == (byte)Math.Round(popup * (1 - DeckSettings.MaxGlassTransparency / 100d));
        settings.ExpandedSurfaceTransparency = 0; settings.CompactSurfaceTransparency = 0; look.Use(settings);
        check("surface glass: popup/tooltip brushes and Glass follow the expanded transparency, stop at the glass limit and return to opaque at 0%",
            at40 && at70 && capped && Published("PanelPopup").A == popup && Published("PanelToolTip").A == tooltip && look.Glass("popup") == look.Hex("popup"));

        static string Signature(string json)
        {
            var info = new PanelThemeInfo("motion-look", PanelThemeKind.Custom, PanelThemes.Parse(json), "motion-look.json", null);
            return PanelLook.Signature(info, PanelThemes.Resolve(info));
        }
        const string Start = """{ "id": "motion-look", "motion": { "hover": "underline", "hoverStrength": 0.2, "pace": 1, "color": "accent", "secondary": "rim" } }""";
        string before = Signature(Start);
        string[] edits =
        [
            Start.Replace("\"underline\"", "\"lift\""),
            Start.Replace("0.2", "0.25"),
            Start.Replace("\"pace\": 1", "\"pace\": 1.4"),
            Start.Replace("\"accent\"", "\"#336699\""),
            Start.Replace("\"rim\"", "\"#996633\"")
        ];
        check("theme look: PanelLook.Signature is stable for unchanged files and changes when any motion field is edited",
            Signature(Start) == before && edits.All(edited => Signature(edited) != before));
    }

    private static string Hex(Color c) => $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}";
}
