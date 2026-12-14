# BrimDeck-Dock

**简体中文** · [English](#english)

BrimDeck-Dock = [BrimDeck](https://github.com/hydrogen2289/BrimDeck)（Windows 11 顶部灵动岛 / 刘海）+ 底部 **Dock**（玻璃任务栏）。

Dock 功能的设计与行为参考 [PixelPerch](https://github.com/Rover1218/PixelPerch) 的 Dock（`src/taskbar/`），在本项目中以 C# / WPF 重新实现，未复制其 Rust 代码。Dock 的外观直接复用 BrimDeck 刘海的主题系统（同一套面板主题、圆角、描边与动画），所以顶部刘海和底部 Dock 是同一个风格，换主题时两者一起变。

> 截图：待补充（欢迎 PR）。

## Dock 功能

- 底部居中、宽度随内容自适应的 Dock，与 Windows 任务栏**共存**（不隐藏系统任务栏、不接管托盘区）
- 两种形态：**刘海式**（贴屏幕底边、带肩部曲线，与顶部刘海呼应，默认）和**浮岛式**（悬浮圆角胶囊）
- 固定应用在前、运行中的应用随后，按应用分组；首次启用自动导入 Windows 任务栏的固定应用
- 运行指示点：运行中为短点，前台应用为主题强调色的长点
- 点击：未运行则启动；单窗口切换激活/最小化；多窗口弹出选择菜单；中键新开窗口
- 悬停放大（最高 +35%，余弦平方衰减，图标原地放大、格子不散开，可关闭）
- 自动隐藏：关闭 / 有最大化窗口时 / 始终；收起后留 2px 边条，推住边缘 120ms 唤出
- 右键菜单：固定/取消固定、关闭窗口/全部关闭；空白处菜单：Dock 设置、自动隐藏开关、隐藏 Dock
- 拖动重排固定应用（顺序持久化）
- 可选的开始按钮、搜索按钮与时钟（分别触发 Win / Win+S / Win+N）
- 设置页（设置 → Dock）：启用开关、形态、自动隐藏、厚度、放大、按钮显隐、固定应用管理；Dock 默认关闭，不影响原有用户

暂未实现（PixelPerch 原版有、本项目后续可加）：托盘区接管、隐藏 Windows 任务栏的完全替代模式、DWM 窗口预览、多显示器 Dock、Win+1…9、通知角标、文件拖放打开/固定。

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

> 说明：Dock 代码在 Linux 环境下编写，尚未在 Windows 上编译验证；首次在 Windows 构建如遇问题，欢迎提 issue / PR。

## 许可证

Apache License 2.0（见 [LICENSE](LICENSE)）。Dock 设计来源 PixelPerch 的 MIT 版权声明见 [NOTICE](NOTICE)。

---

<a id="english"></a>

# BrimDeck-Dock (English)

BrimDeck-Dock = [BrimDeck](https://github.com/hydrogen2289/BrimDeck) (a Windows 11 dynamic island / notch at the top of the screen) + a bottom **Dock** (glass taskbar).

The Dock's design and behaviour follow the Dock in [PixelPerch](https://github.com/Rover1218/PixelPerch) (`src/taskbar/`), reimplemented here in C# / WPF — no Rust code was copied. The Dock reuses BrimDeck's notch theme system (same panel themes, corner radii, rim and animations), so the top notch and the bottom Dock share one visual language and change theme together.

> Screenshots: TODO (PRs welcome).

## Dock features

- Bottom-centred, content-fitted dock that **coexists** with the Windows taskbar (it does not hide Explorer's taskbar or host the tray)
- Two shapes: **notch** (flush with the bottom edge, curved shoulders echoing the top notch; default) and **island** (floating rounded pill)
- Pinned apps first, running apps after, grouped by app; first enable imports your Windows taskbar pins
- Running indicators: short pill when running, longer accent-coloured pill for the foreground app
- Click to launch / activate / minimize; multi-window apps open a chooser; middle-click opens a new window
- Hover magnification (up to +35%, cosine-squared falloff, icons grow in place; can be turned off)
- Auto-hide: off / when a window is maximized / always; tucked state leaves a 2px edge strip, push for 120 ms to reveal
- Context menus: pin/unpin, close window(s); empty-area menu for Dock settings, auto-hide and hiding the dock
- Drag to reorder pinned apps (persisted)
- Optional Start, Search and clock buttons (Win / Win+S / Win+N)
- Settings page (Settings → Dock): enable, shape, auto-hide, thickness, magnification, buttons, pinned-app management. The Dock is off by default

Not yet implemented (present in PixelPerch, possible future work): tray hosting, full taskbar replacement, DWM window previews, per-monitor docks, Win+1…9, notification badges, file drop.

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

> Note: the Dock code was written on Linux and has not yet been compile-verified on Windows; issues/PRs from a first Windows build are welcome.

## License

Apache License 2.0 (see [LICENSE](LICENSE)). The MIT copyright notice for the PixelPerch-derived Dock design is in [NOTICE](NOTICE).
