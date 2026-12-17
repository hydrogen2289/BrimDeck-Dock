using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using BrimDeck.Core;

namespace BrimDeck;

public sealed partial class SettingsWindow
{
    // keepPreview marks the segments alone as preview controls, so a press on the rest of the row still ends the preview.
    // onCard: the row sits on an inset card (SegmentBorder).
    private FrameworkElement MusicChoice<T>(string title, T selected, (T Value, string Label)[] options, Action<T> change, bool enabled = true, bool keepPreview = false, string? help = null, double width = 292, string? group = null, bool onCard = false) where T : notnull
    {
        var strip = new UniformGrid { Columns = options.Length, Width = width, IsEnabled = enabled };
        if (keepPreview) KeepPreview(strip);
        foreach (var option in options)
        {
            var choice = new RadioButton { Style = (Style)FindResource("SettingsSegment"), Content = option.Label, GroupName = group ?? title, IsChecked = EqualityComparer<T>.Default.Equals(option.Value, selected) };
            AutomationProperties.SetName(choice, title + " " + option.Label); choice.Checked += (_, _) => change(option.Value); strip.Children.Add(choice);
        }
        // Only the options are turned off: the row's info mark still shows its description on hover.
        var segments = SegmentBorder(strip, onCard); segments.IsEnabled = enabled;
        return Row(title, segments, help: help is null ? null : () => help);
    }
    // The options under the style cards belong to the chosen style. Choosing another card slides the current options
    // out and the chosen style's options in, moving the way the chosen card lies from the previous one.
    private Grid? _styleOptions;
    private void ShowStyleOptions(CompactStyle style, CompactStyle? previous)
    {
        if (_styleOptions is not { } host) return;
        var incoming = Collect(() => { StyleOptions(style); CollapsedSizeOptions(style); });
        SwapOptions(host, incoming, previous is { } from && from != style ? (style > from ? 1 : -1) : 0);
    }
    // Shows `incoming` in a host in place of what it shows: at once (direction 0, nothing shown yet, or without animations), or
    // with the old options leaving to one side as the new come in from the other (1: the new from the right; -1: from the left).
    // The options of a choice among cards (the collapsed style, the clipboard page's arrangement) are shown this way.
    private static void SwapOptions(Grid host, FrameworkElement incoming, int direction)
    {
        var outgoing = host.Children.OfType<FrameworkElement>().LastOrDefault();
        double width = host.ActualWidth;
        if (outgoing is null || direction == 0 || width <= 0 || !Soft.Enabled)
        { host.Children.Clear(); host.Children.Add(incoming); return; }
        // A panel still leaving from an earlier choice is dropped; the one arriving becomes the one leaving.
        foreach (var leaving in host.Children.OfType<FrameworkElement>().Where(child => child != outgoing).ToList()) host.Children.Remove(leaving);
        host.ClipToBounds = true; outgoing.IsHitTestVisible = false; host.Children.Add(incoming);
        var leave = outgoing.RenderTransform as TranslateTransform ?? new TranslateTransform(); outgoing.RenderTransform = leave;
        var enter = new TranslateTransform(direction * width, 0); incoming.RenderTransform = enter;
        DoubleAnimation Slide(double to) => new(to, TimeSpan.FromMilliseconds(300)) { EasingFunction = Soft.Out };
        var leaveMotion = Slide(-direction * width); leaveMotion.Completed += (_, _) => host.Children.Remove(outgoing);
        var enterMotion = Slide(0); enterMotion.Completed += (_, _) => { if (host.Children.Count == 1) host.ClipToBounds = false; };
        leave.BeginAnimation(TranslateTransform.XProperty, leaveMotion); enter.BeginAnimation(TranslateTransform.XProperty, enterMotion);
    }
    // What hovering or clicking the indicator opens (DeckSettings.LineOpens): the panel, or first the capsule or the notch in its place.
    private FrameworkElement LineOpensRow()
    {
        var title = Loc.T("展开为", "Opens");
        var options = new UniformGrid { Columns = 3, Width = 324 };
        foreach (var (opens, label) in new[] { (IndicatorOpens.Panel, Loc.T("面板", "Panel")), (IndicatorOpens.Capsule, StyleName(CompactStyle.Capsule)), (IndicatorOpens.Notch, StyleName(CompactStyle.Notch)) })
        {
            var option = new RadioButton { Content = label, Style = (Style)FindResource("SettingsSegment"), GroupName = "LineOpens", IsChecked = S.LineOpens == opens };
            AutomationProperties.SetName(option, title + " · " + label); option.Checked += (_, _) => Change(s => s.LineOpens = opens); options.Children.Add(option);
        }
        return Row(title, SegmentBorder(options), help: () => Loc.T(
            "指示条先变成胶囊或刘海，点击后再打开面板。显示的内容在对应样式中设置。",
            "The indicator first turns into the capsule or the notch; click it to open the panel. Set what it shows under that style."));
    }
    private void StyleOptions(CompactStyle style)
    {
        SectionTitle(Loc.T("显示内容 · ", "Content · ") + StyleName(style));
        if (style == CompactStyle.Line)
        {
            Group(Toggle(Loc.T("显示播放进度", "Show playback progress"), S.MusicIndicatorProgress, v => Change(s => s.MusicIndicatorProgress = v)));
            SectionTitle(Loc.T("展开 · ", "Opening · ") + StyleName(style));
            Group(LineOpensRow());
            return;
        }
        // The rows are in the order the collapsed row shows the parts, left to right; only the cover keeps its place at the left.
        var rows = new StackPanel();
        _partOptions.Clear();
        foreach (var part in S.CompactOrder(style))
            rows.Children.Add(part switch { CompactPart.Clock => ClockRow(style, rows), _ => PartRow(style, part, rows) });
        UpdateDividers(rows);
        Group(rows);
    }

    private const double PartRowHeight = 44, PartHandleWidth = 40;
    // The parts whose options are open (the clock, the quota rings), kept while the page is rebuilt or the collapsed style changes.
    private readonly HashSet<CompactPart> _openParts = [];
    private readonly List<(Border Row, Border Options, Button Arrow)> _partOptions = [];
    // One draggable row of the collapsed content: the handle, the name and the switch.
    private Border PartRow(CompactStyle style, CompactPart part, StackPanel rows)
    {
        bool notch = style == CompactStyle.Notch;
        var (title, shown, help) = part switch
        {
            CompactPart.Rings => (Loc.T("配额环", "Quota rings"), S.ShowsSummary(style), null),
            CompactPart.Equalizer => (Loc.T("律动条", "Equalizer"), S.ShowsEqualizer(style), null),
            CompactPart.Music => (Loc.T("正在播放的音乐", "Music now playing"), S.ShowsMusic(style),
                Loc.T("拖动只改变歌名或歌词的位置。封面始终在最左侧。", "Dragging moves only the title or lyric. The cover stays at the left.")),
            CompactPart.Transfer => (Loc.T("文件中转", "File transfer"), style == CompactStyle.Notch ? S.NotchTransfer : S.CapsuleTransfer,
                Loc.T("显示文件中转里的文件数量，没有文件时不显示。单击直接展开到剪贴板与文件中转页。", "Shows how many files the file transfer holds, and nothing while it is empty. Clicking it opens the clipboard and file transfer page.")),
            CompactPart.Weather => (Loc.T("天气", "Weather"), S.ShowsWeather(style), null),
            CompactPart.Devices => (Loc.T("设备电量", "Device batteries"), S.ShowsDevices(style), null),
            CompactPart.Notices => (Loc.T("通知", "Notices"), style == CompactStyle.Notch ? S.NotchNotices : S.CapsuleNotices,
                Loc.T("开启后接收并提示通知，与“展开外观”中的“显示通知”任一开启即可；两者都关闭时不接收通知。显示的内容在“通知 › 通用 › 收起外观”中设置。",
                    "On, notices are received and shown; either this or \"Show notices\" under Expanded view turns them on, and with both off none are received. What this shows is set under Notices › General › Collapsed view.")),
            CompactPart.Agenda => (Loc.T("计划", "Planner"), style == CompactStyle.Notch ? S.NotchAgenda : S.CapsuleAgenda, null),
            _ => (Loc.T("系统监控", "System monitor"), S.ShowsMonitor(style), null)
        };
        void Show(bool on) => Change(s =>
        {
            switch (part)
            {
                case CompactPart.Rings: if (notch) s.NotchSummary = on; else s.CapsuleSummary = on; break;
                case CompactPart.Music: if (notch) s.NotchMusic = on; else s.CapsuleMusic = on; break;
                case CompactPart.Equalizer: if (notch) s.NotchEqualizer = on; else s.CapsuleEqualizer = on; break;
                case CompactPart.Transfer: if (notch) s.NotchTransfer = on; else s.CapsuleTransfer = on; break;
                case CompactPart.Weather: if (notch) s.NotchWeather = on; else s.CapsuleWeather = on; break;
                case CompactPart.Devices: if (notch) s.NotchDevices = on; else s.CapsuleDevices = on; break;
                case CompactPart.Notices: if (notch) s.NotchNotices = on; else s.CapsuleNotices = on; break;
                case CompactPart.Agenda: if (notch) s.NotchAgenda = on; else s.CapsuleAgenda = on; break;
                default: if (notch) s.NotchMonitor = on; else s.CapsuleMonitor = on; break;
            }
        });
        var row = new Grid { Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PartHandleWidth) }); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var handle = new GripHandle { Width = 22, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, HorizontalAlignment = HorizontalAlignment.Left, Child = Grip(TextTertiary) };
        row.Children.Add(handle);
        var label = SettingLabel(title, help is null ? null : () => help); Grid.SetColumn(label, 1); row.Children.Add(label);
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = shown, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title); toggle.Checked += (_, _) => Show(true); toggle.Unchecked += (_, _) => Show(false);
        Grid.SetColumn(toggle, 2); row.Children.Add(toggle);
        AttachPartDrag(handle, title, style, rows);
        return new Border { Child = row, Height = PartRowHeight, BorderBrush = UI.Brush(_palette.RowDivider), BorderThickness = new Thickness(0), Tag = part, RenderTransform = new TranslateTransform() };
    }
    // Dropped in a new place, the collapsed row takes the new order at once. The open options close when a drag begins, so every
    // row is one line high while they move.
    private void AttachPartDrag(Border handle, string name, CompactStyle style, StackPanel rows) => AttachDrag(handle, name, () => rows, PartRowHeight, list =>
    {
        var order = list.Children.OfType<Border>().Where(b => b.Tag is CompactPart).Select(b => (CompactPart)b.Tag).ToArray();
        Change(s => s.SetCompactOrder(style, order));
    }, ClosePartOptions);
    private void ClosePartOptions()
    {
        _openParts.Clear();
        foreach (var (row, options, arrow) in _partOptions) { options.Visibility = Visibility.Collapsed; PointArrow(arrow, false); row.Height = PartRowHeight; }
    }
    // A part with options under it: the handle, the title with its arrow, and the switch, which only turns the part on or off.
    // The title and its arrow open and close the options; the options are dimmed while the part is off. Without padding they lie
    // under the title, a little indented, as the page rows' sizes do; with it, on a card across the row.
    private Border OptionsPartRow(CompactStyle style, CompactPart part, StackPanel rows, string title, string arrowName, bool shown, Action<bool> turn, FrameworkElement content, Thickness? padding = null)
    {
        var options = padding is { } card ? new Border { Background = UI.Brush(Inset), CornerRadius = new CornerRadius(10), Padding = card, Margin = new Thickness(0, 0, 0, 12), Child = content }
            : new Border { Margin = new Thickness(20, 0, 0, 8), Child = content };
        void Enable(bool on) { options.IsEnabled = on; options.Opacity = on ? 1 : .45; }
        Enable(shown);
        Button arrow = null!;
        Border item = null!;
        void Show(bool open)
        {
            if (open) _openParts.Add(part); else _openParts.Remove(part);
            options.Visibility = open ? Visibility.Visible : Visibility.Collapsed; PointArrow(arrow, open);
            item.Height = open ? double.NaN : PartRowHeight;
        }
        arrow = ChevronButton(arrowName, () => Show(!_openParts.Contains(part)));
        arrow.Margin = new Thickness(2, 0, 0, 0);
        var heading = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        heading.Children.Add(SettingLabel(title)); heading.Children.Add(arrow);
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = shown, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);
        toggle.Checked += (_, _) => { turn(true); Enable(true); }; toggle.Unchecked += (_, _) => { turn(false); Enable(false); };
        var row = new Grid { Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PartHandleWidth) }); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PartRowHeight) }); row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var handle = new GripHandle { Width = 22, Background = Brushes.Transparent, Cursor = Cursors.SizeAll, HorizontalAlignment = HorizontalAlignment.Left, Child = Grip(TextTertiary) };
        row.Children.Add(handle);
        Grid.SetColumn(heading, 1); row.Children.Add(heading);
        Grid.SetColumn(toggle, 2); row.Children.Add(toggle);
        Grid.SetRow(options, 1); if (padding is null) Grid.SetColumn(options, 1); Grid.SetColumnSpan(options, padding is null ? 2 : 3); row.Children.Add(options);
        // The handle, the switch and the arrow take their own clicks; a click anywhere else on the title line opens or closes the
        // options, as the size rows do.
        row.MouseLeftButtonDown += (_, e) => { if (e.GetPosition(row).Y >= PartRowHeight) return; Show(!_openParts.Contains(part)); e.Handled = true; };
        AttachPartDrag(handle, title, style, rows);
        item = new Border { Child = row, BorderBrush = UI.Brush(_palette.RowDivider), BorderThickness = new Thickness(0), Tag = part, RenderTransform = new TranslateTransform() };
        _partOptions.Add((item, options, arrow));
        Show(_openParts.Contains(part));
        return item;
    }
    // The quota rings' look, on the quota page beside the applications: one ring or nested rings, whether the arcs show what is used
    // or what is left, and whether each application's letter (its display name's) is written inside its ring. They are shared by the
    // notch, the capsule and the side column; each application's quotas are set with the application (RingDetails), and the rings are
    // switched on or off with the collapsed content (PartRow). A new style builds the application rows again, so their ring lines follow it.
    private void QuotaRingSection()
    {
        SectionTitle(Loc.T("配额显示", "Quota display"));
        // Without rings the letter inside them is not offered, and the words and each
        // application's quota lines are named for the row instead of the rings. Leaving the rings with no words chosen writes
        // the name and the figure, so the row is not left empty.
        var letters = Toggle(Loc.T("环内显示首字母", "Letter in the rings"), S.QuotaRingLetters, v => Change(s => s.QuotaRingLetters = v),
            help: Loc.T("在配额环中间显示应用名称的首字母，名称以下方“显示名称”一栏为准。", "Shows the first letter of the app's name inside its quota ring, taken from the Display name column below."));
        var detail = new Border { Child = QuotaDetailRow() };
        void SetStyle(QuotaRingStyle style)
        {
            Change(s =>
            {
                s.QuotaRingStyle = style;
                if (style == QuotaRingStyle.None && !s.QuotaRingNames && !s.QuotaRingLabels && !s.QuotaRingFigures && !s.QuotaRingResets) s.QuotaRingNames = s.QuotaRingFigures = true;
            });
            letters.Visibility = S.ShowsQuotaRings ? Visibility.Visible : Visibility.Collapsed;
            using (OwnFonts())
            {
                detail.Child = QuotaDetailRow();
                foreach (var entry in S.Apps) RefreshAppRow(entry.InstanceId);
            }
        }
        GroupShown(MusicChoice(Loc.T("环的样式", "Ring style"), S.QuotaRingStyle, [(QuotaRingStyle.Single, Loc.T("单环", "Single")), (QuotaRingStyle.Nested, Loc.T("多环", "Nested")), (QuotaRingStyle.None, Loc.T("不显示环", "None"))],
                SetStyle,
                help: Loc.T("单环：每个应用一个环，默认显示已用比例最高的一项额度。\n多环：每个应用最多三个环，分别显示不同的额度。\n不显示环：只写出下方所选的文字。\n各环显示哪项额度，在下方展开该应用后设置。",
                    "Single: one ring per app, showing its most used quota by default.\nNested: up to three rings per app, each showing a different quota.\nNone: only the words chosen below are written.\nWhich quota each ring shows is set by expanding the app below."), width: 300),
            MusicChoice(Loc.T("显示已用或剩余", "Used or left"), S.QuotaRingRemaining, [(false, Loc.T("已用额度", "Used")), (true, Loc.T("剩余额度", "Left"))],
                v => Change(s => s.QuotaRingRemaining = v), help: Loc.T("已用额度：显示已用的比例，用得越多，配额环和进度条越长。\n剩余额度：显示剩余的比例，用得越多，配额环和进度条越短。\n配额环、展开面板的进度条和百分比、积分等计数的已用或剩余数量、配额提醒都按这里显示；余额、扣费等金额不受影响。",
                    "Used: shows the share used; the more is used, the longer the rings and bars.\nLeft: shows the share left; the more is used, the shorter the rings and bars.\nThe quota rings, the panel's bars and percentages, the credit counts, and the quota notices all follow it; amounts such as balances and spending stay as they are."), width: 200),
            letters, detail);
        letters.Visibility = S.ShowsQuotaRings ? Visibility.Visible : Visibility.Collapsed;
    }
    // What is written beside each collapsed ring, as chips that are on or off; none leaves the rings alone. Which quotas are
    // written is each application's own choice (RingDetails). Turning the first chip on or the last off shows or hides that
    // choice in the application rows, so they are built again. Without rings the words are all the row shows: the last chip
    // on stays on.
    private Grid QuotaDetailRow()
    {
        var chips = new StackPanel { Orientation = Orientation.Horizontal };
        string title = S.ShowsQuotaRings ? Loc.T("环旁文字", "Beside the rings") : Loc.T("显示文字", "Words shown");
        void Add(string name, bool value, Action<DeckSettings, bool> save)
        {
            var chip = new ToggleButton { Style = (Style)FindResource("SettingsPickChip"), Content = new BrowserLabel { Text = name, VerticalAlignment = VerticalAlignment.Center },
                IsChecked = value, Margin = new Thickness(chips.Children.Count == 0 ? 0 : 8, 0, 0, 0) };
            AutomationProperties.SetName(chip, title + Loc.T("：", ": ") + name);
            void Set(bool on)
            {
                if (!on && !S.ShowsQuotaRings && chips.Children.OfType<ToggleButton>().All(other => other.IsChecked != true)) { chip.IsChecked = true; return; }
                bool before = S.ShowsQuotaDetails;
                Change(s => save(s, on));
                if (before != S.ShowsQuotaDetails) foreach (var entry in S.Apps) RefreshAppRow(entry.InstanceId);
            }
            chip.Checked += (_, _) => Set(true); chip.Unchecked += (_, _) => Set(false);
            chips.Children.Add(chip);
        }
        Add(Loc.T("名称", "Name"), S.QuotaRingNames, (s, on) => s.QuotaRingNames = on);
        Add(Loc.T("额度说明", "Quota label"), S.QuotaRingLabels, (s, on) => s.QuotaRingLabels = on);
        Add(Loc.T("数值", "Figure"), S.QuotaRingFigures, (s, on) => s.QuotaRingFigures = on);
        Add(Loc.T("重置时间", "Reset time"), S.QuotaRingResets, (s, on) => s.QuotaRingResets = on);
        return Row(title, chips);
    }
    // The clock's swatches but the gradient: the theme's color (theme), the presets, a custom color and the cover's. Used for the
    // equalizer and for the music page's current lyric; save gets the chosen color and the custom one.
    private StackPanel ColorSwatches(string group, string label, ClockColor selected, string custom, Brush theme, Action<ClockColor, string> save)
    {
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        ClockColor[] order = [ClockColor.White, ClockColor.Amber, ClockColor.Cyan, ClockColor.Pink, ClockColor.Lime, ClockColor.Custom, ClockColor.Cover];
        foreach (var color in order)
        {
            string name = ColorName(color);
            var swatch = new RadioButton { Style = (Style)FindResource("SettingsClockSwatch"), GroupName = group, IsChecked = selected == color,
                Background = SwatchFill(color), ToolTip = name, Margin = new Thickness(swatches.Children.Count == 0 ? 0 : 6, 0, 0, 0) };
            AutomationProperties.SetName(swatch, label + name);
            swatch.Checked += (_, _) => save(color, custom);
            if (color == ClockColor.Cover) swatch.Content = MusicVisuals.Icon("music", 13, UI.Brush(SwatchInk(SampleCover)));
            if (color == ClockColor.Custom)
            {
                // Choosing this swatch also opens the picker; each later click opens it again.
                swatch.Content = Pencil(ClockFace.Parse(custom));
                AttachClockPicker(swatch, () => custom, ClockColors.DefaultCustom, value =>
                {
                    custom = value; save(ClockColor.Custom, value);
                    swatch.Background = SwatchFill(ClockColor.Custom); swatch.Content = Pencil(ClockFace.Parse(value));
                });
            }
            swatches.Children.Add(swatch);
        }
        return swatches;
        Brush SwatchFill(ClockColor color) => color switch
        {
            ClockColor.Custom => ClockFace.Fill([ClockFace.Parse(custom)]),
            ClockColor.Cover => ClockFace.Fill([SampleCover]),
            ClockColor.White => theme,
            _ => ClockFace.Fill([PanelTheme.Readable(ClockFace.Preset(color))])
        };
    }
    // Settings every player shares: the equalizer, colors, cover and text.
    private void MusicStyle()
    {
        // The equalizer's way and color serve the collapsed and the expanded equalizer alike; each keeps its own length, and the
        // collapsed one's switch stays with the collapsed content (PartRow).
        SectionTitle(Loc.T("通用", "General"));
        var pageBars = SliderRow(Loc.T("展开时律动条长度", "Expanded equalizer length"), S.MusicEqualizerBars, CompactMusicLayout.MinimumBars, CompactMusicLayout.MaximumBars, 1, Loc.T("根", "bars"),
            v => Change(s => s.MusicEqualizerBars = (int)v, DeckRefresh.MusicPage));
        pageBars.IsEnabled = S.MusicPage;
        Group(MusicChoice(Loc.T("律动方式", "Equalizer mode"), S.EqualizerMode, [(EqualizerMode.Flow, Loc.T("流动", "Flow")), (EqualizerMode.Spectrum, Loc.T("频谱", "Spectrum"))],
                v => Change(s => s.EqualizerMode = v), help: Loc.T("流动：声音的起伏从左流到右。频谱：每根条显示一段音高，左低右高。",
                    "Flow: the rise and fall of the sound runs from left to right. Spectrum: each bar shows a range of pitch, low on the left.")),
            Row(Loc.T("律动条颜色", "Equalizer color"), ColorSwatches("EqualizerColor", Loc.T("律动条颜色 ", "Equalizer color "), S.EqualizerColor, S.EqualizerCustomColor,
                UI.Brush(PanelTheme.Hex("equalizer")), (chosen, custom) => Change(s => { s.EqualizerColor = chosen; s.EqualizerCustomColor = custom; }))),
            SliderRow(Loc.T("收起时律动条长度", "Collapsed equalizer length"), S.EqualizerBars, CompactMusicLayout.MinimumBars, CompactMusicLayout.MaximumBars, 1, Loc.T("根", "bars"),
                v => Change(s => s.EqualizerBars = (int)v)),
            pageBars,
            MusicChoice(Loc.T("收起时律动条显示时机", "Collapsed equalizer shown"), S.EqualizerAlways, [(false, Loc.T("播放音乐时", "While music plays")), (true, Loc.T("始终显示", "Always"))],
                v => Change(s => s.EqualizerAlways = v), help: Loc.T("在收起形态中打开律动条后生效。始终显示时，没有音乐播放也会显示，读取系统的全部声音。",
                    "Applies once the equalizer is switched on in the collapsed content. When always shown, it also shows while no music plays, reading all system sound.")),
            Toggle(Loc.T("模拟逐字高亮", "Simulate word highlighting"), S.MusicSimulatedKaraoke,
                v => Change(s => s.MusicSimulatedKaraoke = v, DeckRefresh.MusicPage),
                help: Loc.T("歌词没有逐字时间时，估算进度让歌词逐字亮起。可能与演唱不同步，展开和收起时都适用。", "Lights up lyrics without word timings word by word, from an estimate. It may not match the vocals. Applies when expanded and collapsed.")),
            MusicChoice(Loc.T("歌名与歌手顺序", "Title and artist order"), S.MusicCaptionOrder,
                [(MusicCaptionOrder.TitleArtist, Loc.T("歌名 · 歌手", "Title · Artist")), (MusicCaptionOrder.ArtistTitle, Loc.T("歌手 · 歌名", "Artist · Title"))],
                v => Change(s => s.MusicCaptionOrder = v),
                help: Loc.T("收起中间文字、切歌提示、纯音乐回退，以及展开页合并的歌名行中，歌名与歌手的先后顺序。",
                    "Order of the song name and artist in the collapsed middle text, track-change notice, instrumental fallback, and the expanded page's merged title line.")));
        SectionTitle(Loc.T("收起时", "When collapsed"));
        var instrumental = Toggle(Loc.T("纯音乐时显示歌名", "Show the title for instrumentals"), S.MusicInstrumentalTitle, v => Change(s => s.MusicInstrumentalTitle = v, DeckRefresh.InstrumentalTitle),
            help: Loc.T("歌曲本身没有可靠的纯音乐标识，只能根据歌词内容推断，因此可能判断错误。",
                "Songs carry no reliable instrumental mark, so this is inferred from the lyrics and can be wrong."));
        var lyricWidth = Toggle(Loc.T("歌词区域随歌词长度变化", "Lyric area follows the line length"), S.MusicLyricAutoWidth, v => Change(s => s.MusicLyricAutoWidth = v),
            help: Loc.T("需要为刘海或胶囊开启“自适应宽度”。", "Needs \"Fit width to content\" for the notch or capsule."));
        var titleWidth = Toggle(Loc.T("歌名区域随歌名长度变化", "Title area follows the title length"), S.MusicTitleAutoWidth, v => Change(s => s.MusicTitleAutoWidth = v),
            help: Loc.T("需要为刘海或胶囊开启“自适应宽度”。", "Needs \"Fit width to content\" for the notch or capsule."));
        void ShowTextOptions()
        {
            instrumental.Visibility = S.MusicText == CompactMusicText.Lyrics ? Visibility.Visible : Visibility.Collapsed;
            lyricWidth.Visibility = S.MusicText == CompactMusicText.Lyrics ? Visibility.Visible : Visibility.Collapsed;
            titleWidth.Visibility = S.MusicText == CompactMusicText.Title ? Visibility.Visible : Visibility.Collapsed;
        }
        var place = TrackNoticePlace();
        GroupShown(MusicChoice(Loc.T("中间文字", "Middle text"), S.MusicText, new[] { (CompactMusicText.None, Loc.T("无", "None")), (CompactMusicText.Title, Loc.T("歌名", "Title")), (CompactMusicText.Lyrics, Loc.T("歌词", "Lyrics")) },
            v => { Change(s => s.MusicText = v); ShowTextOptions(); }),
            instrumental, lyricWidth, titleWidth,
            MusicChoice(Loc.T("暂停时隐藏", "Hide while paused"), S.MusicPausedHide, new[] { (PausedMusicHide.None, Loc.T("不隐藏", "Nothing")), (PausedMusicHide.Text, Loc.T("文字", "Text")),
                (PausedMusicHide.Cover, Loc.T("封面", "Cover")), (PausedMusicHide.Both, Loc.T("全部", "Both")) }, v => Change(s => s.MusicPausedHide = v),
                help: Loc.T("音乐暂停时，收起状态下隐藏所选内容，恢复播放后重新显示。“文字”指按“中间文字”显示的歌名或歌词；“全部”指文字和封面，不包括律动条。",
                    "While music is paused, the chosen part is hidden when collapsed and comes back when playback resumes. \"Text\" is the title or lyric shown by \"Middle text\"; \"Both\" is the text and the cover, not the equalizer.")),
            Toggle(Loc.T("切歌时短暂显示歌名", "Briefly show the title on a track change"), S.MusicTrackNotice, v => { Change(s => s.MusicTrackNotice = v, DeckRefresh.None); place.Visibility = v ? Visibility.Visible : Visibility.Collapsed; },
                help: Loc.T("切歌时，歌名和歌手像通知一样显示在岛上。指示条形态不显示文字。",
                    "On a track change the title and artist show on the island, as a notice does. The indicator shows no words.")),
            place,
            Toggle(Loc.T("显示封面", "Show cover"), S.MusicCompactCover, v => Change(s => s.MusicCompactCover = v)),
            MusicChoice(Loc.T("背景", "Backdrop"), S.MusicCompactBackdrop,
                [(MusicBackdrop.None, Loc.T("无", "None")), (MusicBackdrop.Cover, Loc.T("模糊封面", "Blurred cover")), (MusicBackdrop.Glow, Loc.T("封面色晕", "Cover glow"))],
                v => Change(s => s.MusicCompactBackdrop = v),
                width: 320, group: nameof(DeckSettings.MusicCompactBackdrop)));
        ShowTextOptions();
        place.Visibility = S.MusicTrackNotice ? Visibility.Visible : Visibility.Collapsed;
        SectionTitle(Loc.T("展开时", "When expanded"));
        var lyricColor = Row(Loc.T("当前歌词颜色", "Current lyric color"), ColorSwatches("MusicLyricColor", Loc.T("当前歌词颜色 ", "Current lyric color "),
            S.MusicLyricColor, S.MusicLyricCustomColor, UI.Brush(PanelTheme.Hex("textPrimary")),
            (chosen, custom) => Change(s => { s.MusicLyricColor = chosen; s.MusicLyricCustomColor = custom; }, DeckRefresh.MusicPage)));
        lyricColor.IsEnabled = S.MusicPage;
        var layout = new Border { Child = PageLayoutCards() };
        void ChangeLayout(Action<DeckSettings> edit)
        {
            Change(edit, DeckRefresh.MusicPage);
            using (OwnFonts()) layout.Child = PageLayoutCards();
            layout.Visibility = layout.Child is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        GroupShown(Toggle(Loc.T("显示封面", "Show cover"), S.MusicPageCover, v => ChangeLayout(s => s.MusicPageCover = v), S.MusicPage),
            Toggle(Loc.T("显示歌词", "Show lyrics"), S.LyricsEnabled, v => ChangeLayout(s => s.LyricsEnabled = v), S.MusicPage), lyricColor,
            MusicChoice(Loc.T("背景", "Backdrop"), S.MusicBackdrop,
                [(MusicBackdrop.None, Loc.T("无", "None")), (MusicBackdrop.Cover, Loc.T("模糊封面", "Blurred cover")), (MusicBackdrop.Glow, Loc.T("封面色晕", "Cover glow"))],
                v => Change(s => s.MusicBackdrop = v, DeckRefresh.MusicPage),
                enabled: S.MusicPage, width: 320, group: nameof(DeckSettings.MusicBackdrop)), layout);
        layout.Visibility = layout.Child is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    // The open page's layout, the last setting of "展开时": its name and, under it, the cards to choose from. The cards follow what
    // the page shows: with the cover and the lyrics both, the two layouts; with the lyrics alone, the columns card without a
    // record and the stacked one at the page's left or in the middle (MusicLyricsAlign); with the cover alone, the columns card
    // without its divider and lyrics and the stacked one without the lyrics. With neither the page has only the titles, centred
    // whatever was chosen, and there is nothing to choose. Each card draws its own diagram (MusicLyricsPreview).
    private FrameworkElement? PageLayoutCards()
    {
        bool cover = S.MusicPageCover, lyrics = S.LyricsEnabled;
        if (!cover && !lyrics) return null;
        var choices = new List<(string Name, bool Selected, Func<FrameworkElement> Preview, Action Choose)>();
        void AddCard(string name, bool selected, Func<FrameworkElement> preview, MusicLyricsLayout layout, MusicLyricsAlign? align = null) => choices.Add((name, selected, preview, () =>
        {
            if (S.MusicLyricsLayout == layout && (align is null || S.MusicLyricsAlign == align)) return;
            Change(s => { s.MusicLyricsLayout = layout; if (align is { } value) s.MusicLyricsAlign = value; }, DeckRefresh.MusicPage);
        }));
        if (lyrics && cover)
        {
            AddCard(Loc.T("堆叠", "Stacked"), S.MusicLyricsLayout == MusicLyricsLayout.Stacked,
                () => MusicLyricsPreview.StackedWithCover(_palette), MusicLyricsLayout.Stacked);
            AddCard(Loc.T("分栏", "Separate columns"), S.MusicLyricsLayout == MusicLyricsLayout.Columns,
            () => MusicLyricsPreview.ColumnsWithCover(_palette), MusicLyricsLayout.Columns);
        }
        else if (lyrics)
        {
            AddCard(Loc.T("居左", "Left"), S.MusicLyricsLayout == MusicLyricsLayout.Stacked && S.MusicLyricsAlign == MusicLyricsAlign.Left,
                () => MusicLyricsPreview.StackedWithoutCover(_palette, MusicLyricsAlign.Left), MusicLyricsLayout.Stacked, MusicLyricsAlign.Left);
            AddCard(Loc.T("居中", "Center"), S.MusicLyricsLayout == MusicLyricsLayout.Stacked && S.MusicLyricsAlign == MusicLyricsAlign.Center,
                () => MusicLyricsPreview.StackedWithoutCover(_palette, MusicLyricsAlign.Center), MusicLyricsLayout.Stacked, MusicLyricsAlign.Center);
            AddCard(Loc.T("分栏", "Separate columns"), S.MusicLyricsLayout == MusicLyricsLayout.Columns,
            () => MusicLyricsPreview.ColumnsWithoutCover(_palette), MusicLyricsLayout.Columns);
        }
        else
        {
            AddCard(Loc.T("堆叠", "Stacked"), S.MusicLyricsLayout == MusicLyricsLayout.Stacked,
                () => MusicLyricsPreview.StackedWithoutLyrics(_palette), MusicLyricsLayout.Stacked);
            AddCard(Loc.T("分栏", "Separate columns"), S.MusicLyricsLayout == MusicLyricsLayout.Columns,
            () => MusicLyricsPreview.ColumnsWithoutLyrics(_palette), MusicLyricsLayout.Columns);
        }
        var cards = new UniformGrid { Columns = choices.Count, Margin = new Thickness(-6, 6, -6, 0), IsEnabled = S.MusicPage };
        foreach (var (name, selected, preview, choose) in choices)
        {
            var card = new RadioButton { Style = (Style)FindResource("SettingsChoice"), Content = preview(), Margin = new Thickness(6, 3, 6, 0), Tag = name, GroupName = "MusicLyricsLayout", IsChecked = selected };
            AutomationProperties.SetName(card, name);
            card.Checked += (_, _) => choose();
            cards.Children.Add(card);
        }
        var title = SettingLabel(Loc.T("布局", "Layout")); title.Margin = new Thickness(0, 12, 0, 0);
        var panel = new StackPanel();
        panel.Children.Add(title); panel.Children.Add(cards);
        return panel;
    }
    // Each player is one row, as the notices' application rows: the player's icon, its name with the arrow that opens its
    // settings, a line on how it goes, and the full control switch at the right, in a column of its own. QQ Music and Soda
    // Music have no full control of their own, so their rows carry no switch. Opened, a row shows the player's settings
    // under it.
    private void Players()
    {
        SectionTitle(Loc.T("播放来源", "Playback sources"));
        Group(IgnoredAppsRow());
        SectionTitle(Loc.T("播放器", "Players"), FullControlHeading(), help: () => Loc.T("展开一行可以看到这个播放器的具体设置。",
            "Open a player's row to see its settings."));
        Group(
            PlayerRow(MusicPlayerKind.Netease), PlayerRow(MusicPlayerKind.Cloudy), PlayerRow(MusicPlayerKind.Kugou),
            PlayerRow(MusicPlayerKind.AppleMusic), PlayerRow(MusicPlayerKind.QqMusic), PlayerRow(MusicPlayerKind.SodaMusic));
    }
    // The player rows whose settings are open, kept while the page is rebuilt after a change.
    private readonly HashSet<MusicPlayerKind> _playerOpen = [];
    // icon · name · full control: the three columns the player rows share.
    private static Grid PlayerGrid()
    {
        var row = new Grid { MinHeight = 44, Background = Brushes.Transparent };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(124) });
        return row;
    }
    // The heading at the right of the players' section title, over the full control column.
    private FrameworkElement FullControlHeading()
    {
        var info = HelpIcon(Loc.T("完整控制", "Full control"), () => Loc.T("开启后，BrimDeck 可获取更完整的播放信息，并提供更多播放控制。具体功能因播放器而异。",
            "When on, BrimDeck gets fuller playback information and offers more playback controls. The exact features vary by player."), 12);
        info.Margin = new Thickness(0);
        return new HelpHeading(TextLine(Loc.T("完整控制", "Full control"), 11, TextTertiary), info) { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 20, 0) };
    }
    // One player's row: the icon at the left, the name with the arrow and the line on how it goes at the middle, the full
    // control switch at the right; a player that needs nothing set carries the word there instead.
    private FrameworkElement PlayerRow(MusicPlayerKind kind)
    {
        string name = MusicLauncher.FullName(kind);
        var row = PlayerGrid();
        FrameworkElement icon;
        if (MusicLauncher.Art(kind) is { } art)
        {
            var picture = new Image { Source = art, Width = 20, Height = 20, Stretch = Stretch.Uniform, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            // As with the notices' application icons, drawn at 20 DIP with the best downscale filter, so its edges stay crisp.
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            icon = picture;
        }
        else icon = new Border { Child = MusicVisuals.Icon("music", 20, UI.Brush(TextSecondary)), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(icon);
        bool details = kind is MusicPlayerKind.Netease or MusicPlayerKind.Kugou;
        bool open = details && _playerOpen.Contains(kind);
        // Expand in place: a page rebuild here would discard the switch's in-flight restore and its busy state, leaving the
        // toggle stuck on the old file state until the next rebuild.
        FrameworkElement? detailView = null;
        Button? arrow = null;
        void Show(bool shown)
        {
            if (detailView is not null) detailView.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (arrow is not null) PointArrow(arrow, shown);
        }
        void Flip() { if (!_playerOpen.Remove(kind)) _playerOpen.Add(kind); Show(_playerOpen.Contains(kind)); }
        var title = TextLine(name, 13, TextPrimary); title.TextTrimming = TextTrimming.CharacterEllipsis; title.VerticalAlignment = VerticalAlignment.Center; title.ToolTip = name;
        var heading = new DockPanel { LastChildFill = false };
        title.MaxWidth = 200;
        heading.Children.Add(title);
        if (details)
        {
            arrow = ChevronButton(Loc.T("展开：", "Open: ") + name, Flip);
            PointArrow(arrow, open); arrow.Margin = new Thickness(2, 0, 0, 0);
            heading.Children.Add(arrow);
        }
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7, 12, 7) };
        labels.Children.Add(heading);
        CheckBox? toggle; TextBlock? status;
        switch (kind)
        {
            case MusicPlayerKind.Netease: (toggle, status) = NeteaseSwitch(); break;
            case MusicPlayerKind.Cloudy: (toggle, status) = CloudySwitch(name); break;
            case MusicPlayerKind.Kugou: (toggle, status) = KugouSwitch(); break;
            case MusicPlayerKind.AppleMusic: (toggle, status) = AppleMusicSwitch(name); break;
            // Neither has a full control to set: QQ Music reads its own playback, Soda Music reports it by itself.
            default:
                toggle = null; status = null;
                break;
        }
        if (status is not null) labels.Children.Add(status);
        Grid.SetColumn(labels, 1); row.Children.Add(labels);
        if (toggle is not null)
        {
            toggle.HorizontalAlignment = HorizontalAlignment.Right;
            toggle.Margin = new Thickness(0, 0, 20, 0);
            Grid.SetColumn(toggle, 2); row.Children.Add(toggle);
        }
        else
        {
            var note = SettledNote();
            Grid.SetColumn(note, 2); row.Children.Add(note);
        }
        if (!details) return row;
        var stack = new StackPanel(); stack.Children.Add(row);
        detailView = PlayerDetails(kind);
        detailView.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        stack.Children.Add(detailView);
        return stack;
    }
    // The words for a player that needs nothing set, plain text in the switches' column, its right edge on theirs.
    private FrameworkElement SettledNote()
    {
        var note = TextLine(Loc.T("无需设置", "No setup required"), 12, TextSecondary);
        note.HorizontalAlignment = HorizontalAlignment.Right; note.VerticalAlignment = VerticalAlignment.Center;
        note.Margin = new Thickness(0, 0, 20, 0);
        return note;
    }
    // Apple Music's full control: the switch against the same setting as before.
    private (CheckBox Toggle, TextBlock? Status) AppleMusicSwitch(string name)
    {
        string title = Loc.T("始终启用完整控制", "Always enable full control");
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = S.AppleMusicFullControl, IsEnabled = S.MusicPage, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name + " · " + title);
        toggle.Checked += (_, _) => { Change(s => s.AppleMusicFullControl = true, DeckRefresh.None); _app.StartMedia(); };
        toggle.Unchecked += (_, _) => { Change(s => s.AppleMusicFullControl = false, DeckRefresh.None); _app.StartMedia(); };
        return (toggle, null);
    }
    private (CheckBox Toggle, TextBlock? Status) CloudySwitch(string name)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = S.CloudyFullControl, IsEnabled = S.MusicPage, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name + " · " + Loc.T("完整控制", "Full control"));
        toggle.Checked += (_, _) => { Change(s => s.CloudyFullControl = true, DeckRefresh.None); _app.StartMedia(); };
        toggle.Unchecked += (_, _) => { Change(s => s.CloudyFullControl = false, DeckRefresh.None); _app.StartMedia(); };
        return (toggle, null);
    }
    // The settings under a player's row: NetEase's extra switch, or KuGou's note. Indented under the name, divided like the
    // page's rows.
    private FrameworkElement PlayerDetails(MusicPlayerKind kind)
    {
        var holder = new Border { Margin = new Thickness(32, 0, 0, 8) };
        var panel = new StackPanel();
        void Add(FrameworkElement row)
        {
            if (panel.Children.Count > 0) panel.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
            panel.Children.Add(row);
        }
        switch (kind)
        {
            case MusicPlayerKind.Netease:
                Add(PlayerDetailToggle(Loc.T("启动后自动启用完整控制", "Enable full control when it starts"),
                    S.NeteaseAutoFullControl, NeteaseAutoFullControl,
                    Loc.T("网易云音乐以普通方式启动后，BrimDeck 会自动将它重启一次，改为完整控制，通常需要几秒钟。", "When NetEase Cloud Music is started the normal way, BrimDeck restarts it once with full control, which usually takes a few seconds.")));
                break;
            case MusicPlayerKind.Kugou:
                Add(PlayerNoteLine(Loc.T("在酷狗“设置 › 常规设置 › 播放”中勾选“支持系统播放控件，如锁屏界面”，即可显示曲目并控制播放。启用完整控制还会显示实际播放进度和更清晰的封面，歌词随进度滚动，但需要修改酷狗的 libcef.dll，之后每次启动都是完整控制模式。",
                    "Check \"支持系统播放控件，如锁屏界面\" in KuGou's 设置 › 常规设置 › 播放 to show the track and control playback. Full control also shows the actual progress and a sharper cover, and the lyrics follow the song, but changes KuGou's libcef.dll; it then starts in full control mode every time.")));
                break;
        }
        holder.Child = panel;
        return holder;
    }
    // A paragraph in an opened player row.
    private FrameworkElement PlayerNoteLine(string text)
    {
        var note = TextLine(text, 12, TextSecondary);
        note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 10, 0, 10);
        return note;
    }
    // One setting in an opened player row: the name, the description and the toggle.
    private FrameworkElement PlayerDetailToggle(string title, bool value, Func<bool, bool> changed, string description)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = value, IsEnabled = S.MusicPage, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        toggle.Margin = new Thickness(0, 0, 20, 0);
        AutomationProperties.SetName(toggle, title);
        toggle.Checked += (_, _) => { if (changed(true)) value = true; else toggle.IsChecked = false; };
        toggle.Unchecked += (_, _) => { if (value) changed(false); value = false; };
        var about = TextLine(description, 11, TextTertiary); about.TextWrapping = TextWrapping.Wrap;
        return Row(title, toggle, about);
    }
    // Whether the ignored apps are shown under their row, kept while the row is rebuilt after an app is added or removed.
    private bool _ignoredOpen;
    // Holds the row, so that adding or removing an app rebuilds the row alone, as the app rules row does.
    private Border? _ignoredHost;

    // The applications whose playback the panel leaves out. The menu offers the apps that report playback now, and any
    // executable. An executable is added under its file name, the id most players report; a player that reports an id of
    // its own choosing is matched only while it plays and can be added from the menu then.
    private FrameworkElement IgnoredAppsRow() => _ignoredHost = new Border { Child = IgnoredAppsContent() };
    private void RefreshIgnoredApps() { if (_ignoredHost is not null) _ignoredHost.Child = IgnoredAppsContent(); }

    private FrameworkElement IgnoredAppsContent() => AppListRow(Loc.T("忽略的应用", "Ignored apps"),
        () => Loc.T("被忽略的应用播放时，面板不显示它的歌曲，来源菜单中也不列出它。“添加应用”列出正在播放或已暂停的应用，也可以浏览可执行文件。忽略浏览器会忽略其中所有网页的播放。",
            "While an ignored app plays, the panel does not show its songs and the source menu leaves it out. \"Add app\" lists the apps that are playing or paused, or browse for an executable. Ignoring a browser ignores playback in all its pages."),
        Loc.T("展开忽略的应用", "Show ignored apps"), Loc.T("添加要忽略的应用", "Add an app to ignore"),
        [.. S.IgnoredMediaApps.OrderBy(IsCloudyApp).Select(IgnoredAppLine)], IgnoredAppMenu, _ignoredOpen, open => _ignoredOpen = open);

    private static bool IsCloudyApp(IgnoredMediaApp app) =>
        MediaAppTarget.SessionOf(app.AppId, "Cloudy") || string.Equals(app.Name, "Cloudy", StringComparison.OrdinalIgnoreCase);

    private FrameworkElement IgnoredAppLine(IgnoredMediaApp app)
    {
        string name = app.Name.Length > 0 ? app.Name : app.AppId;
        return AppLine(name, IgnoredAppDetail(app), app.Path, app.Path.Length > 0 ? app.Path : app.AppId, () =>
        {
            Change(s => s.IgnoredMediaApps.RemoveAll(entry => string.Equals(entry.AppId, app.AppId, StringComparison.OrdinalIgnoreCase)));
            RefreshIgnoredApps();
        });
    }

    // The executable's file name when it is known, otherwise the id the app's media session reports.
    private static string IgnoredAppDetail(IgnoredMediaApp app) => app.Path.Length > 0 ? System.IO.Path.GetFileName(app.Path) : app.AppId;

    private void IgnoredAppMenu(Button anchor)
    {
        var menu = AppMenu(anchor);
        var apps = (((App)Application.Current).Media?.DetectedApps() ?? [])
            .Where(app => !S.IgnoredMediaApps.Any(entry => string.Equals(entry.AppId, app.AppId, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(IsCloudyApp).ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        foreach (var app in apps)
            menu.Items.Add(AppMenuItem(app.Name, IgnoredAppDetail(app), app.Path, () =>
            {
                Change(s => s.IgnoredMediaApps.Add(app));
                RefreshIgnoredApps();
            }));
        if (apps.Count == 0) menu.Items.Add(new MenuItem { Header = Loc.T("没有正在播放的应用", "No app is playing"), IsEnabled = false });
        AddBrowseItem(menu, Loc.T("选择要忽略的应用", "Choose an app to ignore"), path =>
        {
            var app = new IgnoredMediaApp(System.IO.Path.GetFileName(path), AppName(System.IO.Path.GetFileNameWithoutExtension(path), path), path);
            if (S.IgnoredMediaApps.Any(entry => string.Equals(entry.AppId, app.AppId, StringComparison.OrdinalIgnoreCase))) return;
            Change(s => s.IgnoredMediaApps.Add(app));
            RefreshIgnoredApps();
        });
        menu.IsOpen = true;
    }

    // A line of small text between a player's title and its settings; last: the player has no settings, so the line ends the
    // section with a group's spacing.
    private void PlayerNote(string text, bool last = false)
    {
        var note = TextLine(text, 11, TextTertiary);
        note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 0, 0, last ? 28 : 8); Target.Children.Add(note);
    }
    // KuGou's full control as one switch, since a changed libcef.dll makes every start of KuGou a full control start. On: after
    // the explanation the file is changed and a running KuGou restarts; off: the file is restored and KuGou keeps running until
    // its next start. A line beneath only when something needs saying. It follows the player while the page is open.
    private (CheckBox Toggle, TextBlock Status) KugouSwitch()
    {
        var app = (App)Application.Current;
        string title = Loc.T("始终启用完整控制", "Always enable full control");
        // The file is read when the page opens: here for the switch, and by media to change it again when an update left it
        // original while the setting is on. A file another tool or an earlier change left changed is on as well: KuGou starts
        // with full control either way.
        var read = app.Media?.KugouState ?? Native.KugouInstall.State();
        app.Media?.CheckKugouInstall(now: true);
        bool changed = read == LibcefPatchState.Patched;
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = S.KugouFullControl || changed, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);
        var note = TextLine("", 11, TextTertiary); note.TextWrapping = TextWrapping.Wrap;
        bool busy = false, quiet = false;
        string? failure = null;
        async Task Switch(bool on)
        {
            if (quiet) return;
            if (on && new KugouControlWindow(S.Theme) { Owner = this }.ShowModal() != true) { Set(false); return; }
            busy = true; failure = null; Update();
            try
            {
                if (on)
                {
                    failure = app.Media is { } media ? await media.EnableKugouFullControlAsync(start: false)
                        : await Task.Run(async () => { await Native.KugouInstall.EnableAsync(false, CancellationToken.None); return (string?)null; });
                    if (failure is not null) Set(false);
                    else { Change(s => s.KugouFullControl = true, DeckRefresh.None); app.StartMedia(); }
                }
                else
                {
                    // The flag is synced before the file is restored, so the check that follows will not write the patch back.
                    Change(s => s.KugouFullControl = false, DeckRefresh.None);
                    app.StartMedia();
                    await Task.Run(() => Native.KugouInstall.ChangeFileAsync(false, CancellationToken.None));
                }
            }
            catch (Exception ex) { failure = ex.Message; if (on) Set(false); }
            finally { busy = false; app.Media?.CheckKugouInstall(now: true); Update(); }
        }
        // Moves the switch without acting on it.
        void Set(bool on) { quiet = true; toggle.IsChecked = on; quiet = false; }
        toggle.Checked += async (_, _) => await Switch(true);
        toggle.Unchecked += async (_, _) => await Switch(false);
        void Update()
        {
            var media = app.Media;
            var state = media is not null ? media.KugouState ?? read : Native.KugouInstall.State();
            bool working = busy || media is { RestartingKugou: true };
            bool supported = state is LibcefPatchState.Original or LibcefPatchState.Patched or LibcefPatchState.Partial;
            toggle.IsEnabled = supported && !working && S.MusicPage;
            string? error = working ? null : failure ?? media?.KugouError;
            // The port follows the file only from KuGou's next start.
            bool pending = supported && (state == LibcefPatchState.Patched) != (media is { KugouFullControl: true }) && Native.KugouInstall.Running();
            note.Text = working ? Loc.T("正在处理…", "Working…")
                : error is not null ? Loc.T("启用失败：", "Could not turn on: ") + error
                : state is null ? Loc.T("未安装酷狗音乐", "KuGou Music is not installed")
                : !supported ? Loc.T("不支持此版本", "This version is not supported")
                : pending ? Loc.T("酷狗重启后生效", "Takes effect when KuGou restarts") : "";
            note.Foreground = UI.Brush(error is not null || state is not null && !supported ? _palette.Negative : TextTertiary);
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Changed() => Dispatcher.BeginInvoke(Update);
        Update();
        toggle.Loaded += (_, _) => app.MediaChanged += Changed;
        toggle.Unloaded += (_, _) => app.MediaChanged -= Changed;
        return (toggle, note);
    }
    // NetEase Cloud Music's full control as one switch, the same shape as KuGou's: a changed libcef.dll makes every start a full
    // control start. On: after the explanation the file is changed and a running player restarts; off: the file is restored and the
    // player keeps running until its next start.
    private (CheckBox Toggle, TextBlock Status) NeteaseSwitch()
    {
        var app = (App)Application.Current;
        string title = Loc.T("始终启用完整控制", "Always enable full control");
        // Read when the page opens, as KuGou's.
        var read = app.Media?.NeteasePatchState ?? Native.NeteaseInstall.State();
        app.Media?.CheckNeteaseFile();
        bool changed = read == LibcefPatchState.Patched;
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = S.NeteaseFullControl || changed, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title);
        var note = TextLine("", 11, TextTertiary); note.TextWrapping = TextWrapping.Wrap;
        bool busy = false, quiet = false;
        string? failure = null;
        async Task Switch(bool on)
        {
            if (quiet) return;
            if (on && new NeteaseFileControlWindow(S.Theme) { Owner = this }.ShowModal() != true) { Set(false); return; }
            busy = true; failure = null; Update();
            try
            {
                if (on)
                {
                    failure = app.Media is { } media ? await media.EnableNeteaseFileControlAsync()
                        : await Task.Run(async () => { await Native.NeteaseInstall.EnableAsync(false, CancellationToken.None); return (string?)null; });
                    if (failure is not null) Set(false);
                    else { Change(s => s.NeteaseFullControl = true, DeckRefresh.None); app.StartMedia(); }
                }
                else
                {
                    Change(s => s.NeteaseFullControl = false, DeckRefresh.None);
                    app.StartMedia();
                    if (app.Media is { } media) await media.DisableNeteaseFileControlAsync();
                    else await Task.Run(() => Native.NeteaseInstall.ChangeFileAsync(false, CancellationToken.None));
                }
            }
            catch (Exception ex) { failure = ex.Message; if (on) Set(false); }
            finally { busy = false; Update(); }
        }
        void Set(bool on) { quiet = true; toggle.IsChecked = on; quiet = false; }
        toggle.Checked += async (_, _) => await Switch(true);
        toggle.Unchecked += async (_, _) => await Switch(false);
        void Update()
        {
            var media = app.Media;
            var state = media is not null ? media.NeteasePatchState ?? read : Native.NeteaseInstall.State();
            bool working = busy || media is { RestartingNetease: true };
            bool supported = state is LibcefPatchState.Original or LibcefPatchState.Patched or LibcefPatchState.Partial;
            // With media on, a null state there may only mean the source has not read the file yet; media.NeteaseInstalled
            // answers whether it is installed. With media off, the state read above is null only when not installed.
            bool installed = media is not null ? media.NeteaseInstalled : state is not null;
            toggle.IsEnabled = (supported || state is null && installed) && !working && S.MusicPage;
            string? error = working ? null : failure;
            // The port follows the file only from NetEase's next start.
            bool pending = supported && (state == LibcefPatchState.Patched) != (media is { NeteaseFullControl: true }) && Native.NeteaseInstall.Running();
            note.Text = working ? Loc.T("正在处理…", "Working…")
                : error is not null ? Loc.T("启用失败：", "Could not turn on: ") + error
                : !installed ? Loc.T("未安装网易云音乐", "NetEase Cloud Music is not installed")
                : state is not null && !supported ? Loc.T("不支持此版本", "This version is not supported")
                : pending ? Loc.T("网易云重启后生效", "Takes effect when NetEase Cloud Music restarts") : "";
            note.Foreground = UI.Brush(error is not null || state is not null && !supported ? _palette.Negative : TextTertiary);
            note.Visibility = note.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        void Changed() => Dispatcher.BeginInvoke(Update);
        Update();
        toggle.Loaded += (_, _) => app.MediaChanged += Changed;
        toggle.Unloaded += (_, _) => app.MediaChanged -= Changed;
        return (toggle, note);
    }
    // Switching it on is confirmed with the explanation of the debugging port; declining restores just the switch.
    private bool NeteaseAutoFullControl(bool on)
    {
        if (on && new NeteaseControlWindow(S.Theme, NeteaseControlAction.Auto) { Owner = this }.ShowModal() != true)
            return false;
        Change(s => s.NeteaseAutoFullControl = on);
        return true;
    }
    private void MusicSizeControls()
    {
        var dimensions = new Grid { Margin = new Thickness(0, 8, 0, 0) }; dimensions.ColumnDefinitions.Add(new()); dimensions.ColumnDefinitions.Add(new());
        var width = Dimension(Loc.T("宽度", "Width"), S.MusicWidth, 440, 1200, value => Resize(s => s.MusicWidth = value, DeckPage.Music), out var showWidth); width.Margin = new Thickness(0, 0, 20, 0); dimensions.Children.Add(width);
        var height = Dimension(Loc.T("高度", "Height"), S.MusicHeight, 140, 400, value => Resize(s => s.MusicHeight = value, DeckPage.Music), out var showHeight); height.Margin = new Thickness(20, 0, 0, 0); Grid.SetColumn(height, 1); dimensions.Children.Add(height);
        Target.Children.Add(dimensions);
        var sizes = KeepPreview(new UniformGrid { Columns = 3, Width = 292 });
        foreach (var size in Enum.GetValues<PanelSize>())
        {
            var (w, h) = MusicSizes.For(size);
            var choice = new RadioButton { Style = (Style)FindResource("SettingsSegment"), Content = PanelSizes.Name(size), GroupName = "MusicSize", IsChecked = (S.MusicWidth, S.MusicHeight) == (w, h) };
            AutomationProperties.SetName(choice, Loc.T("音乐快捷尺寸 ", "Music quick size ") + PanelSizes.Name(size)); choice.Checked += (_, _) => { Resize(s => { s.MusicWidth = w; s.MusicHeight = h; }, DeckPage.Music); showWidth(S.MusicWidth); showHeight(S.MusicHeight); }; sizes.Children.Add(choice);
        }
        QuickSizeRow(sizes);
    }

    // Where a track change's title shows, offered while it shows at all: the whole island, or the music part's place only.
    private FrameworkElement TrackNoticePlace() =>
        MusicChoice(Loc.T("切歌提示位置", "Track change shows in"), S.MusicTrackNoticeInPart, [(false, Loc.T("整个岛", "Whole island")), (true, Loc.T("音乐区域", "Music area"))],
            v => Change(s => s.MusicTrackNoticeInPart = v, DeckRefresh.None),
            help: Loc.T("选择“音乐区域”时，歌名和歌手在音乐区域的文字位置显示几秒，代替歌词，之后恢复。“中间文字”为“无”时仍显示在整个岛上。",
                "With Music area, the title and artist show for a few seconds where the music part's words are, in place of the lyric, which then comes back. With Middle text set to None, they still show across the whole island."), width: 200);
}
