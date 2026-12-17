using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using BrimDeck.Core;

namespace BrimDeck;

public sealed partial class SettingsWindow
{
    private Guid? _expandedSource;
    private CancellationTokenSource? _sourceTestCancellation;
    private readonly Dictionary<Guid, (Border Row, FrameworkElement Detail, Button Arrow)> _sourceRows = [];

    // The quotas each application row's ring lines were built with (RingDetails), so a reading that brings other quotas (a row just
    // added, a source that answered late) builds the row again (QuotasChanged).
    private readonly Dictionary<Guid, string> _ringChoices = [];
    // Whether anything was read counts too, so a source that answers without shares replaces "once quotas are read".
    private string RingChoices(AppEntry entry)
    {
        var snapshot = DashboardUsage.Quota(entry, _app.Deck.Snapshots);
        return (snapshot.Metrics.Count > 0 ? "read\n" : "")
            + string.Join("\n", QuotaRing.Choices(snapshot).Select(metric => metric.Id))
            + "\n--\n"
            + string.Join("\n", QuotaRing.DetailChoices(snapshot).Select(metric => metric.Id));
    }
    internal void QuotasChanged()
    {
        // While a list is open nothing is rebuilt: the list would stay on screen for a row that is gone. Its closing calls this again.
        if (!IsLoaded || _page != 3 || _appRows is null || _shownPopups.Count > 0) return;
        foreach (var entry in S.Apps.ToList())
        {
            if (!_ringChoices.TryGetValue(entry.InstanceId, out var built) || RingChoices(entry) == built) continue;
            // A row being worked in (a field being typed in, an open list) waits for a later reading, so nothing is lost.
            var row = _appRows.Children.OfType<Border>().FirstOrDefault(border => border.Tag is AppEntry shown && shown.InstanceId == entry.InstanceId);
            if (row is null || Keyboard.FocusedElement is TextBox typing && row.IsAncestorOf(typing) || OpenCombo(row)) continue;
            RefreshAppRow(entry.InstanceId);
        }
    }
    private static bool OpenCombo(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ComboBox { IsDropDownOpen: true } || OpenCombo(child)) return true;
        }
        return false;
    }

    private void CollapseSourceRows()
    {
        _expandedSource = null;
        foreach (var (_, view) in _sourceRows)
        { view.Detail.Visibility = Visibility.Collapsed; view.Row.Height = AppRowHeight; PointArrow(view.Arrow, false); }
    }
    // The same chevron as the selectors, turned to point right while the row is closed.
    private static void PointArrow(Button arrow, bool open)
    {
        if (arrow.Content is UIElement chevron) chevron.RenderTransform = new RotateTransform(open ? 0 : -90);
        AutomationProperties.SetItemStatus(arrow, open ? Loc.T("已展开", "Expanded") : Loc.T("已收起", "Collapsed"));
    }
    // The Windows 11 icon font's small chevron (ChevronDownSmall) is hinted like text and heavy enough beside a bold label.
    // Expandable rows, selectors, combo boxes and the panel's source button all use it.
    // Measured ink: the glyph's center sits at 0.4688 of its box, so it turns about that point, and the labels' glyphs sit
    // lower than their boxes, so it drops 1 DIP to meet them.
    internal static readonly Thickness ChevronDrop = new(0, 1, 0, -1);
    internal static TextBlock Chevron() => new BrowserLabel()
    {
        Text = "", FontFamily = Fonts.Icon, FontSize = 12, Margin = ChevronDrop,
        RenderTransformOrigin = new Point(.5, .4688), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center
    };
    // The chevron follows the button's foreground, so hover brightens it.
    private Button ChevronButton(string label, Action action)
    {
        var button = new Button { Content = Chevron(), Style = (Style)FindResource("SettingsGlyphButton"), Width = 18, Height = 28 };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }
    // A bare icon whose stroke follows the button, so hover brightens the icon instead of filling a box.
    private Button GlyphButton(string data, double width, double height, string label, Action action)
    {
        var icon = Stroke(data, width, height, TextSecondary); icon.StrokeThickness = 1.3; icon.RenderTransformOrigin = new Point(0.5, 0.5);
        icon.SetBinding(Shape.StrokeProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
        var button = new Button { Content = icon, Style = (Style)FindResource("SettingsGlyphButton"), ToolTip = label };
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        return button;
    }
    private void AttachSourceDetails(AppEntry entry, Grid row, Border border)
    {
        var arrow = ChevronButton(Loc.T("展开 " + entry.Name + " 配额配置", "Show " + entry.Name + " quota configuration"), () => ToggleSourceRow(entry.InstanceId));
        arrow.HorizontalAlignment = HorizontalAlignment.Right; arrow.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAutomationId(arrow, "expand-source-" + entry.InstanceId.ToString("N"));
        // Right after the drag handle, so Tab reaches the arrow at the row's left before the row's other controls (SW-05). The two
        // share the first column side by side (22 + 18 DIP), so the order changes nothing on screen.
        int handle = row.Children.OfType<UIElement>().ToList().FindIndex(child => child is GripHandle);
        row.Children.Insert(handle + 1, arrow);
        var detail = new StackPanel { Margin = new Thickness(0, 0, 0, 12) }; Grid.SetIsSharedSizeScope(detail, true);
        Grid.SetRow(detail, 1); Grid.SetColumnSpan(detail, 9);
        if (SourceDetails(entry) is { } source) { source.Margin = new Thickness(0); detail.Children.Add(source); }
        if (entry.UsageSource is ProviderId.Qoder or ProviderId.QoderCn) detail.Children.Add(QoderTokenDetails(entry.UsageSource));
        detail.Children.Add(RingDetails(entry));
        detail.Children.Add(OffPeakDetails(entry));
        bool open = _expandedSource == entry.InstanceId;
        detail.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        row.Children.Add(detail);
        if (open) border.Height = double.NaN;
        PointArrow(arrow, open);
        _sourceRows[entry.InstanceId] = (border, detail, arrow);
        row.MouseLeftButtonDown += (_, e) =>
        {
            // The press that closes a list (TogglePopup) reaches the row with the list's button not taking the mouse; it only closes the list.
            if (_shownPopups.Count > 0) return;
            if (ReferenceEquals(e.OriginalSource, row)) { ToggleSourceRow(entry.InstanceId); e.Handled = true; }
        };
    }
    internal void ToggleSourceRow(Guid id)
    {
        bool open = _expandedSource != id;
        CollapseSourceRows();
        if (open && _sourceRows.TryGetValue(id, out var view))
        { _expandedSource = id; view.Detail.Visibility = Visibility.Visible; view.Row.Height = double.NaN; PointArrow(view.Arrow, true); }
    }

    // The same help mark as the column headings of the application list, for a label inside an expanded row.
    private FrameworkElement SmallHelp(string title, Func<string> help)
    {
        var mark = Stroke("M 6,1 A 5,5 0 1 1 6,11 A 5,5 0 1 1 6,1 Z M 6,5.4 V 8.4 M 6,3.6 V 3.7", 12, 12, TextTertiary); mark.StrokeThickness = 1.1;
        // The 12 DIP mark takes the pointer 24 DIP square (SW-08); the negative margin keeps its place.
        var info = new HelpMark { Width = 24, Height = 24, Background = Brushes.Transparent, Margin = new Thickness(4 - 6, -6, -6, -6),
            VerticalAlignment = VerticalAlignment.Center, Cursor = Cursors.Help, Focusable = true, Child = mark,
            FocusVisualStyle = (Style)FindResource("SettingsSmallHelpFocus") };
        AttachSettingHelp(info, title, help);
        return info;
    }

    // Claude and Grok Bot need no site or key; the expanded row holds this row's own switch for reading the quota online.
    private FrameworkElement OnlineQuotaDetails(AppEntry entry)
    {
        bool grokBot = entry.QuotaSource == ProviderId.GrokBot;
        string title = Loc.T("联网获取额度", "Fetch quota online");
        string help = grokBot
            ? Loc.T("开启：使用 Grok Bot 桌面版的登录，联网获取每周额度。\n关闭：不联网，只显示 Grok Bot 桌面版在本机缓存的最新每周额度。",
                "On: fetches the weekly allowance online with the Grok Bot desktop app sign-in.\nOff: no network access; shows the latest weekly allowance the Grok Bot desktop app cached on this PC.")
            : Loc.T("开启：使用 Claude Code 或桌面版的登录，联网获取额度。\n关闭：不联网，只显示 Claude 桌面版在本机记录的最新额度。",
                "On: fetches the quota online with the Claude Code or desktop app sign-in.\nOff: no network access; shows the latest quota the Claude desktop app recorded on this PC.");
        return SwitchDetails(entry, title, help, grokBot ? "grokbot-online-" : "claude-online-", e => e.QuotaOnline, (e, on) => e.QuotaOnline = on);
    }

    // Antigravity: this row's switch for reading the quota from the Antigravity CLI while neither the app nor the IDE runs.
    private FrameworkElement AntigravityCliDetails(AppEntry entry)
    {
        string title = Loc.T("通过 CLI 读取", "Read via CLI");
        string help = Loc.T("开启：Antigravity 应用和 IDE 都未运行时，每次同步运行 agy -p /usage 读取额度。\n关闭：只从应用或 IDE 读取。",
            "On: while neither the Antigravity app nor the IDE runs, runs agy -p /usage on each sync to read the quota.\nOff: reads only from the app or IDE.");
        return SwitchDetails(entry, title, help, "antigravity-cli-", e => e.AntigravityCli, (e, on) => e.AntigravityCli = on);
    }

    // One labeled switch of the row's own.
    private FrameworkElement SwitchDetails(AppEntry entry, string title, string help, string automationPrefix,
        Func<AppEntry, bool> read, Action<AppEntry, bool> write)
    {
        var grid = AppColumns(); grid.Margin = new Thickness(0, 0, 0, 12);
        var line = new Grid();
        // The label column is shared with the off-peak lines below, so the switch starts where their controls start.
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        var caption = TextLine(title, 12, TextSecondary);
        var heading = new HelpHeading(caption, SmallHelp(title, () => help)) { Margin = new Thickness(16, 0, 16, 0), MinWidth = 52, VerticalAlignment = VerticalAlignment.Center };
        line.Children.Add(heading);
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = read(entry), Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, title); AutomationProperties.SetHelpText(toggle, help);
        AutomationProperties.SetAutomationId(toggle, automationPrefix + entry.InstanceId.ToString("N"));
        Grid.SetColumn(toggle, 1); line.Children.Add(toggle);
        void Set(bool on)
        {
            if (S.Entry(entry.InstanceId) is not { } current || read(current) == on) return;
            Change(s => write(s.Entry(entry.InstanceId)!, on));
        }
        toggle.Checked += (_, _) => Set(true); toggle.Unchecked += (_, _) => Set(false);
        line.Margin = new Thickness(0, 5, 0, 5);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 6); grid.Children.Add(line);
        return grid;
    }

    // Xiaomi MiMo reads its membership with a Xiaomi account signed in to here (MiMoAccount): the line says whether one is, and
    // signs in on Xiaomi's own page in a browser window of its own, or signs out.
    private CancellationTokenSource? _mimoSignIn;
    private FrameworkElement MiMoAccountDetails()
    {
        var grid = AppColumns(); grid.Margin = new Thickness(0, 0, 0, 12);
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        var caption = TextLine(Loc.T("小米账号", "Xiaomi account"), 12, TextSecondary);
        caption.Margin = new Thickness(16, 0, 16, 0); caption.MinWidth = 52; caption.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(caption);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var state = TextLine("", 12, TextPrimary); state.VerticalAlignment = VerticalAlignment.Center; state.Margin = new Thickness(0, 0, 12, 0);
        Button Outline(string id)
        {
            var button = ActionButton("", () => { }); button.Style = (Style)FindResource("SettingsOutlineButton");
            button.Height = 30; button.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetAutomationId(button, id);
            return button;
        }
        var signIn = Outline("mimo-sign-in"); var signOut = Outline("mimo-sign-out");
        signOut.Content = Loc.T("退出登录", "Sign out");
        controls.Children.Add(state); controls.Children.Add(signIn); controls.Children.Add(signOut);
        void Show()
        {
            bool waiting = _mimoSignIn is not null, signedIn = _app.MiMo.SignedIn;
            state.Text = waiting ? Loc.T("请在浏览器窗口中登录", "Sign in in the browser window") : signedIn ? Loc.T("已登录", "Signed in") : Loc.T("未登录", "Not signed in");
            signIn.Content = waiting ? Loc.T("取消", "Cancel") : signedIn ? Loc.T("重新登录", "Sign in again") : Loc.T("登录", "Sign in");
            signOut.Visibility = signedIn && !waiting ? Visibility.Visible : Visibility.Collapsed;
        }
        signIn.Click += async (_, _) =>
        {
            if (_mimoSignIn is { } running) { running.Cancel(); return; }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_app.Lifetime.Token); _mimoSignIn = cancellation;
            Show();
            try
            {
                await Task.Run(() => _app.MiMo.SignInAsync(cancellation.Token));
                SaveStatus(Loc.T("已登录小米账号", "Signed in to the Xiaomi account"));
                _ = _app.Deck.RefreshAsync();
            }
            catch (OperationCanceledException) { }
            catch (Native.MiMoAccount.SignInException ex) { SaveStatus(ex.Message, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
            { SaveStatus(Loc.T("登录失败，请重试", "Signing in failed. Try again."), true); }
            finally { if (_mimoSignIn == cancellation) _mimoSignIn = null; cancellation.Dispose(); Show(); }
        };
        signOut.Click += (_, _) => { _app.MiMo.SignOut(); Show(); _ = _app.Deck.RefreshAsync(); };
        Show();
        Grid.SetColumn(controls, 1); line.Children.Add(controls);
        line.Margin = new Thickness(0, 5, 0, 5);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 6); grid.Children.Add(line);
        return grid;
    }

    // Doubao (including DoubaoWork) and Dola read subscription quotas with a browser sign-in captured in an isolated profile (DoubaoQuotaAccount).
    private static readonly Dictionary<ProviderId, CancellationTokenSource> _doubaoSignIns = [];
    private FrameworkElement DoubaoQuotaDetails(AppEntry entry)
    {
        var id = entry.QuotaSource;
        var edition = DoubaoQuotaUsage.For(id);
        string name = ProviderCatalog.Name(id);
        string title = Loc.T(name + " 账号", name + " account");
        // Only Doubao has something to add: the account is DoubaoWork's too. Dola's label has no help.
        string? help = edition.China ? Loc.T("豆包与豆包工作共用这个账号。", "Doubao and DoubaoWork share this account.") : null;
        var grid = AppColumns(); grid.Margin = new Thickness(0, 0, 0, 12);
        var line = new Grid();
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
        line.ColumnDefinitions.Add(new ColumnDefinition());
        var caption = TextLine(title, 12, TextSecondary);
        FrameworkElement heading = help is null ? caption : new HelpHeading(caption, SmallHelp(title, () => help));
        heading.Margin = new Thickness(16, 0, 16, 0); heading.MinWidth = 52; heading.VerticalAlignment = VerticalAlignment.Center;
        line.Children.Add(heading);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var state = TextLine("", 12, TextPrimary); state.VerticalAlignment = VerticalAlignment.Center; state.Margin = new Thickness(0, 0, 12, 0);
        Button Outline(string aid)
        {
            var button = ActionButton("", () => { }); button.Style = (Style)FindResource("SettingsOutlineButton");
            button.Height = 30; button.Margin = new Thickness(0, 0, 8, 0);
            AutomationProperties.SetAutomationId(button, aid);
            return button;
        }
        string prefix = edition.China ? "doubao" : "dola";
        var signIn = Outline(prefix + "-sign-in-" + entry.InstanceId.ToString("N"));
        var signOut = Outline(prefix + "-sign-out-" + entry.InstanceId.ToString("N"));
        signOut.Content = Loc.T("退出登录", "Sign out");
        controls.Children.Add(state); controls.Children.Add(signIn); controls.Children.Add(signOut);
        var failure = TextLine("", 11.5, PanelTheme.WarningDefault); failure.TextWrapping = TextWrapping.Wrap; failure.Visibility = Visibility.Collapsed;
        void Failed(string message) { failure.Text = message; failure.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed; }
        void Show()
        {
            bool waiting = _doubaoSignIns.ContainsKey(id), signedIn = _app.DoubaoQuota.SignedIn(id);
            // The Dola session is read once its window is closed (DoubaoQuotaAccount.ReadClosedAsync).
            string waitingText = edition.China ? Loc.T("请在浏览器窗口中登录", "Sign in in the browser window") : Loc.T("登录后关闭浏览器窗口", "Sign in, then close the browser window");
            state.Text = waiting ? waitingText : signedIn ? Loc.T("已登录", "Signed in") : Loc.T("未登录", "Not signed in");
            signIn.Content = waiting ? Loc.T("取消", "Cancel") : signedIn ? Loc.T("重新登录", "Sign in again") : Loc.T("在浏览器中登录", "Sign in in the browser");
            signOut.Visibility = signedIn && !waiting ? Visibility.Visible : Visibility.Collapsed;
        }
        signIn.Click += async (_, _) =>
        {
            if (_doubaoSignIns.TryGetValue(id, out var running)) { running.Cancel(); return; }
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_app.Lifetime.Token);
            _doubaoSignIns[id] = cancellation;
            Failed("");
            Show();
            try
            {
                await Task.Run(() => _app.DoubaoQuota.SignInAsync(id, cancellation.Token));
                SaveStatus(Loc.T($"已登录 {name} 账号", $"Signed in to {name}"));
                _ = _app.Deck.RefreshAsync();
            }
            catch (OperationCanceledException) { }
            catch (Native.DoubaoQuotaAccount.SignInException ex) { Failed(ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException or System.Net.Http.HttpRequestException or System.Text.Json.JsonException)
            { Failed(Loc.T("登录失败，请重试", "Signing in failed. Try again.")); }
            finally { if (_doubaoSignIns.TryGetValue(id, out var current) && current == cancellation) _doubaoSignIns.Remove(id); cancellation.Dispose(); Show(); }
        };
        signOut.Click += (_, _) => { _app.DoubaoQuota.SignOut(id); Failed(""); Show(); _ = _app.Deck.RefreshAsync(); };
        Show();
        Grid.SetColumn(controls, 1); line.Children.Add(controls);
        line.Margin = new Thickness(0, 5, 0, 5);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 6); grid.Children.Add(line);
        // Why the last sign-in failed stays under the line until the next one starts.
        var noteLine = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        noteLine.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
        noteLine.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(failure, 1); noteLine.Children.Add(failure);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(noteLine, 1); Grid.SetColumn(noteLine, 1); Grid.SetColumnSpan(noteLine, 6); grid.Children.Add(noteLine);
        return grid;
    }

    // The expanded configuration starts under the quota source: a short label column, then fields that end midway
    // between the warning and critical colors. Labels share one width so every field starts at the same place.
    // Built-in sources without a switch, account or settings of their own open on the off-peak time alone.
    private FrameworkElement? SourceDetails(AppEntry entry)
    {
        if (ProviderCatalog.HasOnlineSwitch(entry.QuotaSource)) return OnlineQuotaDetails(entry);
        if (entry.QuotaSource == ProviderId.Antigravity) return AntigravityCliDetails(entry);
        if (entry.QuotaSource == ProviderId.MiMo) return MiMoAccountDetails();
        if (entry.QuotaSource is ProviderId.WorkBuddy or ProviderId.WorkBuddyAi) return WorkBuddyDetails(entry);
        if (entry.QuotaSource is ProviderId.Qianwen or ProviderId.QwenCloud) return QianwenDetails(entry);
        if (entry.QuotaSource is ProviderId.Doubao or ProviderId.Dola) return DoubaoQuotaDetails(entry);
        if (ProviderCatalog.IsBuiltIn(entry.QuotaSource)) return null;
        var grid = AppColumns();
        var result = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(6, 4, 6, 4) };
        Func<bool> commitSite = () => true;
        Action commitScript = () => { };
        void InvalidateTest() { result.Visibility = Visibility.Collapsed; _sourceTestCancellation?.Cancel(); }
        TextBlock? Line(string label, FrameworkElement control, int span = 5)
        {
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            // A minimum width keeps fields of different sources starting on the same line.
            var caption = TextLine(label, 12, TextSecondary); caption.Margin = new Thickness(16, 0, 16, 0); caption.VerticalAlignment = VerticalAlignment.Center; caption.MinWidth = 52;
            // An unlabeled line still shares the label width but adds no height of its own.
            if (label.Length == 0) caption.Visibility = Visibility.Collapsed;
            line.Children.Add(caption);
            control.Margin = new Thickness(0, 5, 0, 5); Grid.SetColumn(control, 1); line.Children.Add(control);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(line, grid.RowDefinitions.Count - 1); Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, span); grid.Children.Add(line);
            return label.Length > 0 ? caption : null;
        }
        // A field drawn like the display name box; the hint sits inside it until something is typed.
        Border Field(UIElement input, TextBlock hint, UIElement? trailing = null)
        {
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition()); content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            // Typed text starts 2 in from the input's edge; the hint starts 5 in, so the caret stands just before it rather than on it.
            hint.VerticalAlignment = VerticalAlignment.Center; hint.IsHitTestVisible = false; hint.TextTrimming = TextTrimming.CharacterEllipsis; hint.Margin = new Thickness(5, 0, 0, 0);
            content.Children.Add(hint); content.Children.Add(input);
            if (trailing is not null) { Grid.SetColumn(trailing, 1); content.Children.Add(trailing); }
            var field = new Border { Child = content, Height = 34, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 0, 4, 0),
                Background = UI.Brush(_palette.Input), BorderBrush = UI.Brush(_palette.InputBorder), BorderThickness = new Thickness(1) };
            FieldFocus(field, field, () => UI.Brush(_palette.InputBorder));
            return field;
        }
        TextBox Plain(string id, string name)
        {
            var box = new TextBox { Style = (Style)FindResource("SettingsNumber"), TextAlignment = TextAlignment.Left, FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center, MaxLength = 2000, Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetAutomationId(box, id + "-" + entry.InstanceId.ToString("N")); AutomationProperties.SetName(box, name);
            return box;
        }

        if (ProviderCatalog.NeedsSite(entry.QuotaSource))
        {
            bool custom = entry.QuotaSource == ProviderId.Custom;
            var site = Plain("site", Loc.T("站点地址", "Site address")); site.Text = entry.Site;
            string usage = custom ? Loc.T("可选，作为 ctx.site 传给脚本", "Optional. Passed to the script as ctx.site")
                : Loc.T("末尾的 /、/v1 和控制台路径会自动去掉", "A trailing /, /v1 or console path is removed automatically");
            var hint = TextLine(usage, 12.5, TextTertiary);
            // An HTTP address the row does not allow (one saved by an earlier version included) is not read; the line under
            // the field says why, apart from the hint inside it.
            var warning = TextLine(ProviderCatalog.HttpsRequired, 12, PanelTheme.WarningDefault); warning.TextWrapping = TextWrapping.Wrap;
            bool AllowsHttp() => S.Entry(entry.InstanceId)?.AllowHttp == true;
            void Hint()
            {
                hint.Visibility = site.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                bool insecure = Uri.TryCreate(site.Text.Trim(), UriKind.Absolute, out var typed) && ProviderCatalog.NeedsHttps(typed, AllowsHttp());
                warning.Visibility = insecure ? Visibility.Visible : Visibility.Collapsed;
            }
            bool CommitSite()
            {
                if (S.Entry(entry.InstanceId) is not { } current) return false;
                var normalized = ProviderCatalog.NormalizeSite(site.Text, !custom);
                if (normalized.Length > 0)
                {
                    try
                    {
                        var uri = ProviderCatalog.ValidateUrl(normalized, current.AllowHttp);
                        if (uri.Query.Length > 0) throw new InvalidDataException(Loc.T("站点地址不应包含查询参数。", "The site address must not contain query parameters."));
                    }
                    catch (InvalidDataException ex)
                    {
                        // HTTPS is already explained by the line under the field; other faults still go to the status bar.
                        if (!string.Equals(ex.Message, ProviderCatalog.HttpsRequired, StringComparison.Ordinal)) SaveStatus(ex.Message, true);
                        return false;
                    }
                }
                if (normalized != current.Site) Change(s => s.Entry(entry.InstanceId)!.Site = normalized);
                site.Text = normalized;
                return true;
            }
            commitSite = CommitSite;
            site.TextChanged += (_, _) => { Hint(); InvalidateTest(); };
            site.LostKeyboardFocus += (_, _) => CommitSite();
            site.KeyDown += (_, e) => { if (e.Key == Key.Enter) { CommitSite(); e.Handled = true; } };
            Line(Loc.T("站点地址", "Site address"), Field(site, hint));
            Line("", warning);

            string allowTitle = Loc.T("允许 HTTP", "Allow HTTP");
            string allowHelp = Loc.T("允许用 HTTP 访问，但 API 密钥会以明文发送。只建议在可信网络中开启，例如局域网。",
                "HTTP is allowed, but the API key is sent in plain text. Turn this on only on a trusted network, such as a LAN.");
            var allow = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = entry.AllowHttp, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(allow, allowTitle); AutomationProperties.SetHelpText(allow, allowHelp);
            AutomationProperties.SetAutomationId(allow, "allow-http-" + entry.InstanceId.ToString("N"));
            var allowLine = new StackPanel { Orientation = Orientation.Horizontal };
            var allowInfo = HelpIcon(allowTitle, () => allowHelp, 14); allowInfo.Margin = new Thickness(8, 0, 0, 0);
            allowLine.Children.Add(allow); allowLine.Children.Add(allowInfo);
            void SetAllowHttp(bool value)
            {
                if (S.Entry(entry.InstanceId) is not { } current || current.AllowHttp == value) return;
                Change(s => s.Entry(entry.InstanceId)!.AllowHttp = value);
                Hint(); InvalidateTest();
                // An HTTP address typed while it was refused is saved now that it is allowed.
                if (value) CommitSite();
            }
            allow.Checked += (_, _) => SetAllowHttp(true); allow.Unchecked += (_, _) => SetAllowHttp(false);
            Line(allowTitle, allowLine);
            Hint();
        }

        // The icon shows the current state: struck through while the key is dots, open while it is plain text.
        const string eye = "M 1,6 C 3.5,0.5 12.5,0.5 15,6 C 12.5,11.5 3.5,11.5 1,6 Z M 8,4 A 2,2 0 1 1 8,8 A 2,2 0 1 1 8,4 Z";
        const string eyeOff = eye + " M 2.5,0.5 L 13.5,11.5";
        Func<bool> commitSecret;

        if (ProviderCatalog.NeedsAkSk(entry.QuotaSource))
        {
            // The browser sign-in comes first; either it or the AccessKey below is enough, and with both the AccessKey is tried first.
            var signIn = VolcengineSignIn(entry);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(signIn, grid.RowDefinitions.Count - 1); Grid.SetColumn(signIn, 1); Grid.SetColumnSpan(signIn, 6); grid.Children.Add(signIn);
            var akBox = Plain("ak", "AccessKey ID"); akBox.MaxLength = 1024;
            var skPassword = new PasswordBox { FontSize = 12.5, MaxLength = 4096, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Foreground = UI.Brush(TextPrimary), CaretBrush = UI.Brush(_palette.Accent),
                VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetAutomationId(skPassword, "secret-" + entry.InstanceId.ToString("N")); AutomationProperties.SetName(skPassword, "Secret Access Key");
            var skVisible = Plain("secret-text", "Secret Access Key"); skVisible.MaxLength = 4096; skVisible.Visibility = Visibility.Collapsed;
            string emptyAkHint = Loc.T("填写 AccessKey ID，加密保存在本机", "Enter AccessKey ID; stored encrypted on this PC");
            string emptySkHint = Loc.T("填写 Secret Access Key，加密保存在本机", "Enter Secret Access Key; stored encrypted on this PC");
            string savedAkHint = Loc.T("已加密保存在本机，输入新值以更换", "Stored encrypted on this PC. Enter a new value to replace it");
            string savedSkHint = Loc.T("已加密保存在本机，输入新密钥以更换", "Stored encrypted on this PC. Enter a new key to replace it");
            var akHint = TextLine(entry.SecretRevision != Guid.Empty ? savedAkHint : emptyAkHint, 12.5, TextTertiary);
            var skHint = TextLine(entry.SecretRevision != Guid.Empty ? savedSkHint : emptySkHint, 12.5, TextTertiary);
            var skInputs = new Grid(); skInputs.Children.Add(skPassword); skInputs.Children.Add(skVisible);
            bool syncing = false, akDirty = false, skDirty = false, swapping = false;
            Button? reveal = null;
            VolcengineArkUsage.Credentials? ReadSavedPair()
            {
                if (S.Entry(entry.InstanceId)?.SecretRevision is not { } rev || rev == Guid.Empty) return null;
                try { return VolcengineArkUsage.ParseStaticSecret(_app.Secrets.Read(entry.InstanceId)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException or FormatException) { return null; }
            }
            void EditAk()
            {
                if (syncing) return;
                akDirty = true; akHint.Visibility = akBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; InvalidateTest();
            }
            void EditSk(string value, bool fromPassword)
            {
                if (syncing) return;
                syncing = true; if (fromPassword) skVisible.Text = value; else skPassword.Password = value; syncing = false;
                skDirty = true; skHint.Visibility = value.Length == 0 ? Visibility.Visible : Visibility.Collapsed; InvalidateTest();
            }
            bool SaveAkSk(bool requireComplete)
            {
                if (!akDirty && !skDirty) return true;
                if (S.Entry(entry.InstanceId) is null) return false;
                try
                {
                    var existing = ReadSavedPair();
                    var ak = akDirty ? akBox.Text.Trim() : (existing?.AccessKeyId ?? "");
                    var sk = skDirty ? skPassword.Password.Trim() : (existing?.SecretAccessKey ?? "");
                    if (ak.Length == 0 && sk.Length == 0)
                    {
                        _app.Secrets.Write(entry.InstanceId, "");
                        Change(s => s.Entry(entry.InstanceId)!.SecretRevision = Guid.Empty);
                        akDirty = false; skDirty = false;
                        syncing = true; akBox.Clear(); skPassword.Clear(); skVisible.Clear(); syncing = false;
                        akHint.Text = emptyAkHint; akHint.Visibility = Visibility.Visible;
                        skHint.Text = emptySkHint; skHint.Visibility = Visibility.Visible;
                        return true;
                    }
                    if (ak.Length == 0 || sk.Length == 0)
                    {
                        if (requireComplete) SaveStatus(Loc.T("请完整填写 AccessKey ID 和 Secret Access Key。", "Enter both AccessKey ID and Secret Access Key."), true);
                        return false;
                    }
                    _app.Secrets.Write(entry.InstanceId, VolcengineArkUsage.PackStaticSecret(ak, sk));
                    Change(s => s.Entry(entry.InstanceId)!.SecretRevision = Guid.NewGuid());
                    akDirty = false; skDirty = false;
                    syncing = true; akBox.Clear(); skPassword.Clear(); skVisible.Clear(); syncing = false;
                    akHint.Text = savedAkHint; akHint.Visibility = Visibility.Visible;
                    skHint.Text = savedSkHint; skHint.Visibility = Visibility.Visible;
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
                { SaveStatus(Loc.T("密钥保存失败，请检查本机设置目录。", "The key could not be saved. Check the local settings folder."), true); return false; }
            }
            void ToggleReveal()
            {
                bool show = skVisible.Visibility != Visibility.Visible, editing = skPassword.IsKeyboardFocused || skVisible.IsKeyboardFocused;
                swapping = true;
                syncing = true;
                if (!akDirty && !skDirty && show && ReadSavedPair() is { } saved)
                {
                    akBox.Text = saved.AccessKeyId;
                    skPassword.Password = saved.SecretAccessKey;
                    skVisible.Text = saved.SecretAccessKey;
                }
                else if (!akDirty && !skDirty && !show) { akBox.Clear(); skPassword.Clear(); skVisible.Clear(); }
                syncing = false;
                akHint.Visibility = akBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                skHint.Visibility = skPassword.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                skVisible.Visibility = show ? Visibility.Visible : Visibility.Collapsed; skPassword.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                if (editing)
                {
                    if (show) { skVisible.Focus(); skVisible.CaretIndex = skVisible.Text.Length; }
                    else
                    {
                        int caret = skVisible.CaretIndex;
                        skPassword.Focus();
                        typeof(PasswordBox).GetMethod("Select", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(int), typeof(int)])
                            ?.Invoke(skPassword, [caret, 0]);
                    }
                }
                swapping = false;
                ((Shape)reveal!.Content).SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse(show ? eye : eyeOff));
                AutomationProperties.SetName(reveal, show ? Loc.T("隐藏密钥", "Hide key") : Loc.T("显示密钥", "Show key"));
            }
            reveal = GlyphButton(eyeOff, 16, 12, Loc.T("显示密钥", "Show key"), () => ToggleReveal());
            reveal.Width = 28; reveal.Height = 28; reveal.Focusable = false; reveal.ToolTip = null; ((Shape)reveal.Content).StrokeThickness = 1.2;
            akBox.TextChanged += (_, _) => EditAk();
            skPassword.PasswordChanged += (_, _) => EditSk(skPassword.Password, true);
            skVisible.TextChanged += (_, _) => EditSk(skVisible.Text, false);
            akBox.LostKeyboardFocus += (_, _) => SaveAkSk(false);
            skPassword.LostKeyboardFocus += (_, _) => { if (!swapping) SaveAkSk(false); };
            skVisible.LostKeyboardFocus += (_, _) => { if (!swapping) SaveAkSk(false); };
            Line("AccessKey ID", Field(akBox, akHint));
            Line("Secret Access Key", Field(skInputs, skHint, reveal));
            // Where the AccessKey comes from: the console's API access key page, not the API Key that calls models.
            string keyPage = VolcengineArkUsage.For(entry.QuotaSource).China ? "https://console.volcengine.com/iam/keymanage" : "https://console.byteplus.com/iam/keymanage";
            var where = new BrowserLabel { FontSize = 11.5, Foreground = UI.Brush(TextSecondary), TextWrapping = TextWrapping.Wrap };
            where.Inlines.Add(new System.Windows.Documents.Run(Loc.T("在控制台的“API 访问密钥”页面创建，不是调用模型的 API Key。",
                "Create one on the console's API access key page; it is not the API Key that calls models. ")));
            where.Inlines.Add(InlineLink(Loc.T("打开密钥页面 ↗", "Open the key page ↗"), keyPage));
            Line("", where);
            commitSecret = () => SaveAkSk(true);
        }
        else
        {
            var password = new PasswordBox { FontSize = 12.5, MaxLength = 4096, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, Foreground = UI.Brush(TextPrimary), CaretBrush = UI.Brush(_palette.Accent),
                VerticalAlignment = VerticalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            AutomationProperties.SetAutomationId(password, "secret-" + entry.InstanceId.ToString("N")); AutomationProperties.SetName(password, Loc.T("API 密钥", "API key"));
            var visible = Plain("secret-text", Loc.T("API 密钥", "API key")); visible.MaxLength = 4096; visible.Visibility = Visibility.Collapsed;
            string emptyHint = entry.QuotaSource switch
            {
                ProviderId.GlmChina or ProviderId.GlmGlobal => Loc.T("GLM 套餐密钥，加密保存在本机", "GLM plan key, stored encrypted on this PC"),
                ProviderId.DeepSeek => Loc.T("DeepSeek API 密钥，加密保存在本机", "DeepSeek API key, stored encrypted on this PC"),
                ProviderId.KimiApi => Loc.T("Kimi Code API 密钥（sk-kimi-…），加密保存在本机", "Kimi Code API key (sk-kimi-…), stored encrypted on this PC"),
                ProviderId.KimiPlatform => Loc.T("Kimi 开放平台 API 密钥，加密保存在本机", "Kimi Open Platform API key, stored encrypted on this PC"),
                ProviderId.OpenCodeGo => Loc.T("OpenCode Console API 密钥（oc_sk_…），加密保存在本机", "OpenCode Console API key (oc_sk_…), stored encrypted on this PC"),
                ProviderId.CommandCodeApi => Loc.T("Command Code API 密钥，加密保存在本机", "Command Code API key, stored encrypted on this PC"),
                ProviderId.MiMoApi => Loc.T("小米 MiMo 开放平台按量计费 API 密钥（sk-…），加密保存在本机", "Xiaomi MiMo Open Platform pay-as-you-go API key (sk-…), stored encrypted on this PC"),
                ProviderId.MiMoTokenPlan => Loc.T("小米 MiMo Token Plan 密钥（tp-…），加密保存在本机", "Xiaomi MiMo Token Plan key (tp-…), stored encrypted on this PC"),
                ProviderId.OpenRouter => Loc.T("OpenRouter API 密钥（sk-or-v1-…），加密保存在本机", "OpenRouter API key (sk-or-v1-…), stored encrypted on this PC"),
                ProviderId.Custom => Loc.T("可选，加密保存在本机", "Optional, stored encrypted on this PC"),
                _ => Loc.T("填写 API 密钥，加密保存在本机", "Enter the API key; it is stored encrypted on this PC")
            };
            string savedHint = Loc.T("已加密保存在本机，输入新密钥以更换", "Stored encrypted on this PC. Enter a new key to replace it");
            var keyHint = TextLine(entry.SecretRevision != Guid.Empty ? savedHint : emptyHint, 12.5, TextTertiary);
            var inputs = new Grid(); inputs.Children.Add(password); inputs.Children.Add(visible);
            bool syncing = false, dirty = false, swapping = false;
            Button? reveal = null;
            reveal = GlyphButton(eyeOff, 16, 12, Loc.T("显示密钥", "Show key"), () => ToggleReveal());
            reveal.Width = 28; reveal.Height = 28; reveal.Focusable = false; reveal.ToolTip = null; ((Shape)reveal.Content).StrokeThickness = 1.2;
            // Only the other box is updated: writing back into the box being typed in would move its caret to the start.
            void EditSecret(string value, bool fromPassword)
            {
                if (syncing) return;
                syncing = true; if (fromPassword) visible.Text = value; else password.Password = value; syncing = false;
                dirty = true; keyHint.Visibility = value.Length == 0 ? Visibility.Visible : Visibility.Collapsed; InvalidateTest();
            }
            password.PasswordChanged += (_, _) => EditSecret(password.Password, true); visible.TextChanged += (_, _) => EditSecret(visible.Text, false);
            void SaveSecret()
            {
                if (!dirty || S.Entry(entry.InstanceId) is null) return;
                try
                {
                    var secret = password.Password.Trim();
                    _app.Secrets.Write(entry.InstanceId, secret);
                    Change(s => s.Entry(entry.InstanceId)!.SecretRevision = secret.Length == 0 ? Guid.Empty : Guid.NewGuid());
                    dirty = false;
                    syncing = true; password.Clear(); visible.Clear(); syncing = false;
                    keyHint.Text = S.Entry(entry.InstanceId)!.SecretRevision == Guid.Empty ? emptyHint : savedHint;
                    keyHint.Visibility = Visibility.Visible;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException)
                { SaveStatus(Loc.T("密钥保存失败，请检查本机设置目录。", "The key could not be saved. Check the local settings folder."), true); }
            }
            // Swapping the dots for plain text hides the box being typed in; that is not leaving the field, so nothing is saved.
            void ToggleReveal()
            {
                bool show = visible.Visibility != Visibility.Visible, editing = password.IsKeyboardFocused || visible.IsKeyboardFocused;
                swapping = true;
                syncing = true;
                // With nothing typed, revealing shows the saved key and hiding puts the saved hint back.
                if (!dirty && show && S.Entry(entry.InstanceId)?.SecretRevision is { } revision && revision != Guid.Empty)
                {
                    string saved = "";
                    try { saved = _app.Secrets.Read(entry.InstanceId); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or System.Text.Json.JsonException or FormatException) { }
                    password.Password = saved; visible.Text = saved;
                }
                else if (!dirty && !show) { password.Clear(); visible.Clear(); }
                syncing = false;
                keyHint.Visibility = password.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                visible.Visibility = show ? Visibility.Visible : Visibility.Collapsed; password.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                if (editing)
                {
                    if (show) { visible.Focus(); visible.CaretIndex = visible.Text.Length; }
                    else
                    {
                        // PasswordBox puts the caret at the start when focused and exposes no caret property;
                        // its internal Select(start, length) keeps the caret where it was in the plain-text box.
                        int caret = visible.CaretIndex;
                        password.Focus();
                        typeof(PasswordBox).GetMethod("Select", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, [typeof(int), typeof(int)])
                            ?.Invoke(password, [caret, 0]);
                    }
                }
                swapping = false;
                ((Shape)reveal!.Content).SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse(show ? eye : eyeOff));
                AutomationProperties.SetName(reveal, show ? Loc.T("隐藏密钥", "Hide key") : Loc.T("显示密钥", "Show key"));
            }
            password.LostKeyboardFocus += (_, _) => { if (!swapping) SaveSecret(); };
            visible.LostKeyboardFocus += (_, _) => { if (!swapping) SaveSecret(); };
            Line(entry.QuotaSource == ProviderId.Custom ? Loc.T("API 密钥（可选）", "API key (optional)") : Loc.T("API 密钥", "API key"), Field(inputs, keyHint, reveal));
            commitSecret = () => { SaveSecret(); return !dirty; };
        }

        if (entry.QuotaSource == ProviderId.Custom)
        {
            var (frame, code) = ScriptEditor.Create(entry.Script, _palette);
            AutomationProperties.SetAutomationId(code, "script-" + entry.InstanceId.ToString("N")); AutomationProperties.SetName(code, Loc.T("配额脚本", "Quota script"));
            void SaveCode() { if (S.Entry(entry.InstanceId) is { } current && current.Script != code.Text) Change(s => s.Entry(entry.InstanceId)!.Script = code.Text); }
            commitScript = SaveCode;
            code.IsKeyboardFocusWithinChanged += (_, _) => { if (!code.IsKeyboardFocusWithin) SaveCode(); };
            code.TextChanged += (_, _) => InvalidateTest();
            // The code reaches across to the show switch: the switch is 38 wide and centred in its 50-wide column, so the frame stops 6 short of it.
            var codeLabel = Line(Loc.T("代码", "Code"), frame, 7)!; codeLabel.VerticalAlignment = VerticalAlignment.Top; codeLabel.Margin = new Thickness(16, 13, 16, 0);
            frame.Margin = new Thickness(0, 5, 6, 5);
        }

        var test = ActionButton(Loc.T("测试连接", "Test connection"), () => { }); test.Style = (Style)FindResource("SettingsOutlineButton");
        test.Height = 34; test.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetAutomationId(test, "test-source-" + entry.InstanceId.ToString("N"));
        test.Click += async (_, _) =>
        {
            if (!commitSite()) return;
            commitScript();
            if (!commitSecret() || S.Entry(entry.InstanceId) is not { } current) return;
            _sourceTestCancellation?.Cancel();
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_app.Lifetime.Token); _sourceTestCancellation = cancellation;
            var configuration = current.ConfigurationKey;
            test.IsEnabled = false; test.Content = Loc.T("正在测试…", "Testing…"); result.Visibility = Visibility.Collapsed;
            try
            {
                var response = await _app.Usage.TestProviderAsync(current, cancellation.Token);
                if (cancellation.IsCancellationRequested || S.Entry(entry.InstanceId)?.ConfigurationKey != configuration) return;
                result.Children.Clear(); result.Visibility = Visibility.Visible;
                var snapshot = response.Snapshot;
                result.Children.Add(TextLine(snapshot.StatusLabel + Loc.T($" · {response.Seconds:0.0} 秒", $" · {response.Seconds:0.0} s"), 12, TextPrimary, FontWeights.SemiBold));
                // The first line already names the state, so only the extra explanation is shown below it.
                string separator = Loc.T("；", "; ");
                var explanation = snapshot.Status.StartsWith(snapshot.StatusLabel + separator, StringComparison.Ordinal) ? snapshot.Status[(snapshot.StatusLabel.Length + separator.Length)..] : snapshot.Status;
                if (explanation.Length > 0 && explanation != snapshot.StatusLabel)
                { var description = TextLine(explanation, 11.5, TextSecondary); description.TextWrapping = TextWrapping.Wrap; description.Margin = new Thickness(0, 3, 0, 0); result.Children.Add(description); }
                if (snapshot.LiveQuota && snapshot.Details.Count > 0)
                { var details = TextLine(string.Join("\n", snapshot.Details.Select(p => p.Key + Loc.T("：", ": ") + p.Value)), 11.5, TextSecondary); details.TextWrapping = TextWrapping.Wrap; result.Children.Add(details); }
                if (response.Logs.Count > 0) { var logs = TextLine(string.Join("\n", response.Logs), 11.5, TextSecondary); logs.TextWrapping = TextWrapping.Wrap; result.Children.Add(logs); }
            }
            catch (OperationCanceledException) { }
            finally { test.Content = Loc.T("测试连接", "Test connection"); test.IsEnabled = true; if (_sourceTestCancellation == cancellation) _sourceTestCancellation = null; cancellation.Dispose(); }
        };
        Line("", test);
        Line("", result);
        return grid;
    }

    // This row's collapsed quota ring (QuotaRing.For): which quotas it shows in the style chosen above the applications, one line
    // per ring under the same label column as the target balance and the off-peak time. The style, what the arcs show and the
    // letters' switch are shared by every row and set above the applications (QuotaRingSection); the letter is the display name's.
    private FrameworkElement RingDetails(AppEntry entry)
    {
        var grid = AppColumns();
        Guid id = entry.InstanceId;
        var snapshot = DashboardUsage.Quota(entry, _app.Deck.Snapshots);
        var choices = QuotaRing.Choices(snapshot);
        _ringChoices[id] = RingChoices(entry);
        // top: the heading stands level with the control's first row (34 high under a margin of 2), for a control that wraps.
        void Line(string label, Func<string>? help, FrameworkElement control, bool top = false)
        {
            var line = new Grid();
            // The label column is shared with the lines above and below, so the controls start where theirs start.
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            var caption = TextLine(label, 12, TextSecondary);
            FrameworkElement heading = help is null ? caption : new HelpHeading(caption, SmallHelp(label, help));
            heading.Margin = new Thickness(16, 0, 16, 0); heading.MinWidth = 52; heading.VerticalAlignment = VerticalAlignment.Center;
            line.Children.Add(top ? new Grid { Height = 38, VerticalAlignment = VerticalAlignment.Top, Children = { heading } } : heading);
            Grid.SetColumn(control, 1); line.Children.Add(control);
            line.Margin = new Thickness(0, 5, 0, 5);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(line, grid.RowDefinitions.Count - 1); Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 6); grid.Children.Add(line);
        }
        string Name(UsageMetric metric) => metric.Kind == MetricKind.Text ? metric.Label : UI.QuotaLabel(new Quota(metric.Label, 0, null, metric.Window));
        // A chosen quota the source does not report now stays listed, so the choice is kept while the quota is away.
        string Label(string quota) => choices.FirstOrDefault(metric => metric.Id == quota) is { } metric ? Name(metric)
            : UI.QuotaLabel(new Quota(quota, 0, null)) + Loc.T("（暂无数据）", " (no data)");
        ComboBox Combo(string name, List<(string Id, string Label)> options, string selected, Action<string> choose)
        {
            var box = new ComboBox { Width = 140, Style = (Style)FindResource("SettingsCombo"), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left,
                ItemsSource = options.Select(option => option.Label).ToList(), SelectedIndex = Math.Max(0, options.FindIndex(option => option.Id == selected)) };
            AutomationProperties.SetName(box, entry.Name + " " + name); PopupMotion.Attach(box);
            // A reading that came while the list was open left the row as it was (QuotasChanged).
            box.DropDownClosed += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, QuotasChanged);
            box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0 && options[box.SelectedIndex].Id != selected) choose(options[box.SelectedIndex].Id); };
            return box;
        }
        TextBlock Note(string text) { var note = TextLine(text, 11.5, TextTertiary); note.VerticalAlignment = VerticalAlignment.Center; note.TextWrapping = TextWrapping.Wrap; return note; }

        // Every balance and amount spent has its own target, on one line apart from the rings: the account balance's is the row's
        // target balance (AppEntry.BalanceTarget), any other's is in AppEntry.QuotaTargets; the rings, the panel's bars and the notices
        // all follow them (DashboardUsage.Quota).
        bool hasAccount = ProviderCatalog.HasAccountBalance(entry.QuotaSource);
        void Targets()
        {
            var items = choices.Where(metric => QuotaRing.IsAccountBalance(metric) && hasAccount || QuotaRing.TakesTarget(metric))
                .Select(metric => (Account: QuotaRing.IsAccountBalance(metric) && hasAccount, metric.Id, Name: Name(metric))).ToList();
            // Before anything is read the account balance is offered, as the source has one; once read, only what the source reports.
            if (hasAccount && snapshot.Metrics.Count == 0) items.Insert(0, (true, "", Loc.T("账户余额", "Account balance")));
            if (items.Count == 0) return;
            var panel = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var item in items)
            {
                // The names share one width (the expanded area is a size-sharing scope), so the fields stand in columns when they wrap.
                var pair = new Grid { Margin = new Thickness(0, 2, 24, 2) };
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "TargetName" });
                pair.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var name = Note(item.Name); name.Margin = new Thickness(0, 0, 8, 0);
                var field = Field(item.Account, item.Id, item.Name); Grid.SetColumn(field, 1);
                pair.Children.Add(name); pair.Children.Add(field);
                panel.Children.Add(pair);
            }
            Line(Loc.T("目标金额", "Targets"), () => Loc.T("以填写的金额为 100%：余额按剩余比例计算，例如目标 100、剩余 20 时显示已用 80%；扣费按已花比例计算。配额环、展开面板的进度条、预警颜色与提醒都按它计算。留空时只显示金额。",
                "The amount entered counts as 100%: a balance is shown by what is left (with 100 as the target and 20 left, 80% is shown as used), spending by what is spent. The quota rings, the panel's bars, warning colors and notices all follow it. Left empty, only the amount is shown."), panel, top: true);
        }
        FrameworkElement Field(bool account, string quota, string name)
        {
            static string Format(decimal? value) => value?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
            decimal? Saved() => S.Entry(id) is not { } current ? null : account ? current.BalanceTarget : current.QuotaTargets.TryGetValue(quota, out var value) ? value : null;
            var input = new TextBox { Style = (Style)FindResource("SettingsNumber"), TextAlignment = TextAlignment.Left, FontSize = 12.5, MaxLength = 20,
                VerticalAlignment = VerticalAlignment.Center, Text = Format(Saved()) };
            AutomationProperties.SetName(input, entry.Name + " " + name + (account ? Loc.T(" 目标余额", " target balance") : Loc.T(" 目标金额", " target")));
            var hint = TextLine(Loc.T("未设置", "Not set"), 12.5, TextTertiary);
            hint.VerticalAlignment = VerticalAlignment.Center; hint.IsHitTestVisible = false; hint.Margin = new Thickness(5, 0, 0, 0);
            var content = new Grid(); content.Children.Add(hint); content.Children.Add(input);
            var field = new Border { Child = content, Width = 110, Height = 34, HorizontalAlignment = HorizontalAlignment.Left, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 0, 10, 0),
                Background = UI.Brush(_palette.Input), BorderBrush = UI.Brush(_palette.InputBorder), BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center };
            FieldFocus(field, field, () => UI.Brush(_palette.InputBorder));
            field.MouseLeftButtonDown += (_, e) => { input.Focus(); e.Handled = true; };
            void Hint() => hint.Visibility = input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            void Commit()
            {
                if (S.Entry(id) is null) return;
                // A currency sign or thousands separator copied with the amount is accepted, as for the target balance.
                var text = input.Text.Trim().TrimStart('¥', '￥', '$').Replace(",", "").Replace("，", "").Replace('．', '.').Trim();
                decimal? value = null;
                if (text.Length > 0)
                {
                    if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0 || parsed > AppPresets.MaximumBalanceTarget)
                    {
                        SaveStatus(account ? Loc.T("目标余额必须是大于 0 的金额，例如 100。", "The target balance must be an amount greater than 0, such as 100.")
                            : Loc.T("目标金额必须是大于 0 的金额，例如 100。", "The target must be an amount greater than 0, such as 100."), true);
                        input.Text = Format(Saved()); Hint();
                        return;
                    }
                    value = decimal.Round(parsed, 2, MidpointRounding.AwayFromZero);
                }
                if (value != Saved())
                    Change(s =>
                    {
                        var changed = s.Entry(id)!;
                        if (account) { changed.BalanceTarget = value; return; }
                        var targets = new Dictionary<string, decimal>(changed.QuotaTargets);
                        if (value is { } amount) targets[quota] = amount; else targets.Remove(quota);
                        changed.QuotaTargets = targets;
                    });
                input.Text = Format(value); Hint();
            }
            input.TextChanged += (_, _) => Hint();
            input.LostKeyboardFocus += (_, _) => Commit();
            input.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { Commit(); e.Handled = true; }
                else if (e.Key == Key.Escape) { input.Text = Format(Saved()); Hint(); e.Handled = true; }
            };
            Hint();
            return field;
        }
        Targets();

        // The quotas written beside this application's collapsed ring, as chips; none writes the ones its ring shows
        // (QuotaRing.DetailMetrics). Shown only while something is written beside the rings and there is more than one to choose.
        // A chosen quota the source does not report now stays as a chip, so it can be taken off.
        void BesideRing()
        {
            if (!S.ShowsQuotaDetails) return;
            List<(string Id, string Label)> options = [.. QuotaRing.DetailChoices(snapshot).Select(metric => (metric.Id, Name(metric)))];
            foreach (var saved in entry.CompactQuotas)
                if (options.All(option => !string.Equals(option.Id, saved, StringComparison.Ordinal))) options.Add((saved, Label(saved)));
            if (options.Count <= 1 && entry.CompactQuotas.Count == 0) return;
            var chips = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var selected = entry.CompactQuotas.ToHashSet(StringComparer.Ordinal);
            foreach (var (metricId, metricLabel) in options)
            {
                var chip = new ToggleButton { Style = (Style)FindResource("SettingsPickChip"), Content = new BrowserLabel { Text = metricLabel, VerticalAlignment = VerticalAlignment.Center },
                    IsChecked = selected.Contains(metricId), Margin = new Thickness(0, 3, 8, 3) };
                AutomationProperties.SetName(chip, entry.Name + Loc.T(" 环旁额度 ", " beside the ring: ") + metricLabel);
                void Choose(bool on) => Change(s =>
                {
                    if (s.Entry(id) is not { } target) return;
                    var next = target.CompactQuotas.Where(quota => !string.Equals(quota, metricId, StringComparison.Ordinal)).ToList();
                    if (on) next.Add(metricId);
                    target.CompactQuotas = next;
                });
                chip.Checked += (_, _) => Choose(true); chip.Unchecked += (_, _) => Choose(false);
                chips.Children.Add(chip);
            }
            if (S.ShowsQuotaRings)
                Line(Loc.T("环旁额度", "Beside the ring"), () => Loc.T("选择在收起形态的配额环旁写出哪几项额度。都不选时，写配额环上显示的额度；全部选中即写出全部额度。写哪些内容，在上方“环旁文字”中选择。",
                    "Chooses which quotas are written beside the collapsed ring. With none chosen, those the ring shows are written; choose all to write every quota. What is written is chosen under Beside the rings above."), chips, top: true);
            else
                Line(Loc.T("显示的额度", "Quotas shown"), () => Loc.T("选择在收起形态中写出哪几项额度。都不选时，写账户余额，没有余额时写已用比例最高的一项；全部选中即写出全部额度。写哪些内容，在上方“显示文字”中选择。",
                    "Chooses which quotas are written in the collapsed row. With none chosen, the account balance is written, else the most used quota; choose all to write every quota. What is written is chosen under Words shown above."), chips, top: true);
        }

        // The order of the quota groups in the expanded panel (Claude's organizations, Antigravity's models), as chips dragged
        // sideways into place, or moved with Alt+Left/Right.
        void GroupOrder()
        {
            if (entry.QuotaSource is not (ProviderId.Claude or ProviderId.Antigravity)) return;
            var groups = QuotaRing.OrderGroups(choices, m => m.Label, entry.QuotaGroupOrder, entry.QuotaSource, m => m.Window)
                .Select(g => QuotaRing.GroupName(g[0].Label)).Where(name => name.Length > 0).ToList();
            if (groups.Count <= 1) return;
            const double gap = 8;
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            void Save(int from, int to)
            {
                if (from == to) return;
                var shown = groups.ToList();
                Change(s => { if (s.Entry(id) is { } target) target.QuotaGroupOrder = QuotaRing.MoveGroupOrder(target.QuotaGroupOrder, shown, from, to); });
                var moved = groups[from]; groups.RemoveAt(from); groups.Insert(to, moved);
            }
            foreach (var group in groups)
            {
                var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                content.Children.Add(Grip(TextTertiary));
                content.Children.Add(new BrowserLabel { Text = group, FontSize = 12.5, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
                var chip = new GripHandle { Height = 32, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1), Padding = new Thickness(8, 0, 10, 0),
                    Margin = new Thickness(0, 0, gap, 0), Child = content, Background = Brushes.Transparent, Cursor = Cursors.SizeWE, Focusable = true,
                    FocusVisualStyle = (Style)FindResource("SettingsFocus"), RenderTransform = new TranslateTransform() };
                chip.SetResourceReference(Border.BorderBrushProperty, "SettingsInputBorder");
                AutomationProperties.SetName(chip, Loc.T($"{group}：拖动，或按 Alt+←/→ 调整顺序", $"{group}: drag, or press Alt+Left/Right, to move it"));
                Border[] chips = []; double[] lefts = [], widths = [];
                int from = -1, target = -1; double grab = 0;
                void Begin(MouseButtonEventArgs e)
                {
                    chips = [.. row.Children.OfType<Border>()];
                    widths = [.. chips.Select(c => c.ActualWidth)];
                    lefts = new double[chips.Length];
                    for (int i = 1; i < chips.Length; i++) lefts[i] = lefts[i - 1] + widths[i - 1] + gap;
                    from = target = Array.IndexOf(chips, chip);
                    grab = e.GetPosition(row).X - lefts[from];
                    chip.Focus(); Panel.SetZIndex(chip, 2);
                    if (!chip.CaptureMouse()) { from = -1; Panel.SetZIndex(chip, 0); }
                }
                void Place(int to)
                {
                    var others = chips.Where((_, i) => i != from).ToList();
                    others.Insert(to, chips[from]);
                    double x = 0;
                    foreach (var other in others)
                    {
                        int i = Array.IndexOf(chips, other);
                        if (i != from) ((TranslateTransform)other.RenderTransform).X = x - lefts[i];
                        x += widths[i] + gap;
                    }
                }
                void End(bool commit)
                {
                    if (from < 0) return;
                    int start = from, end = target; from = -1;
                    if (chip.IsMouseCaptured) chip.ReleaseMouseCapture();
                    foreach (var other in chips) ((TranslateTransform)other.RenderTransform).X = 0;
                    Panel.SetZIndex(chip, 0);
                    if (!commit || end == start) return;
                    row.Children.Remove(chip); row.Children.Insert(end, chip);
                    Save(start, end);
                }
                chip.MouseLeftButtonDown += (_, e) => { Begin(e); e.Handled = true; };
                chip.MouseMove += (_, e) =>
                {
                    if (from < 0 || !chip.IsMouseCaptured) return;
                    double left = Math.Clamp(e.GetPosition(row).X - grab, 0, lefts[^1] + widths[^1] - widths[from]);
                    ((TranslateTransform)chip.RenderTransform).X = left - lefts[from];
                    // A chip passes a neighbour once its edge passes the neighbour's middle.
                    int to = Enumerable.Range(0, chips.Length).Count(i => i < from ? left >= lefts[i] + widths[i] / 2 : i > from && left + widths[from] > lefts[i] + widths[i] / 2);
                    if (to != target) { target = to; Place(to); }
                };
                chip.MouseLeftButtonUp += (_, e) => { if (from >= 0) { End(true); e.Handled = true; } };
                chip.LostMouseCapture += (_, e) => { if (e.OriginalSource == chip) End(false); };
                chip.PreviewKeyDown += (_, e) =>
                {
                    if (Keyboard.Modifiers != ModifierKeys.Alt || e.Key != Key.System || e.SystemKey is not (Key.Left or Key.Right)) return;
                    int at = row.Children.IndexOf(chip), to = at + (e.SystemKey == Key.Right ? 1 : -1);
                    e.Handled = true;
                    if (to < 0 || to >= row.Children.Count) return;
                    row.Children.Remove(chip); row.Children.Insert(to, chip); chip.Focus();
                    Save(at, to);
                };
                row.Children.Add(chip);
            }
            Line(Loc.T("展开顺序", "Group order"), () => Loc.T("拖动分组，调整展开面板中各分组的先后顺序。", "Drag the groups to set their order in the expanded panel."), row);
        }

        // Without rings there is no ring quota to choose, only the quotas written in the row.
        if (!S.ShowsQuotaRings)
        {
            BesideRing();
            GroupOrder();
            return grid;
        }
        if (S.QuotaRingStyle == QuotaRingStyle.Single)
        {
            // By default the single ring shows the account balance where the source has one, else the most used quota (QuotaRing.For).
            var account = choices.FirstOrDefault(QuotaRing.IsAccountBalance);
            List<(string Id, string Label)> options = [("", account is not null ? Name(account) : hasAccount && snapshot.Metrics.Count == 0 ? Loc.T("账户余额", "Account balance") : Loc.T("已用最高的一项", "Most used")),
                .. choices.Where(metric => metric != account).Select(metric => (metric.Id, Name(metric)))];
            if (entry.SingleRingQuota.Length > 0 && choices.All(metric => metric.Id != entry.SingleRingQuota)) options.Add((entry.SingleRingQuota, Label(entry.SingleRingQuota)));
            string title = Loc.T("配额环额度", "Ring quota");
            Line(title, null, Combo(title, options, account is not null && entry.SingleRingQuota == account.Id ? "" : entry.SingleRingQuota,
                quota => { Change(s => s.Entry(id)!.SingleRingQuota = quota); RefreshAppRow(id); }));
            BesideRing();
            GroupOrder();
            return grid;
        }

        bool automatic = entry.RingQuotas.Count == 0;
        var slots = (automatic ? QuotaRing.Automatic(snapshot) : entry.RingQuotas).Take(QuotaRing.MaximumRings).ToList();
        List<(string Id, string Label)> quotas = [.. choices.Select(metric => (metric.Id, Name(metric)))];
        foreach (var saved in entry.RingQuotas) if (choices.All(metric => metric.Id != saved)) quotas.Add((saved, Label(saved)));
        if (quotas.Count == 0)
        {
            // Nothing read yet, or a source whose figures have nothing to draw (text only).
            Line(Loc.T("外环额度", "Outer ring"), null, Note(snapshot.Metrics.Count == 0 ? Loc.T("读取到额度后可以选择。", "Can be chosen once quotas are read.")
                : Loc.T("这个来源没有可按比例显示的额度，配额环显示为满环。", "This source has no quota with a share to show; its ring is drawn full.")));
            BesideRing();
            return grid;
        }
        while (slots.Count < QuotaRing.MaximumRings) slots.Add("");
        string[] names = [Loc.T("外环额度", "Outer ring"), Loc.T("中环额度", "Middle ring"), Loc.T("内环额度", "Inner ring")];
        for (int i = 0; i < QuotaRing.MaximumRings; i++)
        {
            int slot = i;
            // Any ring may be left out; the others keep their places.
            List<(string Id, string Label)> options = [("", Loc.T("不显示", "None")), .. quotas];
            var box = Combo(names[slot], options, slots[slot], quota =>
            {
                var chosen = slots.ToList();
                // A quota already in another ring trades places with this ring's quota, so no quota shows twice.
                int other = quota.Length > 0 ? chosen.IndexOf(quota) : -1;
                if (other >= 0 && other != slot) chosen[other] = chosen[slot];
                chosen[slot] = quota;
                // Each ring keeps its place; leaving every ring out goes back to the default rings (QuotaRing.Slots).
                var kept = QuotaRing.Slots(chosen);
                Change(s => s.Entry(id)!.RingQuotas = kept);
                RefreshAppRow(id);
            });
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(box);
            if (slot == 0)
            {
                // Beside the outer ring, always: the way back to the default rings (an empty choice, QuotaRing.For).
                var reset = ActionButton(Loc.T("恢复默认", "Restore defaults"), () =>
                {
                    if (S.Entry(id)?.RingQuotas.Count is not > 0) return;
                    Change(s => s.Entry(id)!.RingQuotas = []); RefreshAppRow(id);
                });
                reset.FontSize = 11; reset.Margin = new Thickness(12, 0, 0, 0); reset.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetName(reset, entry.Name + Loc.T(" 配额环恢复默认", " quota rings restore defaults"));
                line.Children.Add(reset);
            }
            Line(names[slot], null, line);
        }
        BesideRing();
        GroupOrder();
        return grid;
    }

    // Every row's expanded area ends with its off-peak time: daily periods, each dragged out on a bar from noon to noon,
    // and, once there is a period, the color the panel draws this row's quotas in during them. The labels share the
    // source configuration's label width, so every control in the expanded area starts at the same place.
    private FrameworkElement OffPeakDetails(AppEntry entry)
    {
        var grid = AppColumns();
        string id = entry.InstanceId.ToString("N");
        void Line(string label, FrameworkElement control)
        {
            var line = new Grid();
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = "SourceLabel" });
            line.ColumnDefinitions.Add(new ColumnDefinition());
            // The heading stands level with the first control, which is 34 high under a margin of 5.
            var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(16, 5, 16, 0), Height = 34, MinWidth = 52, VerticalAlignment = VerticalAlignment.Top };
            var caption = TextLine(label, 12, TextSecondary); caption.VerticalAlignment = VerticalAlignment.Center; heading.Children.Add(caption);
            line.Children.Add(heading);
            Grid.SetColumn(control, 1); line.Children.Add(control);
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(line, grid.RowDefinitions.Count - 1); Grid.SetColumn(line, 1); Grid.SetColumnSpan(line, 5); grid.Children.Add(line);
        }
        string Span(int start, int end) => OffPeakPeriod.Format(start) + " – " + (end <= start ? Loc.T("次日 ", "next day ") : "") + OffPeakPeriod.Format(end);

        var periods = new StackPanel();
        for (int i = 0; i < entry.OffPeak.Count; i++)
        {
            int index = i;
            var saved = entry.OffPeak[index];
            var period = new Grid { Margin = new Thickness(0, 5, 0, 5), Height = 34 };
            period.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 380 });
            period.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            period.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var bar = new OffPeakBar(saved.Start, saved.End)
            {
                Track = UI.Brush(_palette.Border), Range = UI.Brush(entry.OffPeakColor.Length > 0 ? PanelTheme.Readable(entry.OffPeakColor) : PanelTheme.AppTheme(entry)), Knobs = Brushes.White,
                Outline = UI.Brush(_palette.Border), FocusRing = UI.Brush(_palette.Accent), Scale = UI.Brush(TextTertiary),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            AutomationProperties.SetAutomationId(bar, "offpeak-bar-" + index + "-" + id);
            var times = TextLine(Span(saved.Start, saved.End), 12.5, TextPrimary); times.VerticalAlignment = VerticalAlignment.Center;
            times.Margin = new Thickness(16, 0, 0, 0);
            void Describe() => AutomationProperties.SetName(bar, Loc.T($"低峰时段 {index + 1}：", $"Off-peak period {index + 1}: ") + Span(bar.Start, bar.End));
            Describe();
            bar.Moved += () => { times.Text = Span(bar.Start, bar.End); Describe(); };
            bar.Committed += () =>
            {
                if (S.Entry(entry.InstanceId)?.OffPeak.ElementAtOrDefault(index) is not { } current || current.Start == bar.Start && current.End == bar.End) return;
                Change(s => { var changed = s.Entry(entry.InstanceId)!.OffPeak[index]; changed.Start = bar.Start; changed.End = bar.End; });
            };
            Grid.SetColumn(times, 1);
            var cross = Stroke("M 0,0 L 8,8 M 8,0 L 0,8", 8, 8, TextSecondary);
            cross.SetBinding(Shape.StrokeProperty, new Binding("Foreground") { RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Button), 1) });
            var remove = new Button { Style = (Style)FindResource("SettingsGlyphButton"), Content = cross, Width = 24, Height = 26, Padding = new Thickness(0),
                Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(remove, Loc.T($"删除低峰时段 {index + 1}", $"Remove off-peak period {index + 1}"));
            AutomationProperties.SetAutomationId(remove, "offpeak-remove-" + index + "-" + id);
            remove.Click += (_, _) => { Change(s => s.Entry(entry.InstanceId)!.OffPeak.RemoveAt(index)); RefreshAppRow(entry.InstanceId); };
            Grid.SetColumn(remove, 2);
            period.Children.Add(bar); period.Children.Add(times); period.Children.Add(remove);
            periods.Children.Add(period);
        }
        // Drawn like "Add app" under the application list: the plus and label only, filled on hover. The negative margin
        // puts the plus where the controls above start.
        bool full = entry.OffPeak.Count >= AppPresets.MaximumOffPeakPeriods;
        var add = ActionButton("", () =>
        {
            Change(s => s.Entry(entry.InstanceId)!.OffPeak.Add(new OffPeakPeriod()));
            RefreshAppRow(entry.InstanceId);
        });
        add.HorizontalAlignment = HorizontalAlignment.Left; add.Height = 34; add.Margin = new Thickness(-10, 5, 0, 5); add.Padding = new Thickness(10, 0, 12, 0); add.IsEnabled = !full;
        var addContent = new StackPanel { Orientation = Orientation.Horizontal };
        addContent.Children.Add(Stroke("M 5,0 L 5,10 M 0,5 L 10,5", 10, 10, TextSecondary));
        var addLabel = TextLine(Loc.T("添加时段", "Add period"), 12.5, TextSecondary); addLabel.Margin = new Thickness(8, 0, 0, 0); addLabel.VerticalAlignment = VerticalAlignment.Center;
        addContent.Children.Add(addLabel); add.Content = addContent;
        if (full) { add.ToolTip = Loc.T($"最多 {AppPresets.MaximumOffPeakPeriods} 个时段", $"Up to {AppPresets.MaximumOffPeakPeriods} periods"); ToolTipService.SetShowOnDisabled(add, true); }
        AutomationProperties.SetName(add, Loc.T("添加低峰时段", "Add off-peak period")); AutomationProperties.SetAutomationId(add, "offpeak-add-" + id);
        periods.Children.Add(add);
        Line(Loc.T("低峰时间", "Off-peak time"), periods);

        if (entry.OffPeak.Count > 0)
        {
            // Three swatches, as the row has them: an unchosen one shows the row's usual color for its level, which the panel
            // keeps drawing during off-peak periods.
            var swatchLine = new StackPanel { Orientation = Orientation.Horizontal, Height = 34, Margin = new Thickness(0, 5, 0, 5) };
            void Swatch(string label, string key, string chosen, string shown, Action<AppEntry, string> apply)
            {
                var caption = TextLine(label, 12, TextSecondary); caption.VerticalAlignment = VerticalAlignment.Center;
                caption.Margin = new Thickness(swatchLine.Children.Count == 0 ? 0 : 20, 0, 8, 0);
                var swatch = ColorSwatch(entry.Name, Loc.T("低峰", "off-peak ") + label, chosen.Length > 0 ? chosen : shown, chosen.Length == 0,
                    value => Change(s => apply(s.Entry(entry.InstanceId)!, value)), owner: entry.InstanceId);
                swatch.VerticalAlignment = VerticalAlignment.Center;
                AutomationProperties.SetAutomationId(swatch, "offpeak-" + key + "-" + id);
                swatchLine.Children.Add(caption); swatchLine.Children.Add(swatch);
            }
            Swatch(Loc.T("主题", "Theme"), "theme", entry.OffPeakColor, entry.ThemeColor.Length > 0 ? entry.ThemeColor : PanelTheme.AppDefault(entry.QuotaSource), (e, v) => e.OffPeakColor = v);
            Swatch(Loc.T("预警", "Warning"), "warning", entry.OffPeakWarningColor, entry.WarningColor.Length > 0 ? entry.WarningColor : PanelTheme.WarningDefault, (e, v) => e.OffPeakWarningColor = v);
            Swatch(Loc.T("告警", "Critical"), "critical", entry.OffPeakCriticalColor, entry.CriticalColor.Length > 0 ? entry.CriticalColor : PanelTheme.CriticalDefault, (e, v) => e.OffPeakCriticalColor = v);
            Line(Loc.T("低峰颜色", "Off-peak colors"), swatchLine);
        }
        return grid;
    }
}
