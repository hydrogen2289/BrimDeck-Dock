using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;
using Fonts = BrimDeck.Fonts;

// Live interface font switching (Fonts.Use) across DynamicResource, code-assigned FontFamily, menus, tooltips,
// excluded roles (icons/mono/code/bundled), and IKeepsAppFonts windows.
internal static class FontFollowTests
{
    private sealed class OwnFontsWindow : Window, BrimDeck.IKeepsAppFonts { }

    public static void Run(Action<string, bool> check)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Fonts.Use("");
        Fonts.Publish(app.Resources);
        string[] preferred = ["Verdana", "Tahoma", "Arial", "Calibri"];
        string installed = preferred.FirstOrDefault(name => System.Windows.Media.Fonts.SystemFontFamilies.Any(f => f.FamilyNames.Values.Contains(name))) ?? "Arial";

        const string sentence = "Quota used 1,234 of 5,000 中文混排";
        var bound = new TextBlock { Text = sentence }; bound.SetResourceReference(TextBlock.FontFamilyProperty, "FontPanel");
        var once = new TextBlock { Text = sentence, FontFamily = Fonts.Panel };
        var label = new TextBlock { Text = "12:30", FontFamily = Fonts.Label };
        var text = new TextBlock { Text = sentence, FontFamily = Fonts.Text };
        var tipped = new TextBlock { Text = "hover", FontFamily = Fonts.Panel, ToolTip = new TextBlock { Text = "tip " + sentence, FontFamily = Fonts.Panel } };
        var item = new MenuItem { Header = "Quit", FontFamily = Fonts.Menu };
        var menued = new TextBlock { Text = "menu", ContextMenu = new ContextMenu { Items = { item } }, FontFamily = Fonts.Panel };
        var icon = new TextBlock { Text = "", FontFamily = Fonts.Icon };
        var iconOld = new TextBlock { Text = "", FontFamily = Fonts.IconMdl2 };
        var mono = new TextBlock { Text = "0123456789", FontFamily = Fonts.Mono };
        var code = new TextBox { Text = "var x = 1; // 注释", FontFamily = Fonts.Code };
        var bundled = new TextBlock { Text = "12:30", FontFamily = Fonts.Bundled("Orbitron") };
        var stack = new StackPanel();
        foreach (var child in new UIElement[] { bound, once, label, text, tipped, menued, icon, iconOld, mono, code, bundled }) stack.Children.Add(child);
        var main = new Window { Left = -20000, Top = -20000, Width = 520, Height = 520, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, FontFamily = Fonts.Panel, Content = stack };
        OwnFontsWindow own; TextBlock ownText, ownResource;
        using (Fonts.Plain())
        {
            ownText = new TextBlock { Text = sentence, FontFamily = Fonts.Panel };
            ownResource = new TextBlock { Text = sentence };
            own = new OwnFontsWindow { Left = -20000, Top = -20000, Width = 400, Height = 100, ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, FontFamily = Fonts.Panel };
            own.Resources["FontPanel"] = Fonts.Panel; ownResource.SetResourceReference(TextBlock.FontFamilyProperty, "FontPanel");
            own.Content = new StackPanel { Children = { ownText, ownResource } };
        }
        try
        {
            main.Show(); own.Show(); main.UpdateLayout(); own.UpdateLayout();
            string panelDefault = UiFonts.DefaultChain(UiFontRole.Panel), menuDefault = UiFonts.DefaultChain(UiFontRole.Menu);
            string Source(TextBlock block) => block.FontFamily.Source ?? "";
            double Width(TextBlock block) => new FormattedText(block.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(block.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), block.FontSize, Brushes.Black, 1).WidthIncludingTrailingWhitespace;
            double narrow = once.DesiredSize.Width;
            check("default shipped font chains apply and measure text accurately",
                Source(bound) == panelDefault && Source(once) == panelDefault && Source(label) == UiFonts.DefaultChain(UiFontRole.Label)
                && Source(text) == UiFonts.DefaultChain(UiFontRole.Text) && item.FontFamily.Source == menuDefault && main.FontFamily.Source == panelDefault
                && Math.Abs(narrow - Width(once)) < 1.5 && narrow > 40);

            Fonts.Use(installed);
            main.UpdateLayout(); own.UpdateLayout();
            string chosenPanel = UiFonts.Chain(UiFontRole.Panel, installed);
            double wide = once.DesiredSize.Width;
            check("switching fonts updates DynamicResource, code-set text, menus, tooltips, measurements and future allocations",
                Source(bound) == chosenPanel && Source(once) == chosenPanel && Source(tipped) == chosenPanel
                && Source(text) == UiFonts.Chain(UiFontRole.Text, installed) && item.FontFamily.Source == UiFonts.Chain(UiFontRole.Menu, installed)
                && ((TextBlock)tipped.ToolTip).FontFamily.Source == chosenPanel
                && Math.Abs(wide - Width(once)) < 1.5 && Math.Abs(wide - narrow) > 1
                && new TextBlock { FontFamily = Fonts.Panel }.FontFamily.Source == chosenPanel && Fonts.Face(UiFontRole.Panel).FontFamily.Source == chosenPanel);

            check("icons, monospaced figures, code, bundled clocks and IKeepsAppFonts windows stay untouched",
                Source(icon) == UiFonts.IconChain && Source(iconOld) == UiFonts.IconMdl2Chain && Source(mono) == UiFonts.MonoChain
                && code.FontFamily == Fonts.Code && bundled.FontFamily.Source!.Contains("Orbitron")
                && Source(ownText) == panelDefault && Source(ownResource) == panelDefault && own.FontFamily.Source == panelDefault);

            const string missing = "Font That Is Not Installed 4711";
            Fonts.Use(missing); main.UpdateLayout();
            check("an uninstalled font leads the chain while falling back cleanly for layout and CJK",
                Source(once).StartsWith(missing + ", ") && once.DesiredSize.Width > 40 && Fonts.Face(UiFontRole.Panel).TryGetGlyphTypeface(out _)
                && new FormattedText("中文", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Fonts.Face(UiFontRole.Panel), 13, Brushes.Black, 1).Width > 10);

            Fonts.Use("Inter, Evil;Font"); main.UpdateLayout();
            check("an invalid family name restores shipped chains, measurements and published resources",
                Fonts.Custom == "" && Source(once) == panelDefault && Source(bound) == panelDefault
                && Source(text) == UiFonts.DefaultChain(UiFontRole.Text) && item.FontFamily.Source == menuDefault && main.FontFamily.Source == panelDefault
                && Math.Abs(once.DesiredSize.Width - narrow) < .5 && Source(icon) == UiFonts.IconChain
                && Equals(app.Resources["FontPanel"], Fonts.Panel) && ((FontFamily)app.Resources["FontPanel"]).Source == panelDefault);
        }
        finally { Fonts.Use(""); main.Close(); own.Close(); }
    }
}
