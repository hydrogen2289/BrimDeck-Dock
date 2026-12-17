using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;

namespace BrimDeck;

// "提示样式" on the "Agent" page: one row for each moment of a session (AgentMoment) with how it shows: not at all, as words alone
// (level 1), as the general level 2 or 3 of the notices' "通用" page, or flashing or staying with a look of its own, whose controls
// open under the row as a form of two columns. With styles of the user's (DeckSettings.AgentStyles) there are tabs for them, the
// default first, and the tools turned on that use the selected one (DeckSettings.AgentStyleOf); with the default alone every tool
// uses it, and neither shows. The controls are the "通用" page's own (NoticeSegments, LightSwatches, SoundCombo).
public sealed partial class SettingsWindow
{
    // The style whose tab is selected (AgentStyle.Id): the window's state, not a setting. One that is gone selects the default.
    private string? _agentStyleShown;
    // Set to open the selected style's name for editing when the section is next built (the rendering of this page for checking).
    private bool _agentStyleRenaming;

    private static readonly AgentMoment[] AgentMoments = [AgentMoment.Start, AgentMoment.Done, AgentMoment.Approval, AgentMoment.Question];

    // The moments' names take a column of their own, the words after them lining up; the "发送示例" button takes the last one.
    private static double MomentNameWidth => Loc.IsEnglish ? 120 : 88;
    private const double MomentGap = 14, MomentSampleWidth = 28, LookSliderWidth = 220;
    // The effect's segments, as wide as on the notices' "General" page, where "Glow + liquid" needs a little more to stay on one line.
    private static double EffectWidth => Loc.IsEnglish ? 312 : 280;

    private static string MomentName(AgentMoment moment) => moment switch
    {
        AgentMoment.Start => Loc.T("开始处理指令", "New prompt"),
        AgentMoment.Done => Loc.T("本轮完成", "Turn finished"),
        AgentMoment.Approval => Loc.T("等待审批", "Needs approval"),
        _ => Loc.T("等待回答", "Asks a question")
    };

    private static string MomentText(AgentMoment moment) => moment switch
    {
        AgentMoment.Start => Loc.T("工具开始处理一条新指令时，显示这条指令。", "When the tool starts on a new prompt, with the prompt."),
        AgentMoment.Done => Loc.T("工具完成一轮对话或因出错停止时。", "When the tool finishes a turn or stops with an error."),
        AgentMoment.Approval => Loc.T("工具运行命令或修改文件前请求许可时。", "When the tool asks for permission before it runs a command or changes a file."),
        _ => Loc.T("工具向你提问时。", "When the tool asks you a question.")
    };

    // The choices of a moment's list, in this order: not shown, words alone, the general level 2, the general level 3, and a look
    // of its own flashing or staying.
    private static string[] MomentModes =>
    [
        Loc.T("不提示", "None"), Loc.T("仅显示文字", "Text only"), Loc.T("通用样式 · 闪动", "General · Flash"), Loc.T("通用样式 · 常驻", "General · Stay"),
        Loc.T("单独设置 · 闪动", "Its own · Flash"), Loc.T("单独设置 · 常驻", "Its own · Stay")
    ];

    private static int MomentMode(AgentMomentLook look) => look.Show switch
    {
        AgentShow.None => 0, AgentShow.Text => 1,
        AgentShow.Flash => look.Own ? 4 : 2,
        _ => look.Own ? 5 : 3
    };

    private static string StyleName(AgentStyle style) => style.IsDefault ? Loc.T("默认", "Default") : style.Name;

    // How long a look of its own stays at most, as its slider shows it.
    private static string StayText(double seconds) => seconds < 60
        ? Loc.T($"{seconds:0} 秒", $"{seconds:0} s")
        : Loc.T($"{seconds / 60:0} 分钟", $"{seconds / 60:0} min");

    // on: the tools found and turned on, in the catalog's order.
    private void AgentStylesSection(IReadOnlyList<AgentHarness> on)
    {
        var styles = S.AgentStyles is { Count: > 0 } kept ? kept : [AgentStyle.Default()];
        var style = styles.FirstOrDefault(known => known.Id == _agentStyleShown) ?? styles[0];
        _agentStyleShown = style.Id;

        var add = TextAction(Loc.T("＋ 新建样式", "＋ New style"), NewStyle, 11.5);
        add.Margin = new Thickness(0, 0, -7, 0);
        // Each line short enough for the description's width (320), so that none breaks with a word or two left over.
        SectionTitle(Loc.T("提示样式", "Notice styles"), add, () => Loc.T(
            "每个工具使用一个样式，新开启的工具使用“默认”。\n\n仅显示文字：显示几秒图标和文字，没有声音，形态同通知的轻提示。\n闪动：播放一次效果和提示音，随后恢复原样。\n常驻：留在岛上定时闪动，直到处理或超过最长停留时间。\n\n通用样式即通知“通用”页中闪动与常驻的设置。",
            "Each tool uses one style; a tool just turned on uses “Default”.\n\nText only: the icon and words for a few seconds, no sound; moves as Subtle does.\nFlash: the effect and sound play once, then it goes back.\nStay: it stays and flashes until handled or the longest stay is over.\n\nThe general style is Flash and Stay on the notices’ “General” page."));

        // Choosing a tab moves the selection among the tabs and slides the style's rows (StyleBody) over, the old ones leaving
        // toward the side of the tab left and the new ones coming in from the other; neither the tabs nor the page are built again.
        var body = new Grid();
        void Refresh()
        {
            if (StyleShown() is { } now) SlideStyleBody(body, StyleBody(now, on, Refresh), 0);
        }
        body.Children.Add(StyleBody(style, on, Refresh));
        if (styles.Count > 1)
        {
            var tabs = StyleTabs(styles, style, on, id =>
            {
                var all = S.AgentStyles ?? [];
                int from = all.FindIndex(known => known.Id == _agentStyleShown), to = all.FindIndex(known => known.Id == id);
                if (to < 0) return false;
                _agentStyleShown = id;
                SlideStyleBody(body, StyleBody(all[to], on, Refresh), to > from ? 1 : -1);
                return true;
            });
            // The selected tab's underline lies on the hairline under the tabs, so the tabs are drawn over it.
            Panel.SetZIndex(tabs, 1);
            Group(tabs, body);
        }
        else Group(body);
    }

    // The style whose tab is selected, as the settings hold it now.
    private AgentStyle? StyleShown() => S.AgentStyles?.FirstOrDefault(known => known.Id == _agentStyleShown);

    // The rows of a style: with styles of the user's, the tools that use it, then one row for each moment, with the dividers
    // that Group draws between rows. refresh builds them again in place, for a tool added or taken away.
    private StackPanel StyleBody(AgentStyle style, IReadOnlyList<AgentHarness> on, Action refresh)
    {
        var users = on.Where(harness => S.AgentStyleFor(harness.Id).Id == style.Id).ToList();
        var rows = new List<FrameworkElement>();
        if ((S.AgentStyles?.Count ?? 1) > 1) rows.Add(StyleUsers(style, on, users, refresh));
        foreach (var moment in AgentMoments) rows.Add(MomentRow(style, moment, users.FirstOrDefault()));
        var panel = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
        foreach (var row in rows)
        {
            if (panel.Children.Count > 0) panel.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
            panel.Children.Add(row);
        }
        return panel;
    }

    // Puts fresh in place of the rows shown. direction 1 or -1: both move together by the body's width (1: toward the left), the
    // body's height following from the old rows' to the new ones', in 280 ms, the body clipping them only while they move; 0, or
    // the window's animations off: at once. A change while a slide is under way ends that slide first.
    private static void SlideStyleBody(Grid body, StackPanel fresh, int direction)
    {
        // Only the transforms set here move; an element without one has the shared, frozen identity.
        foreach (var moving in body.Children.OfType<FrameworkElement>())
            if (moving.RenderTransform is TranslateTransform { IsFrozen: false } shift) shift.BeginAnimation(TranslateTransform.XProperty, null);
        body.BeginAnimation(FrameworkElement.HeightProperty, null);
        while (body.Children.Count > 1) body.Children.RemoveAt(0);
        var old = (FrameworkElement)body.Children[0];
        double width = body.ActualWidth, height = body.ActualHeight;
        if (direction == 0 || !Soft.Enabled || width <= 0)
        {
            body.Children.Clear(); body.Children.Add(fresh); body.Height = double.NaN; body.ClipToBounds = false;
            return;
        }
        fresh.Measure(new Size(width, double.PositiveInfinity));
        double next = fresh.DesiredSize.Height;
        var leaving = new TranslateTransform();
        old.RenderTransform = leaving; old.VerticalAlignment = VerticalAlignment.Top; old.IsHitTestVisible = false;
        var arriving = new TranslateTransform(direction * width, 0);
        fresh.RenderTransform = arriving;
        body.Children.Add(fresh);
        body.ClipToBounds = true;
        const int Duration = 280;
        var come = Soft.Fade(direction * width, 0, Duration, Soft.Out);
        come.Completed += (_, _) =>
        {
            if (!body.Children.Contains(fresh)) return;
            body.Children.Remove(old);
            arriving.BeginAnimation(TranslateTransform.XProperty, null); arriving.X = 0;
            body.BeginAnimation(FrameworkElement.HeightProperty, null); body.Height = double.NaN;
            body.ClipToBounds = false;
        };
        leaving.BeginAnimation(TranslateTransform.XProperty, Soft.Fade(0, -direction * width, Duration, Soft.Out));
        arriving.BeginAnimation(TranslateTransform.XProperty, come);
        body.BeginAnimation(FrameworkElement.HeightProperty, Soft.Fade(height, next, Duration, Soft.Out));
    }

    // A plain text button: the window's button without a frame, a faint fill under the pointer.
    private Button TextAction(string text, Action action, double size = 12)
    {
        var button = ActionButton(text, action);
        button.Padding = new Thickness(7, 4, 7, 4); button.FontSize = size; button.VerticalAlignment = VerticalAlignment.Center;
        return button;
    }

    // Changes the style with this id, found again in the copy of the settings that Change edits.
    private void EditStyle(string id, Action<AgentStyle> edit) => Change(s =>
    {
        if (s.AgentStyles?.FirstOrDefault(style => style.Id == id) is { } style) edit(style);
    });

    // ----- The tabs -----

    // One tab for each style, and "重命名" and "删除" at the right while a style of the user's is selected (kept in their place,
    // only hidden, for the default). The tabs are built once: choosing one moves the selection (chosen says whether it took), and
    // each tab is as wide as its name in the selected weight, so that nothing moves when the selection does. Renaming turns the
    // selected tab into a text field: Enter or leaving it keeps the name, Escape leaves it as it was.
    private FrameworkElement StyleTabs(IReadOnlyList<AgentStyle> styles, AgentStyle shown, IReadOnlyList<AgentHarness> on, Func<string, bool> chosen)
    {
        var row = new DockPanel { MinHeight = 40 };
        var strip = new WrapPanel { VerticalAlignment = VerticalAlignment.Bottom };
        var tabs = new Dictionary<string, (Grid Place, Button Tab, TextBlock[] Words, Border Line)>(StringComparer.Ordinal);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var renameButton = TextAction(Loc.T("重命名", "Rename"), () =>
        {
            if (StyleShown() is { IsDefault: false } now && tabs.TryGetValue(now.Id, out var tab))
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => RenameField(tab.Place, tab.Tab, tab.Words, now, strip, true));
        });
        renameButton.Margin = new Thickness(0, 0, 2, 0);
        var delete = TextAction(Loc.T("删除", "Delete"), () =>
        {
            if (StyleShown() is { IsDefault: false } now) DeleteStyle(now, [.. on.Where(harness => S.AgentStyleFor(harness.Id).Id == now.Id)]);
        });
        delete.Margin = new Thickness(0, 0, -7, 0);
        actions.Children.Add(renameButton); actions.Children.Add(delete);
        DockPanel.SetDock(actions, Dock.Right); row.Children.Add(actions);

        void Select(string id)
        {
            foreach (var (known, (_, tab, _, line)) in tabs)
            {
                bool selected = known == id;
                tab.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
                if (selected) tab.SetResourceReference(Control.ForegroundProperty, "SettingsTextPrimary"); else tab.ClearValue(Control.ForegroundProperty);
                AutomationProperties.SetItemStatus(tab, selected ? Loc.T("已选择", "Selected") : "");
                line.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
            }
            actions.Visibility = id == AgentStyle.DefaultId ? Visibility.Hidden : Visibility.Visible;
        }
        foreach (var style in styles)
        {
            string id = style.Id, name = StyleName(style);
            TextBlock Words() => new BrowserLabel() { Text = name, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 240 };
            // An unseen copy in the selected weight holds the tab's width.
            var sizer = Words(); sizer.FontWeight = FontWeights.SemiBold; sizer.Visibility = Visibility.Hidden;
            var words = Words();
            var content = new Grid(); content.Children.Add(sizer); content.Children.Add(words);
            var tab = new Button { Content = content, Style = (Style)FindResource("SettingsGlyphButton"), FontSize = 13, Height = 40 };
            AutomationProperties.SetName(tab, name);
            if (name.Length > 16) tab.ToolTip = name;
            tab.Click += (_, _) => { if (_agentStyleShown != id && chosen(id)) Select(id); };
            var place = new Grid { Margin = new Thickness(0, 0, 22, 0) };
            place.Children.Add(tab);
            var line = new Border { Height = 2, CornerRadius = new CornerRadius(1), Background = UI.Brush(_palette.Accent), VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, -1), IsHitTestVisible = false };
            place.Children.Add(line);
            strip.Children.Add(place);
            tabs[id] = (place, tab, [sizer, words], line);
        }
        row.Children.Add(strip);
        Select(shown.Id);
        if (_agentStyleRenaming && !shown.IsDefault && tabs.TryGetValue(shown.Id, out var renamed))
        {
            _agentStyleRenaming = false;
            RenameField(renamed.Place, renamed.Tab, renamed.Words, shown, strip, false);
        }
        return row;
    }

    // Turns the selected style's tab into a field for its name, until Enter or leaving it keeps the name or Escape leaves it as
    // it was; the field then goes and the tab comes back. focus: the field takes the keyboard focus with its words selected.
    private void RenameField(Grid place, Button tab, TextBlock[] words, AgentStyle style, Panel strip, bool focus)
    {
        if (place.Visibility != Visibility.Visible) return;
        string id = style.Id, name = style.Name;
        var box = new TextBox { Style = (Style)FindResource("SettingsField"), Height = 28, FontSize = 12.5, Padding = new Thickness(6, 0, 6, 0), Width = 220,
            MaxLength = AgentStyle.MaxName, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 22, 6), Text = name };
        AutomationProperties.SetName(box, Loc.T("样式名称", "Style name"));
        strip.Children.Insert(strip.Children.IndexOf(place) + 1, box);
        place.Visibility = Visibility.Collapsed;
        bool editing = true;
        void Finish(bool keep)
        {
            if (!editing) return;
            editing = false;
            string text = box.Text.Trim();
            if (text.Length > AgentStyle.MaxName) text = text[..AgentStyle.MaxName];
            strip.Children.Remove(box); place.Visibility = Visibility.Visible;
            if (!keep || text.Length == 0 || text == name) return;
            foreach (var line in words) line.Text = text;
            AutomationProperties.SetName(tab, text);
            tab.ToolTip = text.Length > 16 ? text : null;
            EditStyle(id, found => found.Name = text);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); tab.Focus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { Finish(false); tab.Focus(); e.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => Finish(true);
        if (focus) { box.Focus(); box.SelectAll(); }
        else
        {
            box.CaretIndex = box.Text.Length;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => { if (box.IsVisible) { box.Focus(); box.SelectAll(); } });
        }
    }

    // A style whose moments are the default's, named "样式 N" with the first N not taken, selected at once.
    private void NewStyle()
    {
        var styles = S.AgentStyles ?? [];
        int n = Math.Max(1, styles.Count);
        while (styles.Any(style => style.Name == Loc.T($"样式 {n}", $"Style {n}"))) n++;
        var made = AgentStyle.Default();
        made.Id = Guid.NewGuid().ToString("N"); made.Name = Loc.T($"样式 {n}", $"Style {n}");
        Change(s => s.AgentStyles.Add(made.Copy()));
        _agentStyleShown = made.Id;
        ShowPage(_page);
    }

    // Removes a style of the user's after asking, as the window asks before it deletes a profile or a theme; the tools that used
    // it use the default again.
    private void DeleteStyle(AgentStyle style, IReadOnlyList<AgentHarness> users)
    {
        string text = Loc.T($"确定删除“{style.Name}”吗？", $"Delete “{style.Name}”?");
        if (users.Count > 0)
            text += Environment.NewLine + Loc.T($"使用它的工具（{string.Join("、", users.Select(user => user.Name))}）将改用“默认”。",
                $"The tools that use it ({string.Join(", ", users.Select(user => user.Name))}) will use “Default”.");
        if (!Confirm(Loc.T("删除样式", "Delete style"), text, Loc.T("删除", "Delete"))) return;
        string id = style.Id;
        Change(s =>
        {
            s.AgentStyles.RemoveAll(known => known.Id == id);
            foreach (var tool in s.AgentStyleOf.Where(pair => pair.Value == id).Select(pair => pair.Key).ToList()) s.AgentStyleOf.Remove(tool);
        });
        _agentStyleShown = AgentStyle.DefaultId;
        ShowPage(_page);
    }

    // ----- The tools that use the selected style -----

    // "使用此样式的工具" with each tool of on that uses the style under it (its icon and name, and in a style of the user's a ✕
    // that puts it back on the default), and "＋ 添加工具" at the right while some tool of on uses another style. Only the tools
    // turned on are listed: one turned off or taken off this PC keeps its style, and is listed again once it is on.
    private FrameworkElement StyleUsers(AgentStyle style, IReadOnlyList<AgentHarness> on, IReadOnlyList<AgentHarness> users, Action refresh)
    {
        var row = new DockPanel { Margin = new Thickness(0, 12, 0, 12) };
        var others = on.Where(harness => !users.Contains(harness)).ToList();
        if (others.Count > 0)
        {
            var add = AddToolButton(style, others, refresh);
            add.VerticalAlignment = VerticalAlignment.Top; add.Margin = new Thickness(16, -3, -7, 0);
            DockPanel.SetDock(add, Dock.Right); row.Children.Add(add);
        }
        var left = new StackPanel();
        left.Children.Add(TextLine(Loc.T("使用此样式的工具", "Tools using this style"), 13, TextPrimary, FontWeights.SemiBold));
        if (users.Count == 0)
        {
            var none = TextLine(on.Count == 0 ? Loc.T("尚未开启任何工具。", "No tool is turned on yet.") : Loc.T("暂无工具使用此样式。", "No tool uses this style yet."), 12, TextTertiary);
            none.Margin = new Thickness(0, 6, 0, 0);
            left.Children.Add(none);
        }
        else
        {
            var items = new WrapPanel { Margin = new Thickness(0, 6, 0, -6) };
            foreach (var user in users)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 6) };
                var icon = NoticeAppIcon(user.Name, _app.Agents?.ToolIcon(user.Id) ?? AgentIcons.Ref(user.Id), 16, _app.Notices);
                icon.Margin = IconBesideWords(6); icon.VerticalAlignment = VerticalAlignment.Center;
                item.Children.Add(icon);
                var name = TextLine(user.Name, 12, TextPrimary); name.VerticalAlignment = VerticalAlignment.Center;
                item.Children.Add(name);
                if (!style.IsDefault)
                {
                    string tool = user.Id;
                    var drop = GlyphButton("M 0.5,0.5 L 7.5,7.5 M 7.5,0.5 L 0.5,7.5", 8, 8, Loc.T("移除 ", "Remove ") + user.Name, () =>
                    {
                        Change(s => s.AgentStyleOf.Remove(tool));
                        refresh();
                    });
                    drop.Width = 18; drop.Height = 18; drop.Margin = new Thickness(3, 1, -5, 0); drop.VerticalAlignment = VerticalAlignment.Center;
                    drop.ToolTip = Loc.T("移除，改用“默认”", "Remove; it uses “Default” again");
                    if (drop.Content is Shape cross) cross.StrokeThickness = 1.2;
                    item.Children.Add(drop);
                }
                items.Children.Add(item);
            }
            left.Children.Add(items);
        }
        row.Children.Add(left);
        return row;
    }

    // A 16 DIP icon centred beside a line of words sits higher than their capitals (whose middle is below the line's, the line
    // keeping room for descenders): it is moved down by 0.75 DIP, measured at 150% on Claude Code, Command Code and ZCode.
    private static Thickness IconBesideWords(double gap) => new(0, 1.5, gap, 0);

    // "＋ 添加工具": opens the menu of the tools that use another style, its right edge under the button's.
    private Button AddToolButton(AgentStyle style, IReadOnlyList<AgentHarness> others, Action refresh)
    {
        Button? add = null;
        add = TextAction(Loc.T("＋ 添加工具", "＋ Add a tool"), () =>
        {
            var popup = new Popup
            {
                PlacementTarget = add, Placement = PlacementMode.Custom, StaysOpen = false, AllowsTransparency = true,
                CustomPopupPlacementCallback = (size, target, _) => [new CustomPopupPlacement(new Point(target.Width - size.Width, target.Height + 4), PopupPrimaryAxis.Horizontal)]
            };
            popup.Child = AgentStyleMenu(others, tool =>
            {
                popup.IsOpen = false;
                string id = tool.Id, chosen = style.Id;
                Change(s => { if (chosen == AgentStyle.DefaultId) s.AgentStyleOf.Remove(id); else s.AgentStyleOf[id] = chosen; });
                refresh();
            });
            popup.IsOpen = true;
        });
        AutomationProperties.SetName(add, Loc.T("添加工具", "Add a tool")); AutomationProperties.SetAutomationId(add, "AgentStyleAdd");
        return add;
    }

    // The menu of "＋ 添加工具": each tool with its icon, its name and the style it uses now. Apart from its popup, so that the
    // rendering of this page for checking can draw it.
    private Border AgentStyleMenu(IReadOnlyList<AgentHarness> others, Action<AgentHarness> chosen)
    {
        var items = new StackPanel();
        foreach (var tool in others)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = NoticeAppIcon(tool.Name, _app.Agents?.ToolIcon(tool.Id) ?? AgentIcons.Ref(tool.Id), 16, _app.Notices); icon.Margin = IconBesideWords(8); icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
            var name = TextLine(tool.Name, 12.5, TextPrimary); name.VerticalAlignment = VerticalAlignment.Center; name.TextTrimming = TextTrimming.CharacterEllipsis;
            Grid.SetColumn(name, 1); grid.Children.Add(name);
            string now = StyleName(S.AgentStyleFor(tool.Id));
            var uses = TextLine(now, 11.5, TextTertiary); uses.VerticalAlignment = VerticalAlignment.Center; uses.Margin = new Thickness(18, 0, 0, 0);
            uses.TextTrimming = TextTrimming.CharacterEllipsis; uses.MaxWidth = 160;
            Grid.SetColumn(uses, 2); grid.Children.Add(uses);
            var item = ActionButton("", () => chosen(tool)); item.Content = grid;
            item.HorizontalContentAlignment = HorizontalAlignment.Stretch; item.Height = 32; item.Padding = new Thickness(8, 0, 8, 0);
            AutomationProperties.SetName(item, tool.Name + Loc.T("（", " (") + now + Loc.T("）", ")"));
            items.Children.Add(item);
        }
        return new Border { Child = items, MinWidth = 236, Background = UI.Brush(_palette.Popup), BorderBrush = UI.Brush(_palette.Border), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(5) };
    }

    // ----- The moments -----

    // One moment on one line: its name, what it is, the list of how it shows, and "发送示例" (a play mark) while it shows. A look of
    // its own opens its form under the line. sample: the tool the example names, or none. A choice in the list builds this moment
    // again in its place, not the page.
    private FrameworkElement MomentRow(AgentStyle style, AgentMoment moment, AgentHarness? sample)
    {
        var holder = new Border();
        holder.Child = MomentBody(holder, style, moment, sample, false);
        return holder;
    }

    // What MomentRow holds. focus: give the list the keyboard focus once it shows (it had it when a choice built it again).
    private FrameworkElement MomentBody(Border holder, AgentStyle style, AgentMoment moment, AgentHarness? sample, bool focus)
    {
        var look = style.Of(moment);
        string name = MomentName(moment), id = style.Id;
        var row = new Grid { MinHeight = 46 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MomentNameWidth + MomentGap) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MomentSampleWidth + MomentGap) });

        var title = TextLine(name, 13, TextPrimary, FontWeights.SemiBold); title.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        var about = TextLine(MomentText(moment), 12, TextSecondary);
        about.TextWrapping = TextWrapping.Wrap; about.VerticalAlignment = VerticalAlignment.Center; about.Margin = new Thickness(0, 6, MomentGap, 6);
        Grid.SetColumn(about, 1); row.Children.Add(about);
        ComboBox? combo = null;
        combo = ProfileCombo(name, MomentModes, MomentMode(look), mode =>
        {
            ChooseMode(id, moment, mode);
            bool focused = combo!.IsKeyboardFocusWithin;
            if (S.AgentStyles?.FirstOrDefault(known => known.Id == id) is not { } now) return;
            // After the list has closed and handed its choice over.
            Dispatcher.BeginInvoke(() => holder.Child = MomentBody(holder, now, moment, sample, focused));
        }, 160);
        combo.VerticalAlignment = VerticalAlignment.Center;
        if (focus) combo.Loaded += (_, _) => combo.Focus();
        Grid.SetColumn(combo, 2); row.Children.Add(combo);

        var send = SampleButton(name, () =>
        {
            if (S.AgentStyles?.FirstOrDefault(known => known.Id == id) is { } now) _app.Notices.SendAgentSample(now, moment, sample);
        });
        // The column stays while the moment does not show, so that every list keeps its place.
        send.Visibility = look.Show == AgentShow.None ? Visibility.Hidden : Visibility.Visible;
        Grid.SetColumn(send, 3); row.Children.Add(send);

        if (look.Show is AgentShow.None or AgentShow.Text || !look.Own) return row;
        var both = new StackPanel();
        both.Children.Add(row); both.Children.Add(OwnLookForm(id, moment, look, name));
        return both;
    }

    // "发送示例": a play mark at the right of a moment's or a kind's line. name: what it sends an example of.
    private Button SampleButton(string name, Action send)
    {
        var button = GlyphButton("M 1.5,1 L 10.5,6.5 L 1.5,12 Z", 12, 13, Loc.T("发送示例：", "Send an example: ") + name, send);
        if (button.Content is Shape mark) mark.StrokeLineJoin = PenLineJoin.Round;
        button.Width = MomentSampleWidth; button.Height = MomentSampleWidth; button.HorizontalAlignment = HorizontalAlignment.Right; button.VerticalAlignment = VerticalAlignment.Center;
        button.ToolTip = Loc.T("发送示例", "Send an example");
        return button;
    }

    // One kind of an application's notices in its own looks ("提示样式 › 自定义" on the "应用" page), laid out as a moment's line:
    // its name, what it is, and "发送示例". Its form follows under it (LookForm).
    private Grid LookKindRow(string name, string about, Action send)
    {
        var row = new Grid { MinHeight = 46 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MomentNameWidth + MomentGap) });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(MomentSampleWidth + MomentGap) });
        var title = TextLine(name, 13, TextPrimary, FontWeights.SemiBold); title.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        var words = TextLine(about, 12, TextSecondary);
        words.TextWrapping = TextWrapping.Wrap; words.VerticalAlignment = VerticalAlignment.Center; words.Margin = new Thickness(0, 6, MomentGap, 6);
        Grid.SetColumn(words, 1); row.Children.Add(words);
        var button = SampleButton(name, send);
        Grid.SetColumn(button, 2); row.Children.Add(button);
        return row;
    }

    // A choice of the moment's list. A look of its own keeps what was set for it while it flashes or stays as before; switching
    // between flashing and staying (or coming from a moment that did not flash or stay) starts the effect and the sound from that
    // kind's default, and one chosen for the first time starts as the level's default look.
    private void ChooseMode(string id, AgentMoment moment, int mode) => EditStyle(id, style =>
    {
        var look = style.Of(moment);
        switch (mode)
        {
            case 0: look.Show = AgentShow.None; break;
            case 1: look.Show = AgentShow.Text; look.Own = false; break;
            case 2: look.Show = AgentShow.Flash; look.Own = false; break;
            case 3: look.Show = AgentShow.Stay; look.Own = false; break;
            default:
                var show = mode == 4 ? AgentShow.Flash : AgentShow.Stay;
                if (look.Show != show) { look.Show = show; KindOf(look, moment); }
                if (Untouched(look.Look)) look.Look = AgentMomentLook.Fresh(moment, look.Show);
                look.Own = true;
                break;
        }
    });

    // A look that was never changed: as made, before the moment had one of its own.
    private static bool Untouched(NoticeStyle look)
    {
        var made = new NoticeStyle();
        return look.Seconds == made.Seconds && look.Liquid == made.Liquid && look.Light == made.Light && look.Color == made.Color && look.Sound == made.Sound;
    }

    // Flashing and staying looks differ in their effect and the kind of their sound: switching between them starts both from the
    // moment's default for that kind (AgentMomentLook.Fresh). The color and the times stay.
    private static void KindOf(AgentMomentLook look, AgentMoment moment)
    {
        var fresh = AgentMomentLook.Fresh(moment, look.Show);
        look.Look.Liquid = fresh.Liquid; look.Look.Light = fresh.Light; look.Look.Sound = fresh.Sound;
    }

    // The controls of a look of its own, two to a line under the moment's words, each with its label above it: how long, the
    // effect, the glow's color (not for the liquid alone, the others moving up into its place) and the sound. A change is saved
    // without building the page again, so the control keeps its focus.
    private FrameworkElement OwnLookForm(string id, AgentMoment moment, AgentMomentLook look, string name)
    {
        void Edit(Action<AgentMomentLook> edit) => EditStyle(id, style => edit(style.Of(moment)));
        void EditLook(Action<NoticeStyle> edit) => Edit(own => edit(own.Look));
        FrameworkElement time;
        if (look.Show == AgentShow.Flash)
        {
            string title = Loc.T("停留时间", "Shown for");
            time = LookCell(title, LookSlider(name + " " + title, look.Look.Seconds, NoticeStyle.SecondsSteps,
                seconds => seconds.ToString("0.#", CultureInfo.InvariantCulture) + Loc.T(" 秒", " s"), seconds => EditLook(own => own.Seconds = seconds)));
        }
        else
        {
            string title = Loc.T("最长停留时间", "Stays at most");
            string hint = Loc.T("超过此时间仍未处理时，提示从岛上移除，并保留在通知页。", "Not handled by then, the notice leaves the island and stays on the notices page.");
            time = LookCell(title, LookSlider(name + " " + title, look.StaySeconds, [.. AgentMomentLook.StaySteps.Select(step => (double)step)],
                StayText, seconds => Edit(own => own.StaySeconds = (int)seconds)), hint);
        }
        return LookForm(time, look.Look, look.Show == AgentShow.Stay ? NoticeLevel.Persistent : NoticeLevel.Glow, EditLook, "AgentLook" + id + moment, name,
            Loc.T("跟随工具", "The tool’s color"));
    }

    // The form of a look of its own, two to a line, each control with its label above it: time (how long it shows, a cell made by
    // the caller; none for a kind that stays until handled), the effect, the glow's color (not for the liquid alone, the others
    // moving up into its place) and the sound of level's kind. Coding agents' moments and an application's own looks share it.
    // A change is saved through edit without building the form again, so the control keeps its focus. group names the radio
    // groups apart; name names the controls for screen readers; appColor is the last swatch's name.
    private UniformGrid LookForm(FrameworkElement? time, NoticeStyle look, NoticeLevel level, Action<Action<NoticeStyle>> edit, string group, string name, string appColor)
    {
        // Each cell keeps the gap between the columns at its right, which the form's right margin takes back.
        var form = new UniformGrid { Columns = 2, Margin = new Thickness(MomentNameWidth + MomentGap, 2, MomentSampleWidth + MomentGap - 40, 4) };
        if (time is not null) form.Children.Add(time);
        string colorTitle = Loc.T("辉光颜色", "Glow color");
        var colors = LookCell(colorTitle, LightSwatches(look, edit, group, name + " " + colorTitle, appColor));
        string effect = Loc.T("形态", "Motion"), glowTitle = Loc.T("辉光", "Glow");
        double motionWidth = Loc.IsEnglish ? 260 : 230;
        var (motion, glow) = MotionAndGlow(level, look, edit, name + " " + effect, group + "Motion", name + " " + glowTitle, colors, motionWidth);

        form.Children.Add(LookCell(effect, motion));
        form.Children.Add(LookCell(glowTitle, glow));
        form.Children.Add(colors);
        string sound = Loc.T("提示音", "Sound");
        form.Children.Add(LookCell(sound, SoundCombo(level, look, edit, name + " " + sound, 160)));
        // Two to a line while each cell holds its widest control (the effect, the slider with its value, or the eight color
        // swatches of 32 DIP, 6 apart), else one: a narrow window would cut them off.
        double need = Math.Max(Math.Max(motionWidth, LookSliderWidth + 12 + 56), 8 * 32 + 7 * 6);
        form.SizeChanged += (_, e) =>
        {
            int columns = e.NewSize.Width / 2 - 40 >= need ? 2 : 1;
            if (form.Columns != columns) form.Columns = columns;
        };
        return form;
    }

    // One control of a look of its own: its label (and an info mark when help is given) above it.
    private FrameworkElement LookCell(string title, FrameworkElement control, string? help = null)
    {
        var cell = new StackPanel { Margin = new Thickness(0, 0, 40, 14) };
        var label = TextLine(title, 11.5, TextSecondary);
        cell.Children.Add(help is null ? label : new HelpHeading(label, HelpIcon(title, () => help, 12)) { LabelHeight = true, HorizontalAlignment = HorizontalAlignment.Left });
        control.HorizontalAlignment = HorizontalAlignment.Left; control.VerticalAlignment = VerticalAlignment.Center;
        cell.Children.Add(new Border { Child = control, MinHeight = 30, Margin = new Thickness(0, 6, 0, 0) });
        return cell;
    }

    // A slider through steps, with the chosen one written after it.
    private FrameworkElement LookSlider(string title, double value, double[] steps, Func<double, string> text, Action<double> changed)
    {
        var shown = TextLine(text(steps.MinBy(step => Math.Abs(step - value))), 12.5, TextPrimary);
        shown.VerticalAlignment = VerticalAlignment.Center; shown.MinWidth = 56; shown.Margin = new Thickness(12, 0, 0, 0);
        var (slider, _) = NumericControls(title, value, 0, 0, 1, "", number => { shown.Text = text(number); changed(number); }, steps);
        slider.Width = LookSliderWidth; slider.VerticalAlignment = VerticalAlignment.Center;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(slider); line.Children.Add(shown);
        return line;
    }
}
