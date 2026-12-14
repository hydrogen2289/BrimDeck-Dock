using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using BrimDeck.Core;
using BrimDeck.Native;

namespace BrimDeck;

// The dock's settings: whether it shows, its shape and auto-hide, its thickness and magnification, the Start,
// Search and clock cells at its ends, and the pinned applications (also pinned, unpinned and reordered on the
// dock itself). The dock belongs to the whole app, not to a profile, so these choices are shared by every profile.
public sealed partial class SettingsWindow
{
    internal const int DockSettingsPage = 19;

    private void DockSettings()
    {
        SectionTitle(Loc.T("程序坞", "Dock"));
        var thickness = SliderRow(Loc.T("厚度", "Thickness"), S.DockThickness,
            DockMetrics.ThicknessMin, DockMetrics.ThicknessMax, 2, "DIP",
            value => Change(s => s.DockThickness = value));
        thickness.IsEnabled = S.DockEnabled;
        Group(Toggle(Loc.T("显示程序坞", "Show the dock"), S.DockEnabled,
                value => { Change(s => s.DockEnabled = value); ShowPage(DockSettingsPage); },
                help: Loc.T("在主显示器底部居中显示固定与正在运行的应用，与 Windows 任务栏并存，不会隐藏任务栏或占用工作区。首次开启时，会导入任务栏上固定的应用。",
                    "Shows pinned and running applications centred at the bottom of the primary display, beside the Windows taskbar: it neither hides the taskbar nor reserves work area. The first time it is switched on, the applications pinned to the taskbar are imported.")),
            DockSegment(Loc.T("形状", "Shape"),
                [(DockShape.Notch, Loc.T("刘海", "Notch")), (DockShape.Island, Loc.T("悬浮岛", "Island"))],
                S.DockShape, value => Change(s => s.DockShape = value)),
            DockSegment(Loc.T("自动隐藏", "Auto-hide"),
                [(DockAutoHide.Off, Loc.T("关闭", "Off")),
                 (DockAutoHide.Maximized, Loc.T("窗口最大化时", "When maximized")),
                 (DockAutoHide.Always, Loc.T("始终", "Always"))],
                S.DockAutoHide, value => Change(s => s.DockAutoHide = value)),
            thickness,
            Toggle(Loc.T("悬停放大", "Magnify on hover"), S.DockMagnify,
                value => Change(s => s.DockMagnify = value), enabled: S.DockEnabled,
                help: Loc.T("指针下的图标放大，邻近的图标依次变小；图标原地放大，位置不会移动。",
                    "The icon under the pointer grows and its neighbours grow less, in place, so nothing moves under the pointer.")));

        SectionTitle(Loc.T("两端", "Ends"));
        Group(Toggle(Loc.T("开始按钮", "Start button"), S.DockShowStart,
                value => Change(s => s.DockShowStart = value), enabled: S.DockEnabled),
            Toggle(Loc.T("搜索按钮", "Search button"), S.DockShowSearch,
                value => Change(s => s.DockShowSearch = value), enabled: S.DockEnabled),
            Toggle(Loc.T("时钟", "Clock"), S.DockShowClock,
                value => Change(s => s.DockShowClock = value), enabled: S.DockEnabled,
                help: Loc.T("点击时钟打开通知中心与日历。", "Clicking the clock opens the notification centre and calendar.")));

        SectionTitle(Loc.T("固定应用", "Pinned applications"),
            help: () => Loc.T("在程序坞上右键应用可以固定或取消固定，拖动固定的图标可以调整顺序。",
                "Right-click an application on the dock to pin or unpin it, and drag a pinned icon to reorder it."));
        var rows = new List<FrameworkElement>
        {
            Row(Loc.T("已固定", "Pinned"),
                TextLine(Loc.T($"{S.DockPinnedApps.Count} 个", $"{S.DockPinnedApps.Count}"), 13, TextSecondary))
        };
        foreach (var target in S.DockPinnedApps)
        {
            string pinned = target;
            string name = DockWindows.DescribePinned(pinned).Name;
            if (name.Length == 0) name = pinned;
            rows.Add(Row(name, ActionButton(Loc.T("移除", "Remove"), () =>
            {
                Change(s => s.DockPinnedApps.RemoveAll(
                    entry => string.Equals(entry, pinned, StringComparison.OrdinalIgnoreCase)));
                ShowPage(DockSettingsPage);
            })));
        }
        rows.Add(Row(Loc.T("从任务栏导入", "Import from the taskbar"),
            ActionButton(Loc.T("导入", "Import"), () =>
            {
                Change(s =>
                {
                    foreach (var seed in DockWindows.SeedPins())
                        if (!s.DockPinnedApps.Contains(seed, StringComparer.OrdinalIgnoreCase))
                            s.DockPinnedApps.Add(seed);
                    s.DockPinsSeeded = true;
                });
                ShowPage(DockSettingsPage);
            }),
            help: () => Loc.T("把固定在 Windows 任务栏上的应用加入程序坞，已有的不会重复加入。",
                "Adds the applications pinned to the Windows taskbar to the dock, without duplicating ones already there.")));
        if (S.DockPinnedApps.Count > 0)
            rows.Add(Row(Loc.T("清空固定应用", "Clear pinned applications"),
                ActionButton(Loc.T("清空", "Clear"), () =>
                {
                    Change(s => s.DockPinnedApps = []);
                    ShowPage(DockSettingsPage);
                })));
        Group([.. rows]);
    }

    // A segmented choice in the settings' own style, as the other pages build theirs.
    private FrameworkElement DockSegment<T>(string title, (T Value, string Label)[] options, T selected, Action<T> change)
        where T : notnull
    {
        var choices = new UniformGrid { Columns = options.Length, Width = options.Length * 120 };
        foreach (var (value, label) in options)
        {
            var choice = new RadioButton
            {
                Style = (Style)FindResource("SettingsSegment"), Content = label,
                IsChecked = EqualityComparer<T>.Default.Equals(selected, value),
                GroupName = "Dock" + title, IsEnabled = S.DockEnabled
            };
            AutomationProperties.SetName(choice, title + " · " + label);
            var chosen = value;
            choice.Checked += (_, _) => change(chosen);
            choices.Children.Add(choice);
        }
        return Row(title, SegmentBorder(choices));
    }
}
