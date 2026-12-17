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
    internal const int DockSettingsPage = 25;

    private void DockSettings()
    {
        SectionTitle(Loc.T("程序坞", "Dock"));
        var thickness = SliderRow(Loc.T("厚度", "Thickness"), S.DockThickness,
            DockMetrics.ThicknessMin, DockMetrics.ThicknessMax, 2, "DIP",
            value => Change(s => s.DockThickness = value));
        thickness.IsEnabled = S.DockEnabled;
        var transparency = SliderRow(Loc.T("透明度", "Transparency"), S.DockTransparency,
            0, DeckSettings.MaxDockTransparency, 1, "%",
            value => Change(s => s.DockTransparency = (int)Math.Round(value)));
        transparency.IsEnabled = S.DockEnabled && !S.DockIconOnly;
        Group(Toggle(Loc.T("显示程序坞", "Show the dock"), S.DockEnabled,
                value => { Change(s => s.DockEnabled = value); ShowPage(DockSettingsPage); },
                help: Loc.T("在主显示器底部居中显示固定与正在运行的应用。首次开启时，会导入任务栏上固定的应用；可另行选择隐藏 Windows 系统任务栏。",
                    "Shows pinned and running applications centred at the bottom of the primary display. The first time it is switched on, the applications pinned to the taskbar are imported; hiding the Windows taskbar is a separate option below.")),
            DockSegment(Loc.T("形状", "Shape"),
                [(DockShape.Notch, Loc.T("刘海", "Notch")), (DockShape.Island, Loc.T("悬浮岛", "Island"))],
                S.DockShape, value => Change(s => s.DockShape = value)),
            DockSegment(Loc.T("自动隐藏", "Auto-hide"),
                [(DockAutoHide.Off, Loc.T("关闭", "Off")),
                 (DockAutoHide.Maximized, Loc.T("窗口最大化时", "When maximized")),
                 (DockAutoHide.Always, Loc.T("始终", "Always"))],
                S.DockAutoHide, value => Change(s => s.DockAutoHide = value)),
            thickness,
            transparency,
            Toggle(Loc.T("只留图标（无背景）", "Icons only (no background)"), S.DockIconOnly,
                value => { Change(s => s.DockIconOnly = value); ShowPage(DockSettingsPage); }, enabled: S.DockEnabled,
                help: Loc.T("去掉程序坞的玻璃底板、描边与阴影，只保留图标和文字浮在桌面上；空白处可点穿，悬停高亮与运行指示点保留。此模式下不使用亚克力模糊。",
                    "Removes the dock's glass panel, rim and shadow, leaving only its icons and text over the desktop; empty space lets clicks through and hover highlights and running pills stay. Acrylic is not used in this mode.")),
            Toggle(Loc.T("悬停放大", "Magnify on hover"), S.DockMagnify,
                value => Change(s => s.DockMagnify = value), enabled: S.DockEnabled,
                help: Loc.T("指针下的图标放大，邻近的图标依次变小；图标原地放大，位置不会移动。",
                    "The icon under the pointer grows and its neighbours grow less, in place, so nothing moves under the pointer.")),
            Toggle(Loc.T("隐藏系统任务栏", "Hide the system taskbar"), S.DockHideSystemTaskbar,
                value => Change(s => s.DockHideSystemTaskbar = value), enabled: S.DockEnabled,
                help: Loc.T("开启后隐藏 Windows 任务栏，让程序坞成为底部的任务栏；关闭或退出 BrimDeck 时自动恢复。开始菜单、搜索与通知中心仍可用 Dock 两端按钮或 Win 键打开。",
                    "Hides the Windows taskbar so the dock becomes the bottom bar; it is restored when the dock is switched off or BrimDeck exits. Start, Search and the notification centre remain available through the dock's end buttons or the Win key.")));

        SectionTitle(Loc.T("两端", "Ends"));
        Group(Toggle(Loc.T("开始按钮", "Start button"), S.DockShowStart,
                value => Change(s => s.DockShowStart = value), enabled: S.DockEnabled),
            Toggle(Loc.T("搜索按钮", "Search button"), S.DockShowSearch,
                value => Change(s => s.DockShowSearch = value), enabled: S.DockEnabled),
            Toggle(Loc.T("时钟", "Clock"), S.DockShowClock,
                value => Change(s => s.DockShowClock = value), enabled: S.DockEnabled,
                help: Loc.T("点击时钟打开通知中心与日历。", "Clicking the clock opens the notification centre and calendar.")),
            Toggle(Loc.T("快速设置按钮", "Quick settings button"), S.DockShowQuick,
                value => Change(s => s.DockShowQuick = value), enabled: S.DockEnabled,
                help: Loc.T("点击打开 Windows 的快速设置面板（网络、电池、音量）。", "Clicking opens Windows' quick settings (network, battery, volume).")),
            Toggle(Loc.T("托盘图标", "Tray icons"), S.DockShowTray,
                value => Change(s => s.DockShowTray = value), enabled: S.DockEnabled,
                help: Loc.T("把 Windows 托盘溢出区的图标显示在程序坞上，点击直接操作原程序。Windows 11 的可见托盘由系统自绘，无法接管；此项托管溢出区的图标。",
                    "Shows the icons overflowed from Windows' own tray on the dock, clicked straight through to their applications. Windows 11 draws the visible tray itself, so this hosts the overflowed ones.")));

        SectionTitle(Loc.T("状态区", "Status buttons"),
            help: () => Loc.T("时钟左侧的一排小按钮，和 PixelPerch 的程序坞一样：键盘语言、网络、音量、电池，以及最右端的显示桌面条。没有对应硬件的按钮不会出现（例如没有电池的台式机）。",
                "The row of small buttons left of the clock, as on PixelPerch's dock: keyboard language, network, sound, battery and the show-desktop strip at the very end. A button whose hardware is absent (battery on a desktop) stays hidden."));
        Group(Toggle(Loc.T("键盘语言", "Keyboard language"), S.DockShowLang,
                value => Change(s => s.DockShowLang = value), enabled: S.DockEnabled,
                help: Loc.T("显示当前键盘布局的语言与地区（如 ZHO / CN），安装了多种布局时才出现；点击列出布局并切换。",
                    "Shows the language and region of the current keyboard layout (ZHO / CN), only when more than one layout is installed; clicking lists the layouts and switches.")),
            Toggle(Loc.T("网络", "Network"), S.DockShowNet,
                value => Change(s => s.DockShowNet = value), enabled: S.DockEnabled,
                help: Loc.T("显示网络图标（Wi-Fi、有线或未连接）；点击切换实时网速（下行、上行）。",
                    "Shows the network glyph (Wi-Fi, wired or not connected); clicking toggles a live speed readout each way.")),
            Toggle(Loc.T("音量", "Volume"), S.DockShowSound,
                value => Change(s => s.DockShowSound = value), enabled: S.DockEnabled,
                help: Loc.T("显示扬声器与当前音量（静音时打叉）；点击打开 Windows 快速设置，滚轮在图标上调音量。",
                    "Shows the speaker and the current volume (crossed out when muted); clicking opens Windows' quick settings, the wheel over it turns the volume.")),
            Toggle(Loc.T("滚轮在任意处调音量", "Wheel turns volume anywhere"), S.DockWheelVolume,
                value => Change(s => s.DockWheelVolume = value), enabled: S.DockEnabled,
                help: Loc.T("开启后，鼠标停在程序坞的任意位置滚动滚轮都会调整系统音量，而不只在音量图标上。",
                    "When on, the mouse wheel anywhere over the dock turns the system volume, not only over the speaker.")),
            Toggle(Loc.T("电池", "Battery"), S.DockShowBattery,
                value => Change(s => s.DockShowBattery = value), enabled: S.DockEnabled,
                help: Loc.T("显示电池电量与充电状态（充电时电量条变色），点击打开 Windows 快速设置。仅在带电池的电脑上出现。",
                    "Shows the battery's charge and whether it is charging (the fill turns accent while charging); clicking opens Windows' quick settings. Only on a machine with a battery.")),
            Toggle(Loc.T("显示桌面条", "Show-desktop strip"), S.DockShowDesktop,
                value => Change(s => s.DockShowDesktop = value), enabled: S.DockEnabled,
                help: Loc.T("在程序坞最右端显示一条细竖条，点击显示桌面（Win+D）。",
                    "A thin strip at the very end of the dock: clicking it shows the desktop (Win+D).")));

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
