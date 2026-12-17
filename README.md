# BrimDeck-Dock

**简体中文** · [English](#english)

BrimDeck-Dock = [BrimDeck](https://github.com/hydrogen2289/BrimDeck)（Windows 11 顶部灵动岛 / 刘海，基础代码已同步至上游 [v1.4.2](https://github.com/MoFeng2223/BrimDeck/releases/tag/v1.4.2)）+ 底部 **Dock**（玻璃任务栏）。

Dock 功能的设计与行为参考 [PixelPerch](https://github.com/Rover1218/PixelPerch) 的 Dock（`src/taskbar/`），在本项目中以 C# / WPF 重新实现，未复制其 Rust 代码。Dock 的外观直接复用 BrimDeck 刘海的主题系统（同一套面板主题、圆角、描边与动画），所以顶部刘海和底部 Dock 是同一个风格，换主题时两者一起变。

> 截图：待补充（欢迎 PR）。

## Dock 功能

- 底部居中、宽度随内容自适应的 Dock；默认与 Windows 任务栏**共存**，也可在设置中开启**隐藏系统任务栏**，让 Dock 成为底部任务栏（自动隐藏释放空间、marker 文件与**看门狗进程**保证崩溃后任务栏也能恢复）
- **AppBar 让位**：Dock 显示且不自动隐藏时注册为 Windows AppBar（`SHAppBarMessage`），把底部「厚度 + 2×间隙」整条留给 Dock，最大化和贴边窗口自动停在 Dock 上沿、随 Dock 收起/隐藏恢复（对齐 PixelPerch 的 appbar/workarea）
- 两种形态：**刘海式**（贴屏幕底边、带肩部曲线，与顶部刘海呼应，默认）和**浮岛式**（悬浮圆角胶囊）
- **独立透明度与真 Acrylic**：Dock 的透明度可单独调节（0–100%），与顶部面板互不影响；Windows 11 22H2+ 上使用 DWM 系统背景（`DWMSBT_TRANSIENTWINDOW`）做真实亚克力模糊，窗口即玻璃本身、由 DWM 圆角裁切，图标与文字保持清晰；旧系统自动回退半透分层窗口；另可开启**只留图标（无背景）**，去掉底板与阴影，只让图标浮在桌面上
- **Win+1…9** 按 Dock 顺序切换应用（Shift 新开窗口；低级键盘钩子，优先于系统任务栏）
- **通知角标**：应用的未读通知数显示在图标右上角，应用被切到前台后清零
- **文件拖放**：文件拖到应用上用它打开，程序或快捷方式拖到空白处即固定
- **窗口预览（DWM Peek）**：悬停在运行中的应用约 0.8 秒，弹出实时缩略图（可点击激活、关闭）
- **托盘图标托管**：Windows 托盘溢出区的图标显示在 Dock 上，点击直接透传给原程序（Win11 可见托盘由系统 XAML 自绘，无法接管，此项托管溢出区）
- **快速设置按钮**：点击打开 Windows 快速设置面板（Win+A）
- **状态区按钮**（对齐 PixelPerch 1.3.0，可在设置中分别开关）：时钟左侧依次为**键盘语言**（如 ZHO / CN，安装多种布局时才显示，点击列出并切换布局）、**网络**（Wi-Fi / 有线 / 未连接，点击切换实时网速 ↓/↑）、**音量**（扬声器与声波，静音打叉；点击打开快速设置，滚轮调音量，另有"滚轮在任意处调音量"）、**电池**（电量条与百分比，充电时变色；仅带电池的电脑显示），最右端可选的**显示桌面条**（Win+D）
- **应用右键菜单（完整跳转列表）**：固定/取消固定、关闭窗口/全部关闭、**结束任务**，以及应用完整 Jump List（对齐 PixelPerch）：解析 `CustomDestinations` / `AutomaticDestinations` 得到 **Pinned、Tasks、应用自定义类别、最近、常用**，通过 ShellLink 上下文菜单、PIDL 或 UWP 应用激活管理器打开（同一 AppID 的 CRC-64 哈希与 DestList 解析在核心库带测试）
- 右键"开始"按钮打开 Windows 快捷链接菜单（Win+X）；空白处右键菜单：任务管理器、Windows 设置、"隐藏 Windows 任务栏"勾选项、Dock 设置、自动隐藏、隐藏 Dock、退出 BrimDeck
- 搜索按钮可切换：搜索面板已打开时再点一次即关闭
- 固定应用在前、运行中的应用随后，按应用分组；首次启用自动导入 Windows 任务栏的固定应用
- 运行指示点：运行中为短点，前台应用为主题强调色的长点
- 点击：未运行则启动；单窗口切换激活/最小化；多窗口弹出选择菜单；中键新开窗口
- **弹簧动画手感**：格子增减时 Dock 宽度以弹簧曲线伸缩并保持居中；悬停放大时高亮块与角标跟着图标联动，玻璃底板上涌 10 DIP（PixelPerch `SWELL`）；点击启动/切换应用时高亮闪一下强调色（`0x60` 透明度淡出）
- 自动隐藏：关闭 / 有最大化窗口时 / 始终；收起后留 2px 边条，推住边缘 120ms 唤出
- 拖动重排固定应用（顺序持久化）
- 可选的开始按钮、搜索按钮与时钟（分别触发 Win / Win+S / Win+N）
- 设置页（设置 → Dock）：启用开关、形态、自动隐藏、厚度、透明度、悬停放大、隐藏系统任务栏、按钮显隐、状态区开关、托盘图标、固定应用管理；Dock 默认关闭，不影响原有用户

暂未实现（PixelPerch 原版有、本项目后续可加）：麦克风指示器、Dock 停靠在上/左/右、每显示器 Dock、DWM 窗口预览超过 4 个窗口的并排与提示气泡。托盘图标托管在共存架构下以"溢出区图标"实现（PixelPerch 作为完全替代可拦截 Shell_NotifyIcon 消息，共存的 Dock 收不到）。

## 来源与致谢（重要）

本项目是两个开源项目的组合，特此说明来源：

| 部分 | 来源 | 许可证 |
| --- | --- | --- |
| 灵动岛 / 刘海本体、主题、设置等全部基础代码 | [BrimDeck](https://github.com/hydrogen2289/BrimDeck)（上游原项目 [MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck)） | Apache License 2.0，见 [LICENSE](LICENSE) |
| Dock 的功能设计与交互行为 | [PixelPerch](https://github.com/Rover1218/PixelPerch) by Rover1218，以 C# 重新实现 | MIT，版权声明见 [NOTICE](NOTICE) |

原 BrimDeck 的说明文档保留为 [README.BrimDeck.zh-CN.md](README.BrimDeck.zh-CN.md) / [README.BrimDeck.md](README.BrimDeck.md)。

## 构建与运行

需要 Windows 11 x64 与 .NET 10 SDK：

```powershell
dotnet build BrimDeck.sln -c Release
dotnet run --project src/BrimDeck -c Release
```

启动后在 设置 → Dock 中启用 Dock。设置保存在 `%LocalAppData%\BrimDeck\settings.json`。

> 已在 Windows 11 + .NET 10.0.405 下编译验证：`dotnet build BrimDeck.sln -c Release` 通过（0 警告、0 错误），完整测试 2446 项全部通过（含 Dock 用例）。

## 许可证

Apache License 2.0（见 [LICENSE](LICENSE)）。Dock 设计来源 PixelPerch 的 MIT 版权声明见 [NOTICE](NOTICE)。

---

<a id="english"></a>

# BrimDeck-Dock (English)

BrimDeck-Dock = [BrimDeck](https://github.com/hydrogen2289/BrimDeck) (a Windows 11 dynamic island / notch at the top of the screen, base synced to upstream [v1.4.2](https://github.com/MoFeng2223/BrimDeck/releases/tag/v1.4.2)) + a bottom **Dock** (glass taskbar).

The Dock's design and behaviour follow the Dock in [PixelPerch](https://github.com/Rover1218/PixelPerch) (`src/taskbar/`), reimplemented here in C# / WPF — no Rust code was copied. The Dock reuses BrimDeck's notch theme system (same panel themes, corner radii, rim and animations), so the top notch and the bottom Dock share one visual language and change theme together.

> Screenshots: TODO (PRs welcome).

## Dock features

- Bottom-centred, content-fitted dock that **coexists** with the Windows taskbar by default, or can **hide the system taskbar** (auto-hide frees the strip, a marker file and a **watchdog process** restore it even after a crash) so the dock becomes the bottom bar
- **AppBar reservation**: while shown and not auto-hiding, the dock registers as a Windows AppBar (`SHAppBarMessage`) and keeps its whole strip (thickness + 2× gap) out of the work area; maximized and snapped windows stop at its top edge and follow when it tucks or hides (PixelPerch's appbar/workarea)
- Two shapes: **notch** (flush with the bottom edge, curved shoulders echoing the top notch; default) and **island** (floating rounded pill)
- **Independent transparency with real acrylic**: the dock's transparency is adjustable on its own (0–100%), separate from the top panel; on Windows 11 22H2+ a DWM system backdrop (`DWMSBT_TRANSIENTWINDOW`) blurs what lies behind the glass, and the window is the glass itself with DWM-rounded corners; older systems fall back to the layered translucent window; an **Icons only (no background)** option removes the panel, rim and shadow altogether, leaving just the icons over the desktop
- **Win+1…9** switches applications in dock order (Shift opens a new window; a low-level hook, ahead of the taskbar's own)
- **Notice badges**: an application's unread notice count sits on its icon and clears once it is in front
- **File drop**: files dropped on an application open with it; a program or shortcut dropped beside the apps is pinned
- **Window previews (DWM peek)**: resting on a running application for ~0.8 s shows live thumbnails, each clickable to activate or close
- **Tray icons**: the icons overflowed from Windows' own tray are hosted on the dock, clicks passed straight through (Windows 11 draws the visible tray itself in XAML, so the overflowed ones are hosted)
- **Quick settings button**: opens Windows' quick settings (Win+A)
- **Status buttons** (following PixelPerch 1.3.0, each optional in settings): left of the clock sit the **keyboard language** (ZHO / CN, shown only with more than one layout installed; clicking lists and switches layouts), **network** (Wi-Fi / wired / not connected; clicking toggles a live speed readout ↓/↑), **volume** (speaker with waves, crossed out when muted; clicking opens quick settings, the wheel turns the volume, plus a "wheel turns volume anywhere" option) and **battery** (fill and percentage, accent while charging; only on a machine with a battery); an optional **show-desktop strip** (Win+D) ends the dock
- **Application context menu (full jump list)**: pin/unpin, close window(s), **End task**, and the application's complete Jump List (as PixelPerch): `CustomDestinations` / `AutomaticDestinations` are parsed for **Pinned, Tasks, custom categories, Recent and Frequent**, opened through the shell link's context menu, a PIDL or the UWP activation manager (the AppID CRC-64 hash and DestList parser live in Core with tests)
- Right-clicking Start opens Windows' Quick Link menu (Win+X); the empty-area menu offers Task Manager, Windows Settings, a "Hide Windows taskbar" check, Dock settings, auto-hide, hiding the dock and quitting BrimDeck
- Search toggles: pressing the search button while Search is open closes it again
- Pinned apps first, running apps after, grouped by app; first enable imports your Windows taskbar pins
- Running indicators: short pill when running, longer accent-coloured pill for the foreground app
- Click to launch / activate / minimize; multi-window apps open a chooser; middle-click opens a new window
- **Springy feel**: the dock's width springs to fit when cells come and go, staying centred; while an icon is hovered the highlight and badge follow its growth and the glass swells upward by 10 DIP (PixelPerch's `SWELL`); launching or switching to an app flashes its highlight in the accent (`0x60` alpha fading out)
- Auto-hide: off / when a window is maximized / always; tucked state leaves a 2px edge strip, push for 120 ms to reveal
- Drag to reorder pinned apps (persisted)
- Optional Start, Search and clock buttons (Win / Win+S / Win+N)
- Settings page (Settings → Dock): enable, shape, auto-hide, thickness, transparency, magnification, hide-system-taskbar, buttons, status buttons, tray icons, pinned-app management. The Dock is off by default

Not yet implemented (present in PixelPerch, possible future work): the microphone indicator, docks at the top/left/right, per-monitor docks, peek rows beyond four windows and its tips. Tray hosting is implemented as the overflowed icons (PixelPerch, as the full replacement, intercepts Shell_NotifyIcon; a coexisting dock cannot).

## Credits (please read)

This project combines two open-source projects:

| Part | Source | License |
| --- | --- | --- |
| Dynamic island / notch, themes, settings and all base code | [BrimDeck](https://github.com/hydrogen2289/BrimDeck) (upstream: [MoFeng2223/BrimDeck](https://github.com/MoFeng2223/BrimDeck)) | Apache License 2.0, see [LICENSE](LICENSE) |
| Dock feature design and interaction behaviour | [PixelPerch](https://github.com/Rover1218/PixelPerch) by Rover1218, reimplemented in C# | MIT, copyright notice in [NOTICE](NOTICE) |

The original BrimDeck readmes are kept as [README.BrimDeck.md](README.BrimDeck.md) / [README.BrimDeck.zh-CN.md](README.BrimDeck.zh-CN.md).

## Build & run

Requires Windows 11 x64 and the .NET 10 SDK:

```powershell
dotnet build BrimDeck.sln -c Release
dotnet run --project src/BrimDeck -c Release
```

Then enable the Dock under Settings → Dock. Settings live in `%LocalAppData%\BrimDeck\settings.json`.

> Verified on Windows 11 + .NET 10.0.405: `dotnet build BrimDeck.sln -c Release` succeeds (0 warnings, 0 errors) and the full test runner passes all 2,435 checks, including the Dock checks.

## License

Apache License 2.0 (see [LICENSE](LICENSE)). The MIT copyright notice for the PixelPerch-derived Dock design is in [NOTICE](NOTICE).
