using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Native;

namespace BrimDeck;

// "其他工具" at the foot of the "Agent" page, and the window it opens: how to connect a tool BrimDeck does not list, step by
// step. A tool whose hooks read and answer as Claude Code's do gets the hooks to add to its settings file; any other reports its
// sessions with brim agent report from a script, and may ask on the island with brim notify send. The texts follow the name the
// user types (AgentConnect), and the last step says when a session of that name has arrived.
public sealed partial class SettingsWindow
{
    private const double ConnectCodeSize = 11.5;
    private static readonly FontFamily ConnectMono = new("Cascadia Mono, Consolas, Microsoft YaHei UI");

    private void OtherToolsSection()
    {
        SectionTitle(Loc.T("其他工具", "Other tools"));
        var open = ActionButton(Loc.T("查看连接方法", "How to connect"), () => ConnectToolDialog().ShowModal());
        open.Style = (Style)FindResource("SettingsOutlineButton");
        var about = TextLine(Loc.T("使用 brim 命令行将其 Hooks 接入 BrimDeck，或在脚本中报告会话状态。",
            "Point its hooks at BrimDeck with the brim command line, or report its sessions from a script."), 11.5, TextSecondary);
        about.TextWrapping = TextWrapping.Wrap; about.Margin = new Thickness(0, 1, 0, 0);
        Group(Row(Loc.T("未列出的工具", "A tool that is not listed"), open, about));
    }

    // The window, made and not yet shown. script: opens on the second way. typed: the name it starts with.
    internal Window ConnectToolDialog(bool script = false, string? typed = null)
    {
        var shell = SyncDialog(Loc.T("连接其他工具", "Connect another tool"), 580);
        string placeholder = Loc.T("工具名称", "Tool name");
        string brim = File.Exists(BrimFile) ? BrimFile : "brim.exe";
        string program = AgentConnect.HookProgram(brim);
        typed ??= "My Agent";
        string state = BrimDeck.Protocol.AgentSessionStates.Working;
        // Only a session heard from since the window opened, or since the name last changed, connects: an earlier one of the same
        // name says nothing of this attempt. Once connected, the line stays so until the name changes.
        var since = DateTimeOffset.UtcNow;
        bool connected = false;
        Action refresh = () => { };

        string Name() => AgentConnect.Name(typed, placeholder);
        bool Arrived() => connected = connected || _app.Agents is { } agents && agents.All.Any(s => s.UpdatedAt >= since && string.Equals(s.Name, Name(), StringComparison.Ordinal));

        var host = new Border();
        // On a short screen the steps scroll; the window itself never grows past the work area.
        var scroller = new ScrollViewer { Style = (Style)FindResource("SettingsScrollViewer"), Content = host, Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height - 150) };
        void Show(bool second)
        {
            var steps = new StackPanel();
            var parts = new List<Action>();
            refresh = () => { foreach (var part in parts) part(); };
            steps.Children.Add(ConnectFits(second
                ? Loc.T("适用于：工具有自己的 Hooks 或插件，或者能在固定时刻运行脚本。", "For a tool with hooks or plugins of its own, or one that can run a script at set moments.")
                : Loc.T("适用于：工具的文档写明兼容 Claude Code 的 hooks，或它的 Hooks 从标准输入读取带 {hook_event_name} 的 JSON。",
                    "For a tool whose documentation says it runs Claude Code hooks, or whose hooks read JSON with {hook_event_name} from standard input."), 12));
            steps.Children.Add(ConnectStep(1, Loc.T("为工具命名", "Name the tool"), ConnectNameBox(typed, placeholder, text =>
            {
                typed = text; since = DateTimeOffset.UtcNow; connected = false; refresh();
            }), ConnectHint(Loc.T("该工具的会话与通知在岛上以此名称显示。", "Its sessions and notices show under this name on the island."))));
            if (!second)
            {
                var hooks = ConnectCode(() => AgentConnect.HooksJson(program, Name()), parts, Loc.T("Hooks 设置", "Hooks settings"));
                steps.Children.Add(ConnectStep(2, Loc.T("将以下内容加入该工具的 Hooks 设置文件", "Add this to the tool’s hooks settings file"), hooks,
                    ConnectHint(Loc.T($"文件中已有 {{\"hooks\"}} 时，将这些事件逐项并入。最后两项的超时须保持 {AgentHarnesses.WaitingTimeoutSeconds} 秒，否则工具会提前结束等待。要显示自己的图标，在每条命令末尾加上 {{--icon}} 和图片文件的完整路径。",
                        $"Where the file already has {{\"hooks\"}}, merge these events into it. Keep {AgentHarnesses.WaitingTimeoutSeconds} seconds for the last two, so the island has time to wait for you. For an icon of its own, add {{--icon}} and the full path of a picture file to each command."))));
                steps.Children.Add(ConnectStep(3, Loc.T("在工具中开始一轮对话", "Start a turn in the tool"), ConnectLive(Name, Arrived, parts),
                    ConnectHint(Loc.T("审批和提问能否在岛上回答，取决于工具是否接受 Hooks 返回的结果。", "Whether approvals and questions can be answered on the island depends on the tool taking what the hook returns."))));
            }
            else
            {
                var report = ConnectCode(() => AgentConnect.ReportCommand(brim, Name(), Loc.T("会话编号", "SESSION"), state), parts, Loc.T("报告状态的命令", "The report command"), wrap: true);
                steps.Children.Add(ConnectStep(2, Loc.T("在以下时刻运行对应的命令", "Run the command at each of these moments"), report,
                    ConnectStates(() => state, value => { state = value; refresh(); }, parts),
                    ConnectHint(Loc.T("{--session} 填写工具自身的会话编号，同一个会话每次填写相同的值。还可以添加 {--project} 项目名、{--title} 当前任务、{--message} 最后一条回复、{--icon} 图标文件（本机的 PNG、ICO、JPEG 或 BMP 文件的完整路径）。",
                        "Give {--session} the tool’s own session id, the same value each time for one session. {--project}, {--title} (the task), {--message} (the last reply) and {--icon} (the full path of a local PNG, ICO, JPEG or BMP file) may be added."))));
                var ask = ConnectCode(() => AgentConnect.AskCommand(brim, Name(), Loc.T("请求运行命令", "Wants to run a command"), "npm test", Loc.T("允许", "Allow"), Loc.T("拒绝", "Deny")),
                    parts, Loc.T("发送通知的命令", "The notice command"), wrap: true);
                steps.Children.Add(ConnectStep(3, Loc.T("需要在岛上审批时，发送带按钮的通知（可选）", "To approve on the island, send a notice with buttons (optional)"), ask,
                    ConnectHint(Loc.T("命令结束时输出所选按钮的键（allow 或 deny）。退出码为 4（通知被关闭）或 5（超时）时，由工具按原有方式询问。",
                        "The command prints the button you chose (allow or deny) when it ends. On exit code 4 (you closed the notice) or 5 (timed out), let the tool ask as it always does."))));
                steps.Children.Add(ConnectStep(4, Loc.T("运行一次命令", "Run it once"), ConnectLive(Name, Arrived, parts)));
            }
            for (int i = 1; i < steps.Children.Count; i++) ((FrameworkElement)steps.Children[i]).Margin = new Thickness(0, 16, 0, 0);
            host.Child = steps;
            refresh();
        }

        var modes = SyncModes(Loc.T("Hooks 格式与 Claude Code 相同", "Hooks like Claude Code’s"), Loc.T("在脚本中报告状态", "Report from a script"), Show);
        modes.Margin = new Thickness(0, 0, 0, 16);
        shell.Body.Children.Add(modes);
        shell.Body.Children.Add(scroller);
        // The second option of the segmented control (SyncModes) shows the second way as it is checked.
        if (script) ((Panel)((Grid)((Border)modes).Child).Children[1]).Children.OfType<RadioButton>().Last().IsChecked = true;
        else Show(false);

        // The sessions change on this thread (AgentCenter), so the last step's line follows at once.
        void Changed() => refresh();
        if (_app.Agents is { } center)
        {
            center.Changed += Changed;
            shell.Window.Closed += (_, _) => center.Changed -= Changed;
        }
        return shell.Window;
    }

    // Plain words with code in them: each {…} is set in the code font.
    private TextBlock ConnectWords(string text, double size, string color)
    {
        var block = TextLine("", size, color);
        block.TextWrapping = TextWrapping.Wrap;
        int at = 0;
        while (at < text.Length)
        {
            int open = text.IndexOf('{', at), close = open < 0 ? -1 : text.IndexOf('}', open);
            if (open < 0 || close < 0) { block.Inlines.Add(new Run(text[at..])); break; }
            if (open > at) block.Inlines.Add(new Run(text[at..open]));
            var code = new Run(text[(open + 1)..close]) { FontFamily = ConnectMono, FontSize = size - 0.5 };
            code.SetResourceReference(TextElement.ForegroundProperty, "SettingsTextPrimary");
            block.Inlines.Add(code);
            at = close + 1;
        }
        return block;
    }

    private TextBlock ConnectFits(string text, double size) => ConnectWords(text, size, TextSecondary);
    private TextBlock ConnectHint(string text) => ConnectWords(text, 11.5, TextSecondary);

    // A numbered step: the number in a ring, its title on the ring's line, and what it holds under the title.
    private FrameworkElement ConnectStep(int number, string title, params FrameworkElement[] content)
    {
        var step = new Grid();
        step.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        step.ColumnDefinitions.Add(new ColumnDefinition());
        var ring = new Grid { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        ring.Children.Add(new Ellipse { Stroke = UI.Brush(_palette.InputBorder), StrokeThickness = 1 });
        var digit = TextLine(number.ToString(System.Globalization.CultureInfo.InvariantCulture), 11, TextSecondary);
        digit.HorizontalAlignment = HorizontalAlignment.Center; digit.VerticalAlignment = VerticalAlignment.Center;
        ring.Children.Add(digit);
        AutomationProperties.SetName(ring, number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        step.Children.Add(ring);
        var body = new StackPanel();
        var heading = TextLine(title, 13, TextPrimary, FontWeights.SemiBold);
        heading.TextWrapping = TextWrapping.Wrap; heading.LineHeight = 20; heading.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        body.Children.Add(heading);
        foreach (var part in content) { part.Margin = new Thickness(0, 7, 0, 0); body.Children.Add(part); }
        Grid.SetColumn(body, 1); step.Children.Add(body);
        return step;
    }

    // The name box: as the mail window's inputs, with the placeholder name in gray while it is empty.
    private FrameworkElement ConnectNameBox(string text, string placeholder, Action<string> changed)
    {
        var input = new TextBox { MaxLength = 64, Text = text };
        MailInput(input);
        AutomationProperties.SetName(input, placeholder);
        var words = MailPlaceholder(placeholder);
        var content = new Grid(); content.Children.Add(words); content.Children.Add(input);
        void Follow() => words.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        input.TextChanged += (_, _) => { Follow(); changed(input.Text); };
        Follow();
        var frame = MailInputFrame(content);
        frame.Height = 32; frame.Width = 240; frame.HorizontalAlignment = HorizontalAlignment.Left;
        return frame;
    }

    // A block of code to copy: read-only text that can be selected, scrolled when long, and the copy button at its top right.
    // What is copied is what the block shows at that moment.
    private FrameworkElement ConnectCode(Func<string> text, List<Action> parts, string what, bool wrap = false)
    {
        var code = new TextBox { IsReadOnly = true, IsReadOnlyCaretVisible = false, FontFamily = ConnectMono, FontSize = ConnectCodeSize, TextWrapping = TextWrapping.Wrap };
        code.Style = (Style)FindResource("SettingsNumber");
        code.TextAlignment = TextAlignment.Left; code.FontSize = ConnectCodeSize; code.VerticalContentAlignment = VerticalAlignment.Top;
        TextBlock.SetLineHeight(code, 17); TextBlock.SetLineStackingStrategy(code, LineStackingStrategy.BlockLineHeight);
        AutomationProperties.SetName(code, what);
        var view = new ScrollViewer { Style = (Style)FindResource("SettingsScrollViewer"), Content = code, Focusable = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = wrap ? double.PositiveInfinity : 166, Margin = new Thickness(12, 10, 0, 10) };
        // The text box would take the wheel for itself without scrolling; the block scrolls, and past its ends the window does.
        view.PreviewMouseWheel += (_, e) =>
        {
            if (view.ScrollableHeight <= 0 || e.Delta > 0 && view.VerticalOffset <= 0 || e.Delta < 0 && view.VerticalOffset >= view.ScrollableHeight) return;
            view.ScrollToVerticalOffset(view.VerticalOffset - e.Delta / 3.0); e.Handled = true;
        };
        string copyName = Loc.T("复制", "Copy");
        Button? copy = null;
        DispatcherTimer? back = null;
        copy = ActionButton(copyName, () =>
        {
            copy!.Content = NoticeCenter.Copy(code.Text) ? Loc.T("已复制", "Copied") : Loc.T("复制失败", "Copy failed");
            back?.Stop();
            back = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            back.Tick += (_, _) => { back.Stop(); copy.Content = copyName; };
            back.Start();
        });
        copy.Style = (Style)FindResource("SettingsOutlineButton");
        copy.Padding = new Thickness(10, 3, 10, 3); copy.FontSize = 11.5;
        copy.HorizontalAlignment = HorizontalAlignment.Right; copy.VerticalAlignment = VerticalAlignment.Top; copy.Margin = new Thickness(0, 7, 7, 0);
        AutomationProperties.SetName(copy, copyName + " " + what);
        var block = new Grid();
        block.ColumnDefinitions.Add(new ColumnDefinition()); block.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        block.Children.Add(view);
        Grid.SetColumnSpan(copy, 2); block.Children.Add(copy);
        var frame = new Border { Child = block, CornerRadius = new CornerRadius(8) };
        frame.SetResourceReference(Border.BackgroundProperty, "SettingsInset");
        parts.Add(() => { string now = text(); if (code.Text != now) code.Text = now; });
        return frame;
    }

    // The seven moments of way two, each with its --state value; the chosen one is what the command above reports.
    private FrameworkElement ConnectStates(Func<string> chosen, Action<string> choose, List<Action> parts)
    {
        var list = new StackPanel();
        var top = new Border { Height = 1 }; top.Background = UI.Brush(_palette.RowDivider);
        list.Children.Add(top);
        string[] words =
        [
            Loc.T("会话开始", "The session starts"), Loc.T("开始处理一条指令", "It starts on a prompt"), Loc.T("等待审批", "It waits for your approval"),
            Loc.T("等待回答", "It waits for your answer"), Loc.T("本轮完成", "The turn is finished"), Loc.T("空闲，等待下一条指令", "Idle, waiting for the next prompt"),
            Loc.T("会话结束", "The session ends")
        ];
        for (int i = 0; i < AgentConnect.States.Count; i++)
        {
            string value = AgentConnect.States[i];
            var label = TextLine(words[i], 12, TextPrimary); label.VerticalAlignment = VerticalAlignment.Center; label.TextTrimming = TextTrimming.CharacterEllipsis;
            var code = TextLine(value, 11.5, TextSecondary); code.FontFamily = ConnectMono; code.VerticalAlignment = VerticalAlignment.Center;
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition()); line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
            line.Children.Add(label); Grid.SetColumn(code, 1); line.Children.Add(code);
            var face = new Border { Child = line, Padding = new Thickness(8, 5, 8, 5), MinHeight = 28, BorderThickness = new Thickness(0, 0, 0, 1),
                BorderBrush = UI.Brush(_palette.RowDivider), Background = Brushes.Transparent };
            var row = new Button { Content = face, Cursor = Cursors.Hand, FocusVisualStyle = (Style)FindResource("SettingsFocus"),
                Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) } };
            AutomationProperties.SetName(row, words[i] + " " + value);
            void Paint()
            {
                bool on = chosen() == value;
                if (on) face.SetResourceReference(Border.BackgroundProperty, "SettingsAccentTint");
                else if (row.IsMouseOver) face.SetResourceReference(Border.BackgroundProperty, "SettingsFillHover");
                else face.Background = Brushes.Transparent;
                code.SetResourceReference(TextBlock.ForegroundProperty, on ? "SettingsTextPrimary" : "SettingsTextSecondary");
            }
            row.MouseEnter += (_, _) => Paint(); row.MouseLeave += (_, _) => Paint();
            row.Click += (_, _) => choose(value);
            parts.Add(Paint);
            list.Children.Add(row);
        }
        return list;
    }

    // The last step's line: waiting for the first session of the name (an amber ring), or connected (a green dot).
    private FrameworkElement ConnectLive(Func<string> name, Func<bool> arrived, List<Action> parts)
    {
        var dot = new Ellipse { Width = 7, Height = 7 };
        var words = TextLine("", 12, TextSecondary); words.TextWrapping = TextWrapping.Wrap;
        var line = new MarkedLine(dot, words, 8) { MinHeight = 18 };
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        parts.Add(() =>
        {
            bool on = arrived();
            dot.Fill = on ? UI.Brush(_palette.Positive) : Brushes.Transparent;
            dot.Stroke = on ? null : UI.Brush(_palette.Caution);
            dot.StrokeThickness = on ? 0 : 1.5;
            words.Text = on ? Loc.T($"已连接“{name()}”", $"“{name()}” is connected") : Loc.T($"正在等待“{name()}”的第一个会话", $"Waiting for the first session of “{name()}”");
        });
        return line;
    }
}
