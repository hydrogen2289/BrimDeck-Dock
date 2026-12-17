using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

// The panel's transparency on the general page: two rows, the background's and the content's. Each row's slider sets every part
// of it at once; its arrow opens a slider for each part, collapsed and expanded (DeckSettings.CompactSurfaceTransparency and the
// others). While the parts differ, the row's number reads "自定义", and moving the row's slider sets them all alike again. Moving a
// slider shows the panel in the form its part belongs to; the row's own shows the expanded panel.
public sealed partial class SettingsWindow
{
    private readonly record struct SeeThroughPart(string Title, bool Expanded, Func<DeckSettings, int> Get, Action<DeckSettings, int> Set);
    // The rows left open, kept while the window is open, so a page built again keeps them open.
    private readonly HashSet<string> _openSeeThrough = [];
    // The form the panel was last shown in for these sliders, while their preview lasts.
    private bool? _seeThroughShown;
    // The arrow's column, kept empty in the parts' rows so their sliders and numbers line up with the row's.
    private const double SeeThroughArrow = 26;
    // The parts' rows stand in by this much; their labels are as much narrower.
    private const double SeeThroughIndent = 20;

    private FrameworkElement BackgroundTransparencyRow() => TransparencyRow("background", Loc.T("背景透明度", "Background transparency"),
        DeckSettings.MaxSurfaceTransparency,
        () => Loc.T("面板底色和边框的透明程度。点击右侧箭头，可以分别设置收起和展开时的底色与边框。",
            "How see-through the panel's background and outline are. Click the arrow on the right to set the background and the outline apart, collapsed and expanded."),
        [
            new(Loc.T("收起时的底色", "Collapsed background"), false, s => s.CompactSurfaceTransparency, (s, value) => s.CompactSurfaceTransparency = value),
            new(Loc.T("收起时的边框", "Collapsed outline"), false, s => s.CompactRimTransparency, (s, value) => s.CompactRimTransparency = value),
            new(Loc.T("展开时的底色", "Expanded background"), true, s => s.ExpandedSurfaceTransparency, (s, value) => s.ExpandedSurfaceTransparency = value),
            new(Loc.T("展开时的边框", "Expanded outline"), true, s => s.ExpandedRimTransparency, (s, value) => s.ExpandedRimTransparency = value),
        ]);

    private FrameworkElement ContentTransparencyRow() => TransparencyRow("content", Loc.T("文字与图标透明度", "Text and icon transparency"),
        DeckSettings.MaxContentTransparency,
        () => Loc.T("面板上的文字、图标和图片一起变淡。点击右侧箭头，可以分别设置收起和展开时的透明度。",
            "The text, icons and pictures on the panel fade together. Click the arrow on the right to set them apart, collapsed and expanded."),
        [
            new(Loc.T("收起时", "Collapsed"), false, s => s.CompactContentTransparency, (s, value) => s.CompactContentTransparency = value),
            new(Loc.T("展开时", "Expanded"), true, s => s.ExpandedContentTransparency, (s, value) => s.ExpandedContentTransparency = value),
        ]);

    private FrameworkElement TransparencyRow(string key, string title, int max, Func<string> help, SeeThroughPart[] parts)
    {
        string mixed = Loc.T("自定义", "Mixed");
        // Set while a slider is moved to match another, so it does not change the settings in turn.
        bool syncing = false;
        int? Shared() { var values = parts.Select(part => part.Get(S)).Distinct().ToList(); return values.Count == 1 ? values[0] : null; }
        var partSliders = new Slider[parts.Length];

        var head = new Grid { Height = 44 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(174) });
        head.ColumnDefinitions.Add(new ColumnDefinition());
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SeeThroughArrow) });
        head.Children.Add(SettingLabel(title, help));
        var (slider, number) = NumericControls(title, Shared() ?? parts.Max(part => part.Get(S)), 0, max, 5, "%", value =>
        {
            if (syncing) return;
            int chosen = (int)value;
            Change(s => { foreach (var part in parts) part.Set(s, chosen); });
            syncing = true;
            foreach (var part in partSliders) part.Value = chosen;
            syncing = false;
            PreviewSeeThrough(true);
        }, null, out var input);
        void ShowShared()
        {
            if (Shared() is { } shared)
            {
                syncing = true; slider.Value = shared; syncing = false;
                input.Text = shared.ToString(CultureInfo.InvariantCulture);
            }
            else input.Text = mixed;
        }
        // A number typed in or left alone is put back as the number it was; parts set apart read as such again.
        input.LostKeyboardFocus += (_, _) => { if (Shared() is null && input.Text == ((int)slider.Value).ToString(CultureInfo.InvariantCulture)) input.Text = mixed; };
        if (Shared() is null) input.Text = mixed;
        Place(head, slider, number);

        var rows = new StackPanel { Margin = new Thickness(SeeThroughIndent, 0, 0, 6) };
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var row = new Grid { Height = 40 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(174 - SeeThroughIndent) });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(SeeThroughArrow) });
            row.Children.Add(SettingLabel(part.Title));
            var controls = NumericControls(part.Title, part.Get(S), 0, max, 5, "%", value =>
            {
                if (syncing) return;
                Change(s => part.Set(s, (int)value));
                ShowShared();
                PreviewSeeThrough(part.Expanded);
            });
            partSliders[i] = controls.Slider;
            Place(row, controls.Slider, controls.Number);
            rows.Children.Add(row);
        }

        Button arrow = null!;
        void Show(bool open)
        {
            if (open) _openSeeThrough.Add(key); else _openSeeThrough.Remove(key);
            rows.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            PointArrow(arrow, open);
        }
        arrow = ChevronButton(Loc.T("展开", "Show ") + title, () => Show(rows.Visibility != Visibility.Visible));
        arrow.Margin = new Thickness(8, 0, 0, 0); arrow.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(arrow, "transparency-" + key);
        Grid.SetColumn(arrow, 3); head.Children.Add(arrow);
        Show(_openSeeThrough.Contains(key));

        var body = new StackPanel();
        body.Children.Add(head); body.Children.Add(rows);
        return body;

        static void Place(Grid row, Slider slider, Border number)
        {
            KeepPreview(slider); KeepPreview(number);
            slider.Margin = new Thickness(0, 0, 18, 0); Grid.SetColumn(slider, 1); row.Children.Add(slider);
            number.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(number, 2); row.Children.Add(number);
        }
    }

    // Holds the panel open, or collapsed, while a transparency is moved, so the change is seen; a press elsewhere ends it
    // (DismissPreviewOutsideControl).
    private void PreviewSeeThrough(bool expanded)
    {
        if (_preview && _seeThroughShown == expanded) return;
        _preview = true; _seeThroughShown = expanded;
        _app.PreviewDeck.Preview(true, expanded);
    }
}
