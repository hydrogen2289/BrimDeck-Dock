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

namespace BrimDeck;

// The tools' table of the "Agent" page: one row for each tool found, with its icon, its name and the apps it covers, where
// its approvals and its questions are answered ("审批", "提问"), its status and its switch. A tool whose apps answer differently
// leaves the two columns to a thin row for each app under it. A tool that is off is drawn lighter, as it would be once on. What
// a tool still needs, or what went wrong, is its status; one with more to say opens a card under it (AgentFlyout).
public sealed partial class SettingsWindow
{
    // The tool whose card is open, kept while the page is built again; the open card and the status it hangs from.
    private string? _agentFlyout;
    private FrameworkElement? _agentFlyoutCard, _agentFlyoutAnchor;
    private bool _agentFlyoutHooked;

    // The table's columns: icon, name, approvals, questions, status and switch. The two answers' columns are 134 DIP wide while
    // the name keeps 150; in a narrower window they give up to 22 DIP each first. Every row's grid takes the widths the table's
    // width gives (FitAgentColumns), so the columns stay the same from row to row.
    private const double AgentAnswerWidth = 134, AgentNameWidth = 150;
    private static double AgentStatusWidth => Loc.IsEnglish ? 184 : 158;
    private readonly List<Grid> _agentGrids = [];
    private Grid AgentGrid(double minHeight)
    {
        var grid = new Grid { MinHeight = minHeight };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AgentAnswerWidth) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AgentAnswerWidth) });
        // The status beside the switch: the longest English one ("Settings unreadable", its arrow) needs more room than Chinese.
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(AgentStatusWidth) });
        _agentGrids.Add(grid);
        return grid;
    }

    private void FitAgentColumns(double width)
    {
        double answers = Math.Clamp((width - 38 - AgentStatusWidth - AgentNameWidth) / 2, AgentAnswerWidth - 22, AgentAnswerWidth);
        foreach (var grid in _agentGrids)
            for (int i = 2; i <= 3; i++)
                if (Math.Abs(grid.ColumnDefinitions[i].Width.Value - answers) > .01) grid.ColumnDefinitions[i].Width = new GridLength(answers);
    }

    private static T At<T>(T element, int column) where T : UIElement { Grid.SetColumn(element, column); return element; }

    private void AgentToolsGroup(List<AgentTarget> found, Dictionary<string, HookState> states, bool brim)
    {
        HookFlyouts();
        _agentGrids.Clear();
        var top = new StackPanel();
        if (!brim)
        {
            var missing = TextLine(Loc.T("BrimDeck 目录中没有 brim.exe，无法开启。请重新安装 BrimDeck。", "brim.exe is missing from BrimDeck’s folder, so hooks cannot be installed. Reinstall BrimDeck."), 12, _palette.Negative);
            missing.TextWrapping = TextWrapping.Wrap;
            top.Children.Add(new Border { Child = missing, Padding = new Thickness(0, 13, 0, 13) });
        }
        if (found.Count == 0 && !_agentsLooked)
        {
            top.Children.Add(AgentsEmpty());
            Group(top);
            return;
        }
        top.Children.Add(AgentHead(found, states, brim));
        var rows = new List<FrameworkElement> { top };
        bool showWslUser = found.Where(t => t.Wsl is not null).GroupBy(t => (t.Wsl!.Distro, t.Harness.Id)).Any(g => g.Count() > 1);
        // The tools by where they are: Windows, then each WSL distribution, so that what is done for a distribution shows by it.
        rows.Add(AgentPlace("Windows"));
        var windows = found.Where(t => !t.IsWsl).ToList();
        foreach (var target in windows) rows.Add(AgentToolRow(target, states[target.Key], brim, showWslUser));
        if (windows.Count == 0) rows.Add(AgentPlaceLine(Loc.T("未找到支持的工具。其他工具可按下方“其他工具”中的方法连接。", "No supported tool was found. Any other tool can be connected as “Other tools” below describes.")));
        var distros = AgentWslDistros().Concat(found.Where(t => t.IsWsl).Select(t => t.Wsl!.Distro)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distros.Count == 0)
        {
            rows.Add(AgentPlace("WSL"));
            rows.Add(AgentPlaceLine(Loc.T("未检测到 WSL 发行版", "No WSL distribution was found")));
        }
        foreach (var distro in distros)
        {
            var tools = found.Where(t => t.Wsl is { } wsl && string.Equals(wsl.Distro, distro, StringComparison.OrdinalIgnoreCase)).ToList();
            bool noticesOn = S.NoticeWslDistros.Contains(distro, StringComparer.OrdinalIgnoreCase);
            bool looking = _agentsLooking && (_agentsLookingDistro is null ? noticesOn : string.Equals(_agentsLookingDistro, distro, StringComparison.OrdinalIgnoreCase));
            rows.Add(AgentDistroPlace(distro, noticesOn, looking, tools.Any(t => _agentWslStopped.Contains(t.Key))));
            foreach (var target in tools) rows.Add(AgentToolRow(target, states[target.Key], brim, showWslUser));
            if (tools.Count > 0 || looking) continue;
            rows.Add(AgentPlaceLine(noticesOn ? Loc.T("未找到支持的工具", "No supported tool was found")
                : Loc.T("开启后，BrimDeck 在该发行版中部署 brim，并查找其中的工具。", "Once on, BrimDeck sets brim up in the distribution and looks for the tools in it.")));
        }
        Group([.. rows]);
        // An open card hangs over the sections below the table.
        if (Target.Children[^1] is Border group)
        {
            Panel.SetZIndex(group, 1);
            group.SizeChanged += (_, e) => FitAgentColumns(e.NewSize.Width);
        }
    }

    // Nothing looked for yet: what is supported, and the button that looks.
    private FrameworkElement AgentsEmpty()
    {
        var panel = new StackPanel { Margin = new Thickness(16, 34, 16, 38), HorizontalAlignment = HorizontalAlignment.Center };
        var title = TextLine(Loc.T("查找本机安装的 Agent", "Find the agents on this PC"), 13, TextPrimary, FontWeights.SemiBold);
        title.HorizontalAlignment = HorizontalAlignment.Center;
        var text = TextLine(Loc.T("目前支持：", "Supported now: ") + SupportedAgents()
            + Loc.T("。\n其他工具可按下方“其他工具”中的方法连接。", ".\nAny other tool can be connected as “Other tools” below describes."), 12, TextSecondary);
        text.TextWrapping = TextWrapping.Wrap; text.TextAlignment = TextAlignment.Center; text.MaxWidth = 330; text.Margin = new Thickness(0, 6, 0, 0);
        text.LineHeight = 17.5; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        panel.Children.Add(title); panel.Children.Add(text);
        var find = ActionButton(_agentsLooking ? Loc.T("正在查找…", "Looking…") : Loc.T("查找已安装的工具", "Find installed tools"), () => FindAgents(), primary: true);
        find.Padding = new Thickness(14, 6, 14, 6); find.Margin = new Thickness(0, 18, 0, 0); find.HorizontalAlignment = HorizontalAlignment.Center;
        find.IsEnabled = !_agentsLooking;
        panel.Children.Add(find);
        return panel;
    }

    // The title of a place the tools are in, 14 DIP after the tools above it; what the place needs, and its button, beside it.
    private Grid AgentPlace(string title, FrameworkElement? state = null, FrameworkElement? action = null)
    {
        var row = new Grid { MinHeight = 38, Margin = new Thickness(0, 14, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = TextLine(title, 12, TextPrimary, FontWeights.SemiBold); name.VerticalAlignment = VerticalAlignment.Center; name.TextTrimming = TextTrimming.CharacterEllipsis;
        row.Children.Add(name);
        if (state is not null) { state.Margin = new Thickness(12, 0, 12, 0); row.Children.Add(At(state, 1)); }
        if (action is not null) { action.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(At(action, 3)); }
        // A long name gives way to what is beside it, which keeps its whole width.
        static double Whole(FrameworkElement? element)
        {
            if (element is null) return 0;
            element.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return element.DesiredSize.Width;
        }
        row.SizeChanged += (_, e) => name.MaxWidth = Math.Max(40, e.NewSize.Width - Whole(state) - Whole(action) - 12);
        return row;
    }

    private Border AgentPlaceLine(string words)
    {
        var text = TextLine(words, 12, TextSecondary); text.TextWrapping = TextWrapping.Wrap;
        return new Border { Child = text, MinHeight = 44, Padding = new Thickness(0, 13, 0, 13) };
    }

    // A WSL distribution's title. Its notices off: the tools are not looked for in it (reading it starts it, and without its notices
    // no session reaches BrimDeck), and the button turns them on and looks in it. Stopped: its tools were not read, so as not to
    // start it.
    private Grid AgentDistroPlace(string distro, bool noticesOn, bool looking, bool stopped)
    {
        FrameworkElement State(string words) => StatusLabel(words, AnswerDot(false, _palette.InputBorder), TextTertiary, null);
        if (looking) return AgentPlace("WSL · " + distro, State(Loc.T("正在查找…", "Looking…")));
        if (!noticesOn)
        {
            var look = ActionButton(Loc.T("开启通知并查找", "Turn on and look"), () => { EnableWslDistro(distro); FindAgents(distro); });
            look.Style = (Style)FindResource("SettingsOutlineButton");
            look.IsEnabled = !_agentsLooking;
            AutomationProperties.SetName(look, Loc.T($"开启 {distro} 的通知并查找", $"Turn on {distro} notices and look"));
            return AgentPlace("WSL · " + distro, State(Loc.T("未开启 WSL 通知", "WSL notices are off")), look);
        }
        if (!stopped) return AgentPlace("WSL · " + distro);
        var state = State(Loc.T("未运行", "Not running"));
        state.ToolTip = Loc.T("为免启动该发行版，打开本页时不读取它的设置。单击“重新查找”或开启其中的工具时读取。",
            "This page does not read its settings, so that the distribution is not started. Select Look again or turn a tool on to read them.");
        return AgentPlace("WSL · " + distro, state);
    }

    // The head: how many tools, the buttons for all of them, and the columns' titles.
    private FrameworkElement AgentHead(List<AgentTarget> found, Dictionary<string, HookState> states, bool brim)
    {
        var head = AgentGrid(34);
        // The buttons' text is centred by its letters as drawn (InkCentredLabel); the titles are too, so the row's words line up.
        static InkCentredText Title(TextBlock text, HorizontalAlignment across) => new(text) { HorizontalAlignment = across, VerticalAlignment = VerticalAlignment.Stretch };
        var all = new StackPanel { Orientation = Orientation.Horizontal };
        all.Children.Add(Title(TextLine(Loc.T($"{found.Count} 个工具", Loc.Count(found.Count, "tool", "tools")), 11, TextTertiary), HorizontalAlignment.Left));
        var off = found.Where(t => !IsOn(states[t.Key]) && (t.IsWsl || brim) && !_agentWslBusy.Contains(t.Key)).ToList();
        var on = found.Where(t => IsOn(states[t.Key]) && (t.IsWsl || brim) && !_agentWslBusy.Contains(t.Key)).ToList();
        all.Children.Add(TextAction(Loc.T("全部开启", "Turn all on"), () => TurnAgents(off, on: true), off.Count > 0));
        all.Children.Add(TextAction(Loc.T("全部关闭", "Turn all off"), () => TurnAgents(on, on: false), on.Count > 0));
        // The buttons may reach into the approvals' column, whose title stands in its middle, where the window is narrow.
        Grid.SetColumnSpan(all, 3); head.Children.Add(all);
        head.Children.Add(At(Title(TextLine(Loc.T("审批", "Approvals"), 11, TextTertiary), HorizontalAlignment.Center), 2));
        string questions = Loc.T("提问", "Questions");
        head.Children.Add(At(new HelpHeading(TextLine(questions, 11, TextTertiary), HelpIcon(questions, AnswersHelp, 13))
            { InkCentred = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch }, 3));
        head.Children.Add(At(Title(TextLine(Loc.T("开启", "On"), 11, TextTertiary), HorizontalAlignment.Right), 4));
        return head;
    }

    private static bool IsOn(HookState state) => state is HookState.Installed or HookState.Outdated;

    private static string AnswersHelp() => Loc.T(
        "可在岛上审批、可在岛上回答：岛上与工具内都可以处理，以先作出的决定为准。\n仅在岛上审批、仅在岛上回答：只在岛上处理，工具内不显示确认框。提示离开岛后，可在通知页继续处理；30 分钟内未处理时，改为在工具内显示。\n仅提醒：岛上只显示提醒，需回到工具内处理。\n不提醒：该工具不报告这一事件，岛上没有提示。\n带箭头的项目可以选择：单击后在“仅提醒”与“仅在岛上”两种方式之间选择。",
        "On the island: Answer on the island or in the tool; the first answer counts.\nIsland only: Answered on the island only; the tool shows no prompt of its own. After the notice leaves the island, answer it on the notices page; if it is not answered within 30 minutes, the tool shows its prompt.\nNotice only: The island only tells you; answer in the tool.\nNo notice: The tool does not report it, so the island shows nothing.\nAn item with a list lets you choose between “Notice only” and “Island only”.");

    // An action inside the page: plain text in the text color, a faint fill under the pointer. Its box reaches past the text on
    // both sides, which the margins take back, so the text stands 18 DIP after what is before it.
    private Button TextAction(string text, Action action, bool enabled)
    {
        var button = ActionButton(text, action);
        button.FontSize = 11; button.Padding = new Thickness(7, 4, 7, 4); button.Margin = new Thickness(11, 0, -7, 0);
        button.VerticalAlignment = VerticalAlignment.Center; button.IsEnabled = enabled;
        return button;
    }

    // One tool: its row, the rows of its apps where they answer differently, and its card while open.
    private FrameworkElement AgentToolRow(AgentTarget target, HookState state, bool brim, bool showWslUser)
    {
        var harness = target.Harness;
        bool on = IsOn(state);
        var forms = harness.Rows;
        bool apart = forms[0].Name is not null;
        var row = AgentGrid(44);
        var icon = NoticeAppIcon(harness.Name, _app.Agents?.ToolIcon(harness.Id) ?? AgentIcons.Ref(harness.Id), 26, _app.Notices);
        icon.HorizontalAlignment = HorizontalAlignment.Left; icon.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(icon);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        var name = TextLine(harness.Name, 13, TextPrimary, on ? FontWeights.SemiBold : FontWeights.Normal); name.TextTrimming = TextTrimming.CharacterEllipsis;
        // A WSL tool's distribution is its place's title; its Linux user is said where it is root or the tool is there twice.
        string? subtitleText = harness.Components();
        if (target.Wsl is { } wsl)
            subtitleText = wsl.Home == "/root" ? Loc.T("用户 root", "User root")
                : showWslUser ? Loc.T("用户 ", "User ") + System.IO.Path.GetFileName(wsl.Home) : null;
        labels.Children.Add(name);
        if (subtitleText is not null)
        {
            var covers = TextLine(subtitleText, 11.5, TextTertiary); covers.TextWrapping = TextWrapping.Wrap;
            labels.Children.Add(covers);
        }
        row.Children.Add(At(labels, 1));
        if (!apart)
        {
            row.Children.Add(At(AnswerCell(harness, forms[0].Approvals, false, on, harness.Name + " " + Loc.T("审批", "Approvals"), null), 2));
            row.Children.Add(At(AnswerCell(harness, forms[0].Questions, true, on, harness.Name + " " + Loc.T("提问", "Questions"), forms[0].QuestionsNote), 3));
        }
        var (status, card) = AgentStatus(target, state);
        var end = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        if (status is not null) { status.Margin = new Thickness(0, 0, 10, 0); end.Children.Add(status); }
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), Padding = new Thickness(0), IsChecked = on, IsEnabled = (target.IsWsl || brim) && !_agentWslBusy.Contains(target.Key), VerticalAlignment = VerticalAlignment.Center };
        string toggleLabel = target.Wsl is { } wslLabel ? $"{harness.Name} (WSL · {wslLabel.Distro})" : harness.Name;
        AutomationProperties.SetName(toggle, Loc.T("开启 ", "Turn on ") + toggleLabel);
        toggle.Checked += (_, _) => TurnAgents([target], on: true, one: true);
        toggle.Unchecked += (_, _) => TurnAgents([target], on: false);
        end.Children.Add(toggle);
        row.Children.Add(At(end, 4));
        var lines = new StackPanel();
        lines.Children.Add(row);
        if (apart)
            foreach (var form in forms)
            {
                string app = form.Name!();
                var line = AgentGrid(32);
                var title = TextLine(app, 12, TextSecondary); title.VerticalAlignment = VerticalAlignment.Center;
                line.Children.Add(At(title, 1));
                line.Children.Add(At(AnswerCell(harness, form.Approvals, false, on, harness.Name + " " + app + " " + Loc.T("审批", "Approvals"), null), 2));
                line.Children.Add(At(AnswerCell(harness, form.Questions, true, on, harness.Name + " " + app + " " + Loc.T("提问", "Questions"), form.QuestionsNote), 3));
                lines.Children.Add(line);
            }
        var host = new Grid();
        host.Children.Add(new Border { Child = lines, Padding = new Thickness(0, 5, 0, apart ? 9 : 5) });
        if (card is null) return host;
        // The card hangs under the status, at the row's right edge, over the rows below; it takes no room of its own.
        var layer = new Canvas { Height = 0, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 46, 0, 0) };
        Canvas.SetRight(card, 0); Canvas.SetTop(card, 0);
        layer.Children.Add(card);
        host.Children.Add(layer);
        var statusButton = status?.Tag as Button;
        void Show(bool open)
        {
            card.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            Panel.SetZIndex(host, open ? 1 : 0);
            if (statusButton is not null) AutomationProperties.SetItemStatus(statusButton, open ? Loc.T("已展开", "Expanded") : Loc.T("已收起", "Collapsed"));
            if (open) { _agentFlyout = target.Key; _agentFlyoutCard = card; _agentFlyoutAnchor = statusButton; }
            else if (_agentFlyoutCard == card) { _agentFlyout = null; _agentFlyoutCard = null; _agentFlyoutAnchor = null; }
        }
        card.Tag = (Action<bool>)Show;
        if (statusButton is not null) statusButton.Click += (_, _) =>
        {
            bool open = card.Visibility != Visibility.Visible;
            CloseAgentFlyout(false);
            Show(open);
            if (open) FocusAgentFlyout(card);
        };
        Show(_agentFlyout == target.Key);
        // A card opened by turning the tool on moves the focus into it once it shows.
        if (_agentFlyout == target.Key) card.Loaded += (_, _) => { if (card.IsKeyboardFocusWithin || _agentFlyoutCard != card) return; FocusAgentFlyout(card); };
        return host;
    }

    // Where one of a row's approvals or questions is answered: a dot and the words, as the design's columns say. A choice reads
    // the same, with a small arrow after the words that hangs outside them, so that the words stand where they would without it;
    // while the tool is on, the whole is a button that opens the two ways to choose from.
    private FrameworkElement AnswerCell(AgentHarness harness, AgentAnswer answer, bool question, bool on, string label, Func<string>? note)
    {
        bool held = answer == AgentAnswer.Choice && (question ? S.AgentQuestionsHeld : S.AgentApprovalsHeld).Contains(harness.Id);
        string both = question ? Loc.T("可在岛上回答", "On the island") : Loc.T("可在岛上审批", "On the island");
        string island = question ? Loc.T("仅在岛上回答", "Island only") : Loc.T("仅在岛上审批", "Island only");
        string tell = Loc.T("仅提醒", "Notice only"), none = Loc.T("不提醒", "No notice");
        // The words, whether the dot is filled (null: no dot), and their color; a tool that is off draws them all lighter.
        (string words, bool? dot, string color) = answer switch
        {
            AgentAnswer.Both => (both, true, TextPrimary),
            AgentAnswer.Notice => (tell, false, TextSecondary),
            AgentAnswer.Choice when held => (island, true, TextPrimary),
            AgentAnswer.Choice => (tell, false, TextSecondary),
            _ => (none, (bool?)null, TextTertiary)
        };
        if (!on) color = TextTertiary;
        var text = TextLine(words, 12, color); text.LineHeight = 18; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        FrameworkElement content;
        if (dot is { } filled)
        {
            var mark = AnswerDot(filled, filled ? _palette.Positive : _palette.InputBorder);
            if (!on) mark.Opacity = .55;
            var arrow = answer == AgentAnswer.Choice ? SmallChevron(color) : null;
            content = new AgentMark(new StepLine(mark, text, 7), mark, arrow, 5, hang: true);
        }
        else content = text;
        content.HorizontalAlignment = HorizontalAlignment.Center; content.VerticalAlignment = VerticalAlignment.Center;
        if (note is not null) content.ToolTip = note();
        if (answer != AgentAnswer.Choice || !on) return content;
        return AnswerChoice(harness, question, held, content, label, tell, island);
    }

    // The two ways of a choice, in the settings' usual pop-up list.
    private FrameworkElement AnswerChoice(AgentHarness harness, bool question, bool held, FrameworkElement content, string label, string tell, string island)
    {
        // The fill under the pointer reaches 8 DIP before the dot and 22 after the words, over the arrow; the margins take that back,
        // so that the choice is laid out as wide as the dot and the words, which stay centered in the column however narrow it is.
        var button = new Button { Style = (Style)FindResource("SettingsButton"), ToolTip = content.ToolTip };
        content.ToolTip = null;
        var holder = new InkFill(button, (AgentMark)content, new Thickness(8, 3, 22, 3));
        holder.Margin = new Thickness(-8, 0, -22, 0); holder.HorizontalAlignment = HorizontalAlignment.Center; holder.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetItemStatus(button, held ? island : tell);
        var menu = new Popup { PlacementTarget = button, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, VerticalOffset = 4 };
        var items = new StackPanel { MinWidth = 150 };
        foreach (var (choice, words) in new[] { (false, tell), (true, island) })
        {
            var item = MenuEntry(words, "", true, choice == held);
            AutomationProperties.SetName(item, words);
            item.Click += (_, _) =>
            {
                menu.IsOpen = false;
                PopupMotion.AfterClose(() =>
                {
                    if (choice != held) Change(s =>
                    {
                        var list = question ? s.AgentQuestionsHeld : s.AgentApprovalsHeld;
                        list.Remove(harness.Id);
                        if (choice) list.Add(harness.Id);
                    });
                    ShowPage(AgentsSettingsPage);
                });
            };
            items.Children.Add(item);
        }
        menu.Child = new Border { Child = items, Background = UI.Brush(_palette.Popup), BorderBrush = UI.Brush(_palette.Border), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(5) };
        TogglePopup(button, menu);
        return holder;
    }

    // A dot, its words and an arrow over a button that holds no content of its own: laid out apart from the button's template,
    // the dot and the arrow stay on the middle of the words' ink, as they are where no button is (StepLine). inset: the room the
    // button's fill takes around them. The button is the holder's Tag.
    private static Grid OverButton(Button button, FrameworkElement mark, Thickness inset)
    {
        button.Padding = new Thickness(0);
        mark.IsHitTestVisible = false; mark.Margin = inset; mark.HorizontalAlignment = HorizontalAlignment.Left; mark.VerticalAlignment = VerticalAlignment.Center;
        var holder = new Grid { Tag = button };
        holder.Children.Add(button); holder.Children.Add(mark);
        return holder;
    }

    // A status dot of 7 DIP: filled, or a ring of the given color.
    private static Ellipse AnswerDot(bool filled, string color) => filled
        ? new Ellipse { Width = 7, Height = 7, Fill = UI.Brush(color) }
        : new Ellipse { Width = 7, Height = 7, Stroke = UI.Brush(color), StrokeThickness = 1.5, Fill = Brushes.Transparent };

    // The small downward arrow after a choice's or a status's words, drawn in a fixed 9 DIP box by its center (StatusLabel keeps
    // a box of this size empty where a status has no arrow).
    private static FrameworkElement SmallChevron(string color)
    {
        var path = Stroke("M 1.5,3 L 4.5,6 L 7.5,3", 9, 9, color); path.StrokeThickness = 1.3;
        // Placed on the dot's middle (AgentMark), not moved to whole pixels again.
        return new Border { Width = 9, Height = 9, Child = path, UseLayoutRounding = false };
    }

    // A tool's status beside its switch, and the card it opens (null when it has nothing more to say).
    private (FrameworkElement? Status, FrameworkElement? Card) AgentStatus(AgentTarget target, HookState state)
    {
        var harness = target.Harness;
        string file = target.Wsl is { } wsl ? WslAgentHarnesses.DisplayFile(wsl, harness) : AgentFilePath(harness);
        if (_agentProblems.TryGetValue(target.Key, out var problem))
        {
            string title = problem.On ? Loc.T("开启失败", "Could not turn on") : Loc.T("关闭失败", "Could not turn off");
            return StatusWithCard(harness, title, true, title, [Paragraph(problem.Reason), PathLine(file)]);
        }
        switch (state)
        {
            case HookState.Unreadable:
                return StatusWithCard(harness, Loc.T("无法读取设置", "Settings unreadable"), true, Loc.T("设置文件无法读取", "The settings file cannot be read"),
                    [Paragraph(Loc.T("BrimDeck 没有修改这个文件。请检查文件内容后重新开启。", "BrimDeck left the file as it is. Check its contents, then install again.")), PathLine(file)]);
            case HookState.Outdated:
                var update = ActionButton(Loc.T("更新 Hooks", "Update the hooks"), () => TurnAgents([target], on: true), primary: true);
                update.Padding = new Thickness(14, 6, 14, 6); update.HorizontalAlignment = HorizontalAlignment.Left; update.Margin = new Thickness(0, 2, 0, 0);
                return StatusWithCard(harness, Loc.T("需要更新", "Needs update"), true, Loc.T("Hooks 需要更新", "The hooks need an update"),
                    [Paragraph(Loc.T("BrimDeck 的位置或 Hooks 的内容已变化，原有的 Hooks 已失效。", "BrimDeck moved or the hooks changed, so the old hooks no longer run.")), update]);
            // A distribution whose notices are off says so on its title; its tools have nothing more to say.
            case HookState.Installed when target.NeedsWslNotices(S):
                return (null, null);
            case HookState.Installed when target.Wsl is { } wslTarget
                && WslAgentHarnesses.InstalledStatus(
                    s_agentWslHasBrim.TryGetValue(target.Key, out var present) ? present : null,
                    S.AgentHarnessesSeen.Contains(target.SeenKey)) is var wslStatus
                && wslStatus != WslInstalledState.Ready:
                if (wslStatus == WslInstalledState.MissingRuntime)
                    return StatusWithCard(harness, Loc.T("缺少 brim", "brim missing"), true, Loc.T("未找到此用户的 brim 运行时", "brim runtime not found for this WSL user"),
                        [Paragraph(Loc.T($"Hooks 指向 {wslTarget.BrimPath}，但该用户目录下缺少完整的 brim / brimdeck-agent 运行时（仅复制包装脚本无法运行）。WSL 通知仅自动部署到发行版的默认用户目录；请改在默认用户下使用该工具，或将该发行版默认用户切换为当前用户后重新开启 WSL 通知。",
                            $"Hooks invoke {wslTarget.BrimPath}, but this user’s home is missing the brim / brimdeck-agent runtime (copying the wrapper script alone will not run). WSL notices deploy only to the distribution’s default user; use this tool under the default user, or switch the distribution’s default user to this user and re-enable WSL notices.")), PathLine(wslTarget.BrimPath), PathLine(wslTarget.AgentPath)]);
                return (StatusLabel(Loc.T("已连接", "Connected"), AnswerDot(true, _palette.Positive), TextSecondary, null), null);
            case HookState.Installed when !target.IsWsl && S.AgentHarnessesSeen.Contains(target.SeenKey):
                return (StatusLabel(Loc.T("已连接", "Connected"), AnswerDot(true, _palette.Positive), TextSecondary, null), null);
            case HookState.Installed when harness.Steps.Count > 0:
                string steps = harness.Steps.Count == 1 ? Loc.T("还需完成一步", "One more step") : Loc.T("还需完成两步", "Two more steps");
                var body = new List<FrameworkElement>();
                if (harness.Steps.Count == 1) body.Add(Paragraph(harness.Steps[0]()));
                else for (int i = 0; i < harness.Steps.Count; i++) body.Add(NumberedStep(i + 1, harness.Steps[i]()));
                var after = TextLine(Loc.T($"完成后，在 {harness.Name} 中开始一轮对话。收到会话后，此处显示“已连接”。", $"Then start a turn in {harness.Name}. Once a session arrives, this shows “Connected”."), 11.5, TextSecondary);
                after.TextWrapping = TextWrapping.Wrap; after.LineHeight = 18; after.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
                var line = new Border { Child = after, BorderBrush = UI.Brush(_palette.RowDivider), BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 9, 0, 0) };
                body.Add(line);
                return StatusWithCard(harness, steps, false, Loc.T("开启后", "After turning it on, ") + (Loc.IsEnglish ? steps.ToLower(CultureInfo.InvariantCulture) : steps), body);
            case HookState.Installed:
                return (StatusLabel(Loc.T("尚未收到会话", "No session yet"), AnswerDot(false, _palette.Caution), TextSecondary, null), null);
            default:
                return (null, null);
        }
    }

    // The settings file, with the user's folder written as %USERPROFILE%.
    private static string AgentFilePath(AgentHarness harness)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), file = harness.SettingsFile(AgentPaths.Current());
        return home.Length > 0 && file.StartsWith(home + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? "%USERPROFILE%" + file[home.Length..] : file;
    }

    // A status that opens a card: problem draws it in the error color; otherwise it waits for something to be done (an amber ring).
    private (FrameworkElement Status, FrameworkElement Card) StatusWithCard(AgentHarness harness, string status, bool problem, string title, IReadOnlyList<FrameworkElement> body)
    {
        string color = problem ? _palette.Negative : TextSecondary;
        var label = StatusLabel(status, AnswerDot(problem, problem ? _palette.Negative : _palette.Caution), color, SmallChevron(color));
        var button = new Button { Style = (Style)FindResource("SettingsGlyphButton") };
        AutomationProperties.SetName(button, harness.Name + " " + status);
        var holder = OverButton(button, label, new Thickness(0));
        holder.VerticalAlignment = VerticalAlignment.Center;
        var card = AgentFlyout(title, body);
        return (holder, card);
    }

    // A status without a card keeps the arrow's room empty, so that every status's words end at the same place, the arrows
    // standing in a column of their own after them.
    private FrameworkElement StatusLabel(string words, Ellipse dot, string color, FrameworkElement? arrow)
    {
        var text = TextLine(words, 11.5, color);
        var mark = new AgentMark(new StepLine(dot, text, 6), dot, arrow ?? new Border { Width = 9, Height = 9 }, 5, hang: false) { VerticalAlignment = VerticalAlignment.Center };
        if (arrow is null) AutomationProperties.SetName(mark, words);
        return mark;
    }

    private TextBlock Paragraph(string words)
    {
        var text = TextLine(words, 12, TextPrimary);
        text.TextWrapping = TextWrapping.Wrap; text.LineHeight = 18.5; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        return text;
    }

    private TextBlock PathLine(string file)
    {
        var path = TextLine(file, 11, TextSecondary);
        path.FontFamily = new FontFamily("Cascadia Mono, Consolas"); path.TextWrapping = TextWrapping.Wrap;
        return path;
    }

    // A step with its number in a small circle, the circle on the middle of the step's first line.
    private FrameworkElement NumberedStep(int number, string words)
    {
        var digit = new BrowserLabel { Text = number.ToString(CultureInfo.InvariantCulture), FontSize = 10.5, FontFamily = SettingsFont(UiFontRole.Panel) };
        digit.SetResourceReference(TextBlock.ForegroundProperty, "SettingsTextSecondary");
        var circle = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), BorderBrush = UI.Brush(_palette.InputBorder) };
        return new StepLine(circle, Paragraph(words), 9, digit);
    }

    // The card: a title with the close button at its top right, then the content, 9 DIP apart, 348 DIP wide, radius 8. It has no
    // shadow, as the settings' pop-up lists have none: at the page's right edge the scrolled page would cut it off.
    private FrameworkElement AgentFlyout(string title, IReadOnlyList<FrameworkElement> body)
    {
        var content = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, -4, -6, -2) };
        var close = GlyphButton("M 1,1 L 10,10 M 10,1 L 1,10", 11, 11, Loc.T("关闭", "Close"), () => CloseAgentFlyout(true));
        close.Width = 26; close.Height = 26; close.ToolTip = null;
        DockPanel.SetDock(close, Dock.Right); head.Children.Add(close);
        var heading = TextLine(title, 13, TextPrimary, FontWeights.SemiBold); heading.VerticalAlignment = VerticalAlignment.Center; heading.TextWrapping = TextWrapping.Wrap;
        head.Children.Add(heading);
        content.Children.Add(head);
        foreach (var part in body) { part.Margin = new Thickness(part.Margin.Left, part.Margin.Top + 9, part.Margin.Right, part.Margin.Bottom); content.Children.Add(part); }
        var card = new Border { Child = content, Width = 348, Background = UI.Brush(_palette.Popup), BorderBrush = UI.Brush(_palette.Border), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 14) };
        var stack = new Grid { Width = 348 };
        stack.Children.Add(card);
        AutomationProperties.SetName(stack, title);
        return stack;
    }

    // Closes the open card; focus: back to its status, as after Escape or the close button.
    private void CloseAgentFlyout(bool focus)
    {
        if (_agentFlyoutCard is not { Tag: Action<bool> show } card) return;
        var anchor = _agentFlyoutAnchor;
        show(false);
        if (focus && anchor is { Focusable: true }) anchor.Focus();
        _ = card;
    }

    private static void FocusAgentFlyout(FrameworkElement card)
        => card.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (card.IsVisible && Descendants(card).OfType<Button>().FirstOrDefault() is { } first) first.Focus();
        });

    // A press outside the open card and its status, or Escape, closes the card.
    private void HookFlyouts()
    {
        if (_agentFlyoutHooked) return;
        _agentFlyoutHooked = true;
        PreviewMouseDown += (_, e) =>
        {
            if (_agentFlyoutCard is not { IsVisible: true } card) return;
            var source = e.OriginalSource as DependencyObject;
            while (source is not null and not Visual) source = LogicalTreeHelper.GetParent(source);
            if (source is not null && (card.IsAncestorOf(source) || _agentFlyoutAnchor?.IsAncestorOf(source) == true)) return;
            CloseAgentFlyout(false);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || _agentFlyoutCard is not { IsVisible: true }) return;
            CloseAgentFlyout(true);
            e.Handled = true;
        };
    }
}

// A dot and its words (StepLine) with a small arrow after the words, the arrow's middle on the dot's. hang: the arrow hangs
// outside the panel's width, so that a centered panel centers the dot and the words alone.
internal sealed class AgentMark : Panel
{
    private readonly StepLine _line;
    private readonly FrameworkElement _dot;
    private readonly FrameworkElement? _arrow;
    private readonly double _gap;
    private readonly bool _hang;

    public AgentMark(StepLine line, FrameworkElement dot, FrameworkElement? arrow, double gap, bool hang)
    {
        _line = line; _dot = dot; _arrow = arrow; _gap = gap; _hang = hang;
        Children.Add(line);
        if (arrow is not null) Children.Add(arrow);
    }

    protected override Size MeasureOverride(Size available)
    {
        _line.Measure(new Size(double.PositiveInfinity, available.Height));
        _arrow?.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double width = _line.DesiredSize.Width + (_arrow is null || _hang ? 0 : _gap + _arrow.DesiredSize.Width);
        return new Size(width, _line.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        _line.Arrange(new Rect(0, 0, _line.DesiredSize.Width, final.Height));
        if (_arrow is not null)
        {
            double middle = _dot.TranslatePoint(new Point(0, _dot.RenderSize.Height / 2), this).Y;
            _arrow.Arrange(new Rect(_line.DesiredSize.Width + _gap, middle - _arrow.DesiredSize.Height / 2, _arrow.DesiredSize.Width, _arrow.DesiredSize.Height));
        }
        return final;
    }

    // Where the dot starts below the panel's top and its height, the dot's middle being that of the words' letters as drawn
    // (StepLine); known once measured.
    public (double Top, double Height) MarkSpan => _line.MarkSpan;
}

// A choice (AgentMark) over a button that holds no content of its own, the button's fill reaching inset beyond the dot, the
// words and the arrow. The dot and the words stand where they would without the button, in line with the other columns'
// words; the fill is moved up or down so that its middle is on the dot's, the middle of the letters as drawn. Centred on the
// words' line box, the fill sat about 1 DIP high around them, since the panel font draws Chinese low in its line. The fill may
// reach out of the panel by that much. The button is the panel's Tag.
internal sealed class InkFill : Panel
{
    private readonly Button _button;
    private readonly AgentMark _mark;
    private readonly Thickness _inset;

    public InkFill(Button button, AgentMark mark, Thickness inset)
    {
        _button = button; _mark = mark; _inset = inset;
        button.Padding = new Thickness(0);
        mark.IsHitTestVisible = false;
        Tag = button;
        Children.Add(button); Children.Add(mark);
    }

    protected override Size MeasureOverride(Size available)
    {
        _mark.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = new Size(_mark.DesiredSize.Width + _inset.Left + _inset.Right, _mark.DesiredSize.Height + _inset.Top + _inset.Bottom);
        _button.Measure(size);
        return size;
    }

    // In device pixels: the dot stands on whole pixels, its height and the letters' differing by an even number (StepLine); the
    // fill is made one pixel taller where its height and the dot's differ by an odd number, so that the room above the letters
    // and below them is the same.
    protected override Size ArrangeOverride(Size final)
    {
        double pixels = UI.PixelsPerDip(this);
        double top = Math.Round(_inset.Top * pixels) / pixels;
        _mark.Arrange(new Rect(_inset.Left, top, _mark.DesiredSize.Width, _mark.DesiredSize.Height));
        var (dotTop, dotHeight) = _mark.MarkSpan;
        int dot = (int)Math.Round(dotHeight * pixels), fill = (int)Math.Round(final.Height * pixels);
        if ((fill - dot) % 2 != 0) fill++;
        double middle = Math.Round((top + dotTop) * pixels) + dot / 2.0;
        _button.Arrange(new Rect(0, (middle - fill / 2.0) / pixels, final.Width, fill / pixels));
        return final;
    }
}
