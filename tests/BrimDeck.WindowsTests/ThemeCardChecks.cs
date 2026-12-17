using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck;
using BrimDeck.Core;

// Panel theme preview cards (CompactStylePreview.Theme): shows theme surface, text and accent colors and distinguishes themes.
internal static class ThemeCardChecks
{
    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var inner in Walk(child)) yield return inner;
    }

    private static Color ColorOf(PanelPalette palette, string key) => ((SolidColorBrush)UI.Brush(palette[key].ToString())).Color;

    private static List<Color> Bars(FrameworkElement card)
        => [.. Walk(card).OfType<Border>().Where(b => b is not IslandBorder && b.Height is > 0 and <= 8 && b.Background is SolidColorBrush)
            .Select(b => ((SolidColorBrush)b.Background).Color)];

    public static void Run(Action<string, bool> check)
    {
        var palette = PanelThemes.Resolve(PanelThemes.BuiltIn("github-light")!);
        var card = CompactStylePreview.Theme(palette);
        var bars = Bars(card);
        var corners = Walk(card).OfType<IslandBorder>().Where(b => b.Child is Grid g && g.Children.OfType<Border>().Any());
        var dark = PanelThemes.Resolve(PanelThemes.BuiltIn(PanelThemes.Dark)!);
        var dracula = PanelThemes.Resolve(PanelThemes.BuiltIn("dracula")!);
        check("Theme preview card displays its theme's surface, text and accent colors and distinguishes different themes",
            new[] { "textPrimary", "textSecondary", "accent" }.All(key => bars.Contains(ColorOf(palette, key)))
            && corners.SingleOrDefault()?.Background is SolidColorBrush surface && surface.Color == ColorOf(palette, "surface")
            && !Bars(CompactStylePreview.Theme(dark)).SequenceEqual(Bars(CompactStylePreview.Theme(dracula))));
    }
}
