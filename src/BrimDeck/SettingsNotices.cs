using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// The two "通知" pages. General ("通用", NoticesSettingsPage), in this order: the collapsed widget of unread notices and agent
// sessions, how the two levels look, 闪动 (level 2) and 常驻 (level 3) (level 1 is BrimDeck's own and fixed; the levels themselves
// are fixed, NoticeLevels.Resolve), the sounds' volume, the quiet times and the history (verification codes are on the 邮箱 page); whether notices
// show at all is each profile's notices page switch under 展开外观 ("显示通知"). Apps
// (NoticeAppsSettingsPage, SettingsNotices.Apps.cs): the common apps, always listed, and the other Windows applications set
// apart, each one's island, receive and banner switches, the command-line and WSL sources, and the WSL distributions. An application may have its own looks for the levels, under its row, closed until asked for. Source states
// change while a page is open (access granted, an agent started); their lines follow NoticeCenter.Changed without rebuilding
// the page.
public sealed partial class SettingsWindow
{
    internal const int NoticesSettingsPage = 19, NoticeAppsSettingsPage = 20;
    private readonly List<Action> _noticeStatusLines = [];
    // The applications whose own looks are open under their row.
    private readonly HashSet<string> _noticeAppsOpen = new(StringComparer.Ordinal);

    private static string LevelTitle(NoticeLevel level) => level switch
    {
        NoticeLevel.Plain => Loc.T("轻提示", "Subtle"),
        NoticeLevel.Persistent => Loc.T("常驻", "Stay"),
        _ => Loc.T("闪动", "Flash")
    };

    // A level's group title on the General page: its name and which notices use it.
    private static string LevelHeading(NoticeLevel level) => level switch
    {
        NoticeLevel.Plain => Loc.T("轻提示 · 切歌、剪贴板、配额与设备电量等提示，简短显示后恢复原样", "Subtle · track changes, clipboard, quota and device battery notices, shown briefly"),
        NoticeLevel.Persistent => Loc.T("常驻 · 来电、提醒等需要处理的通知，处理前持续提示", "Stay · calls, reminders and other notices that need handling, shown until handled"),
        _ => Loc.T("闪动 · 新消息等普通通知，提示一次后恢复原样", "Flash · everyday notices such as new messages, shown once")
    };

    private static readonly NoticeLevel[] Levels = [NoticeLevel.Plain, NoticeLevel.Glow, NoticeLevel.Persistent];

    // ----- General -----

    private void NoticesPage()
    {
        var center = _app.Notices;
        _noticeStatusLines.Clear();
        NoticesPageOffRow();
        NoticeStripSection();
        foreach (var level in Levels)
        {
            string sample = Loc.T("发送示例", "Send a sample");
            var test = ActionButton(sample, () => center.SendTest(level));
            AutomationProperties.SetName(test, sample + " " + LevelTitle(level));
            SectionTitle(LevelHeading(level), test);
            Group([.. LevelRows(level, S.NoticeStyles.For(level), change => Change(s => change(s.NoticeStyles.For(level))), level.ToString())]);
        }
        NoticeSoundSection(center);
        NoticeQuietSection(center);
        NoticeHistorySection(center);
        WatchNotices(center);
    }

    // The profile in use shows no notices (neither switch, DeckSettings.NoticesOn): said at the top of the page whose levels decide
    // how they look, with the page of the notices page's switch.
    private void NoticesPageOffRow()
    {
        if (S.NoticesOn) return;
        var note = TextLine(Loc.T("使用这份配置的屏幕不显示通知，可在“展开外观”中开启“显示通知”，或在“收起外观 › 显示内容”中开启“通知”",
            "Screens using this profile show no notices; turn on \"Show notices\" under Expanded view, or \"Notices\" under Collapsed view › Content"), 11.5, TextSecondary);
        Group(Row(Loc.T("当前配置未开启通知", "Notices are off in this profile"), ActionButton(Loc.T("展开外观", "Expanded view"), () => ShowPage(2)), note));
    }

    // No profile shows notices, so none are received: said at the top of the apps page, with the page of the notices page's switch.
    private void NoticesOffRow()
    {
        if (S.NoticesEnabled) return;
        var note = TextLine(Loc.T("可在“展开外观”中开启“显示通知”，或在“收起外观 › 显示内容”中开启“通知”",
            "Turn on \"Show notices\" under Expanded view, or \"Notices\" under Collapsed view › Content"), 11.5, TextSecondary);
        Group(Row(Loc.T("通知未开启", "Notices are off"), ActionButton(Loc.T("展开外观", "Expanded view"), () => ShowPage(2)), note));
    }

    // The collapsed widget of unread notices and agent sessions: switched on for the notch and the capsule under 收起外观 › 显示内容,
    // set here. Stacking the two as one group needs the sessions shown. Last, whether hovering a notice leaves the panel closed
    // (DeckSettings.NoticeHoverStays), which a panel that opens on a click does not need.
    private void NoticeStripSection()
    {
        SectionTitle(Loc.T("收起外观", "Collapsed view"));
        var merge = Toggle(Loc.T("合并为一组", "Stack as one group"), S.NoticeAgentsMerged, value => Change(s => s.NoticeAgentsMerged = value),
            help: Loc.T("Agent 会话与应用图标放在同一组。关闭后分为两组，Agent 在前。", "Puts the agents' sessions and the app icons in one group. Off, two groups, the agents first."));
        merge.IsEnabled = S.NoticeStripAgents;
        Group(Toggle(Loc.T("显示应用图标", "Show app icons"), S.NoticeStripIcons, value => Change(s => s.NoticeStripIcons = value),
                help: Loc.T("在未读数量前显示应用图标，最多 5 个。关闭后显示铃铛。", "Shows up to 5 app icons before the unread count. Off, a bell shows.")),
            Toggle(Loc.T("显示最新一条通知", "Show the newest notice"), S.NoticeStripSummary, value => Change(s => s.NoticeStripSummary = value),
                help: Loc.T("显示最新一条未读通知的发送者和内容。关闭后只显示未读数量。",
                    "Shows the sender and words of the newest unread notice. Off, only the unread count shows.")),
            Toggle(Loc.T("指示条显示未读圆点", "Unread dot on the indicator"), S.NoticeLineDot, value => Change(s => s.NoticeLineDot = value),
                help: Loc.T("有未读通知时，在指示条末端显示一个小圆点。", "Shows a small dot at the end of the indicator while a notice is unread.")),
            Toggle(Loc.T("显示 Agent 会话", "Show agent sessions"), S.NoticeStripAgents, value => { Change(s => s.NoticeStripAgents = value, DeckRefresh.AgentStrip); merge.IsEnabled = value; },
                help: Loc.T("显示 Agent 正在运行、等待处理和刚完成的会话。", "Shows the agents' sessions that are working, waiting for you or just finished.")),
            merge,
            Toggle(Loc.T("有通知时悬停不展开", "No hover expand during a notice"), S.NoticeHoverStays, value => Change(s => s.NoticeHoverStays = value), enabled: !S.ClickToExpand,
                help: Loc.T("仅在悬停展开时生效。有通知时，鼠标移到刘海或胶囊上不会展开面板，可以直接点击上面的“打开”按钮打开应用。通知消失后恢复悬停展开。",
                    "Works only when the panel opens on hover. While a notice shows, hovering the notch or capsule does not open the panel, so its \"Open\" button can be clicked to open the app. Hovering opens the panel again once the notice is gone.")));
    }

    // The General page's rows of one level's look (style): the motion, the optional backlight & its color, how long level 1/2
    // stays or level 3's longest stay (the same for every application), and the sound for levels 2 and 3. edit saves a change
    // to the look; the rows stay as they are, so the control just used keeps its place and focus. name tells the rows of the
    // levels apart for screen readers and the segment groups.
    private List<FrameworkElement> LevelRows(NoticeLevel level, NoticeStyle style, Action<Action<NoticeStyle>> edit, string name)
    {
        if (level == NoticeLevel.Plain)
        {
            var chosenMotion = style.EffectiveMotion == NoticeShapeMotion.Rebound ? NoticeShapeMotion.Rebound : NoticeShapeMotion.None;
            return
            [
                NoticeChoice<NoticeShapeMotion>(Loc.T("形态", "Motion"), "NoticeMotion" + name, chosenMotion,
                    [(NoticeShapeMotion.None, Loc.T("无", "None")), (NoticeShapeMotion.Rebound, Loc.T("回弹", "Rebound"))],
                    value => edit(s => { s.Motion = value; s.Liquid = false; s.Light = false; }), Loc.IsEnglish ? 180 : 150),
                StepsRow(Loc.T("停留时间", "Shown for"), style.Seconds, NoticeStyle.SecondsSteps, Loc.T(" 秒", " s"), value => edit(s => s.Seconds = value))
            ];
        }

        bool stay = level == NoticeLevel.Persistent;
        var colors = LightRow(style, edit, name);
        var (motion, glow) = MotionAndGlow(level, style, edit, Loc.T("形态", "Motion"), "NoticeMotion" + name, LevelTitle(level) + " · " + Loc.T("辉光", "Glow"),
            colors, Loc.IsEnglish ? 270 : 240);

        var rows = new List<FrameworkElement>
        {
            Row(Loc.T("形态", "Motion"), motion),
            Row(Loc.T("辉光", "Glow"), glow),
            colors
        };
        if (!stay)
            rows.Add(StepsRow(Loc.T("停留时间", "Shown for"), style.Seconds, NoticeStyle.SecondsSteps, Loc.T(" 秒", " s"), value => edit(s => s.Seconds = value)));
        else
            rows.Add(SliderRow(Loc.T("最长停留", "Stays at most"), S.NoticeStaySeconds, DeckSettings.MinNoticeStay, DeckSettings.MaxNoticeStay, 10, Loc.T(" 秒", " s"),
                value => Change(s => s.NoticeStaySeconds = (int)Math.Round(value))));
        rows.Add(SoundRow(level, style, edit, name));
        return rows;
    }


    // A look's motion (none, the liquid, or the rebound) and its backlight's switch, shared by the General page (LevelRows) and the
    // looks of their own (LookForm). A look that stays needs something that plays again (the backlight, the liquid, or the
    // rebound, which shakes): turning the backlight off with no motion turns the liquid on, and choosing no motion with the
    // backlight off turns the backlight on. colors (the backlight's color) shows while the backlight is on. title names the motion's
    // segments and group their radio group; glowName names the switch for screen readers.
    private (Border Motion, CheckBox Glow) MotionAndGlow(NoticeLevel level, NoticeStyle style, Action<Action<NoticeStyle>> edit, string title, string group,
        string glowName, FrameworkElement colors, double width)
    {
        bool stay = level == NoticeLevel.Persistent;
        var current = style.EffectiveMotion;
        (NoticeShapeMotion Value, string Label)[] options =
            [(NoticeShapeMotion.None, Loc.T("无", "None")), (NoticeShapeMotion.Liquid, Loc.T("液态", "Liquid")), (NoticeShapeMotion.Rebound, Loc.T("回弹", "Rebound"))];
        bool light = stay && current == NoticeShapeMotion.None || style.Light;
        colors.Visibility = light ? Visibility.Visible : Visibility.Collapsed;
        CheckBox? glow = null;
        // Set while a control is changed from here, whose own handler then does nothing.
        bool syncing = false;
        var motion = NoticeSegments(title, group, current, options, value =>
        {
            if (syncing) return;
            current = value;
            bool forceLight = stay && value == NoticeShapeMotion.None && glow?.IsChecked != true;
            edit(s => { s.Motion = value; s.Liquid = value == NoticeShapeMotion.Liquid; if (forceLight) s.Light = true; });
            if (!forceLight || glow is null) return;
            syncing = true; glow.IsChecked = true; syncing = false;
            colors.Visibility = Visibility.Visible;
        }, width);
        glow = NoticeToggle(glowName, light, on =>
        {
            if (syncing) return;
            bool forceLiquid = stay && !on && current == NoticeShapeMotion.None;
            edit(s => { s.Light = on; if (forceLiquid) { s.Motion = NoticeShapeMotion.Liquid; s.Liquid = true; } });
            colors.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            if (!forceLiquid || motion.Child is not UniformGrid grid) return;
            current = NoticeShapeMotion.Liquid;
            syncing = true;
            for (int i = 0; i < options.Length && i < grid.Children.Count; i++)
                if (grid.Children[i] is RadioButton button) button.IsChecked = options[i].Value == current;
            syncing = false;
        });
        return (motion, glow);
    }

    // The sound of level 2 (played once) or level 3 (a loop): none, a built-in sound of the level's kind, a file in the sounds
    // folder, or a file to import into it. Choosing one plays it once. The list is read again when it opens, so that a file imported
    // in another row or added to the folder meanwhile shows without rebuilding the page.
    private FrameworkElement SoundRow(NoticeLevel level, NoticeStyle style, Action<Action<NoticeStyle>> edit, string name)
        => Row(Loc.T("提示音", "Sound"), SoundCombo(level, style, edit, Loc.T("提示音", "Sound") + " " + name + " " + LevelTitle(level)));

    // The list of SoundRow alone, for a row laid out elsewhere (the coding agents' moments); label names it for screen readers.
    private ComboBox SoundCombo(NoticeLevel level, NoticeStyle style, Action<Action<NoticeStyle>> edit, string label, double width = 200)
    {
        var center = _app.Notices;
        var kind = NoticeSounds.KindOf(level) ?? NoticeSoundKind.Short;
        string chosen = NoticeSounds.Of(style.Sound, level);
        var choices = new List<(string Sound, string Label)>();
        var combo = new ComboBox { Width = width, Style = (Style)FindResource("SettingsCombo") };
        AutomationProperties.SetName(combo, label);
        bool filling = false;
        int Shown() => Math.Max(0, choices.FindIndex(choice => string.Equals(choice.Sound, chosen, StringComparison.OrdinalIgnoreCase)));
        void Show() { filling = true; combo.SelectedIndex = Shown(); filling = false; }
        void Fill()
        {
            var next = new List<(string Sound, string Label)> { (NoticeSounds.None, Loc.T("无", "None")) };
            next.AddRange(NoticeSounds.BuiltIn.Where(sound => sound.Kind == kind).Select(sound => (sound.Id, sound.Name)));
            // Only the files imported into this group: those of the other group are not offered.
            var files = NoticeSounds.Files(NoticeSounds.GroupFolder(center.SoundFolder, kind));
            next.AddRange(files.Select(file => (NoticeSounds.ForFile(kind, file), file)));
            // A chosen file that has left the folder stays listed, so that the row shows what is saved (the default plays meanwhile).
            if (NoticeSounds.Imported(chosen) is { } gone && !files.Contains(gone.Name, StringComparer.OrdinalIgnoreCase)) next.Add((chosen, gone.Name + Loc.T("（文件不存在）", " (missing)")));
            if (next.SequenceEqual(choices)) return;
            choices.Clear(); choices.AddRange(next);
            var labels = choices.Select(choice => choice.Label).ToList();
            labels.Add(Loc.T("导入文件…", "Import a file…"));
            filling = true; combo.ItemsSource = labels; filling = false;
            Show();
        }
        Fill();
        combo.DropDownOpened += (_, _) => Fill();
        combo.SelectionChanged += async (_, _) =>
        {
            int picked = combo.SelectedIndex;
            if (filling || picked < 0) return;
            if (picked < choices.Count)
            {
                string sound = choices[picked].Sound;
                if (string.Equals(sound, chosen, StringComparison.OrdinalIgnoreCase)) return;
                chosen = sound;
                center.Sounds.Once(sound);
                edit(s => s.Sound = sound);
                return;
            }
            // "Import a file…" is not a choice to keep: the row shows the saved sound again while the file is picked.
            Show();
            if (await ImportSoundAsync(center, kind) is not { } imported) return;
            chosen = imported;
            center.Sounds.Once(imported);
            edit(s => s.Sound = imported);
            Fill();
            Show();
        };
        return combo;
    }

    // Lets the user pick an audio file and copies it into the folder of the group the sound is for; the sound that names the
    // copy, or null when nothing was imported (the status line says why). A file that is in the group's folder already, or was
    // imported into the group before, is not copied again.
    private async Task<string?> ImportSoundAsync(NoticeCenter center, NoticeSoundKind group)
    {
        string kinds = string.Join(';', NoticeSounds.FileExtensions.Select(extension => "*" + extension));
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = Loc.T("导入提示音", "Import a sound"), Filter = Loc.T("音频文件", "Audio files") + $" ({kinds})|{kinds}", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return null;
        string source = dialog.FileName, folder = NoticeSounds.GroupFolder(center.SoundFolder, group);
        try
        {
            long length = new FileInfo(source).Length;
            if (length > NoticeSounds.MaxFileBytes) { SaveStatus(Loc.T("文件超过 50 MB，无法导入。", "The file is larger than 50 MB and cannot be imported."), true); return null; }
            if (!NoticeSounds.FileExtensions.Contains(Path.GetExtension(source).ToLowerInvariant()) || !await NoticeSoundPlayer.PlayableAsync(source))
            {
                SaveStatus(Loc.T("无法播放这个文件。支持 WAV、MP3、M4A、AAC、FLAC、WMA。", "This file cannot be played. WAV, MP3, M4A, AAC, FLAC and WMA are supported."), true);
                return null;
            }
            SaveStatus("");
            string name = NoticeSounds.ImportName(source, []), target = Path.Combine(folder, name);
            bool inFolder = string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase);
            if (inFolder || File.Exists(target) && new FileInfo(target).Length == length) return NoticeSounds.ForFile(group, name);
            Directory.CreateDirectory(folder);
            name = NoticeSounds.ImportName(source, NoticeSounds.Files(folder));
            target = Path.Combine(folder, name);
            await Task.Run(() => File.Copy(source, target));
            return NoticeSounds.ForFile(group, name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveStatus(Loc.T("无法导入这个文件。", "The file could not be imported."), true);
            return null;
        }
    }

    // The sounds' volume, whether Windows applications' notices play them too, and the folder of imported files. Which sound a
    // level plays is chosen with the level's other looks.
    private System.Windows.Threading.DispatcherTimer? _soundTry;
    private void NoticeSoundSection(NoticeCenter center)
    {
        SectionTitle(Loc.T("提示音", "Sounds"), ActionButton(Loc.T("打开文件夹", "Open folder"), () => OpenFolder(center.SoundFolder)),
            () => Loc.T("闪动的提示音播放一次，常驻的提示音循环播放到提示消失。导入的文件按分组保存在这个文件夹的 flash、stay 中，删除文件即可移除。",
                "Flash's sound plays once; Stay's loops until the notice goes. Imported files are kept in this folder, in flash and stay by group; delete a file there to remove it."));
        // The volume is heard once the slider rests: the sound of level 2, or the default while that level has none.
        void Try()
        {
            if (_soundTry is null)
            {
                _soundTry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                _soundTry.Tick += (_, _) =>
                {
                    _soundTry.Stop();
                    center.Sounds.Once(NoticeSounds.Of(S.NoticeStyles.Flash.Sound, NoticeLevel.Glow) is { Length: > 0 } sound ? sound : NoticeSounds.DefaultShort);
                };
            }
            _soundTry.Stop(); _soundTry.Start();
        }
        Group(SliderRow(Loc.T("音量", "Volume"), S.NoticeSoundVolume, 0, 100, 5, "%", value => { Change(s => s.NoticeSoundVolume = (int)Math.Round(value), DeckRefresh.None); Try(); }));
    }

    // A row of segments, as MusicChoice, whose group is named apart from its title: the same title (Effect) shows in several groups
    // of one page.
    private FrameworkElement NoticeChoice<T>(string title, string group, T selected, (T Value, string Label)[] options, Action<T> change, double width, Func<string>? help = null) where T : notnull
        => Row(title, NoticeSegments(title, group, selected, options, change, width), help: help);

    // The segments of NoticeChoice alone, for a row laid out elsewhere (the coding agents' moments).
    private Border NoticeSegments<T>(string title, string group, T selected, (T Value, string Label)[] options, Action<T> change, double width) where T : notnull
    {
        var strip = new UniformGrid { Columns = options.Length, Width = width };
        foreach (var option in options)
        {
            var choice = new RadioButton { Style = (Style)FindResource("SettingsSegment"), Content = option.Label, GroupName = group, IsChecked = EqualityComparer<T>.Default.Equals(option.Value, selected) };
            AutomationProperties.SetName(choice, title + " " + option.Label); choice.Checked += (_, _) => change(option.Value); strip.Children.Add(choice);
        }
        return SegmentBorder(strip);
    }

    // The backlight: white (the island's own), five colors, a custom color, or the application's color, for either level, on the
    // General page and in an application's own looks alike.
    private FrameworkElement LightRow(NoticeStyle style, Action<Action<NoticeStyle>> edit, string name)
    {
        string title = Loc.T("颜色", "Color");
        return Row(title, LightSwatches(style, edit, name, title, Loc.T("跟随应用图标的颜色", "The app icon's color")));
    }

    // The swatches of LightRow alone, for a row laid out elsewhere (the coding agents' moments). title names them for screen
    // readers; appColor is the last one's name (the app's color, or the tool's). The custom swatch carries a pencil and opens the
    // color picker, as the clock's and the equalizer's do; the rows are not built again after a change, so it repaints itself.
    private StackPanel LightSwatches(NoticeStyle style, Action<Action<NoticeStyle>> edit, string name, string title, string appColor)
    {
        const string Custom = "custom";
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        var choices = new List<(string Value, string Label)> { ("", Loc.T("白色", "White")) };
        choices.AddRange(NoticeStyle.Swatches.Select(color => (color, ColorWord(color))));
        choices.Add((Custom, Loc.T("自定义颜色", "Custom color")));
        choices.Add((NoticeStyle.AppColor, appColor));
        string custom = style.Custom;
        foreach (var (value, label) in choices)
        {
            bool isCustom = value == Custom;
            var swatch = new RadioButton { Style = (Style)FindResource("SettingsClockSwatch"), GroupName = "NoticeLight" + name,
                IsChecked = isCustom ? style.IsCustom : style.Color == value, ToolTip = label, Margin = new Thickness(swatches.Children.Count == 0 ? 0 : 6, 0, 0, 0) };
            swatch.Background = value switch
            {
                "" => new SolidColorBrush(IslandNotice.DefaultLight),
                NoticeStyle.AppColor => AppColorBrush(),
                Custom => UI.Brush(custom),
                _ => UI.Brush(value)
            };
            AutomationProperties.SetName(swatch, title + " " + label);
            if (isCustom)
            {
                // Choosing this swatch also opens the picker; each later click opens it again.
                swatch.Content = Pencil(ClockFace.Parse(custom));
                swatch.Checked += (_, _) => { string kept = custom; edit(s => { s.Color = kept; s.CustomColor = kept; }); };
                AttachClockPicker(swatch, () => custom, NoticeStyle.DefaultCustom, value =>
                {
                    custom = value;
                    edit(s => { s.Color = value; s.CustomColor = value; });
                    swatch.Background = UI.Brush(value); swatch.Content = Pencil(ClockFace.Parse(value));
                });
            }
            else
            {
                string chosen = value;
                swatch.Checked += (_, _) => edit(s => s.Color = chosen);
            }
            swatches.Children.Add(swatch);
        }
        return swatches;
    }

    // The application's color, which differs from one application to the next: the swatches' blue, purple, red and amber across
    // the dot, corner to corner.
    private static LinearGradientBrush AppColorBrush()
    {
        string[] colors = [NoticeStyle.Swatches[0], NoticeStyle.Swatches[4], NoticeStyle.Swatches[3], NoticeStyle.Swatches[2]];
        double[] offsets = [.08, .36, .64, .92];
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        for (int i = 0; i < colors.Length; i++) brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(colors[i]), offsets[i]));
        brush.Freeze();
        return brush;
    }

    // The swatches' names, in NoticeStyle.Swatches' order.
    private static string ColorWord(string color) => Array.IndexOf(NoticeStyle.Swatches, color) switch
    {
        0 => Loc.T("蓝色", "Blue"), 1 => Loc.T("绿色", "Green"), 2 => Loc.T("琥珀色", "Amber"), 3 => Loc.T("红色", "Red"), _ => Loc.T("紫色", "Purple")
    };

    // When notices keep quiet: Windows' focus and presentation states, and BrimDeck's own pause.
    private void NoticeQuietSection(NoticeCenter center)
    {
        SectionTitle(Loc.T("免打扰", "Quiet times"));
        static string PauseLabel(NoticeCenter center) => center.Paused ? Loc.T("恢复", "Resume") : Loc.T("暂停 1 小时", "Pause for 1 hour");
        var pause = ActionButton(PauseLabel(center), () => { center.Pause(center.Paused ? null : TimeSpan.FromHours(1)); ShowPage(NoticesSettingsPage); });
        // A pause that runs out while the page is open turns the button back as the status line changes.
        _noticeStatusLines.Add(() => pause.Content = PauseLabel(center));
        var pauseStatus = StatusLine(() => center.Paused && S.NoticesPausedUntil is { } until
            ? (Loc.T($"已暂停至 {until.ToLocalTime():HH:mm}，期间的通知只进入通知页", $"Paused until {until.ToLocalTime():HH:mm}; notices meanwhile only go to the notices page"), false) : ("", false));
        var focusStatus = StatusLine(() => center.Quiet && !center.Paused ? (Loc.T("Windows 正处于专注、演示或锁定状态，提示暂不显示", "Windows is in focus, presentation or locked state; notices are held back"), false) : ("", false));
        Group(Row(Loc.T("专注与演示时不打扰", "Quiet during focus and presentations"), NoticeToggle(Loc.T("专注与演示时不打扰", "Quiet during focus and presentations"), S.NoticeRespectFocus, value => Change(s => s.NoticeRespectFocus = value)),
                focusStatus, () => center.FocusSupported ? Loc.T("Windows 专注会话或演示模式期间不在岛上提示，结束后显示一次数量汇总。", "No notices show during a Windows focus session or presentation mode; afterwards one summary says how many arrived.")
                    : Loc.T("此 Windows 版本不提供专注会话接口，只识别演示模式。", "This version of Windows does not report focus sessions; only presentation mode is recognized.")),
            Row(Loc.T("暂停提醒", "Pause notices"), pause, pauseStatus));
    }

    private CheckBox NoticeToggle(string name, bool value, Action<bool> changed, bool enabled = true)
    {
        var toggle = new CheckBox { Style = (Style)FindResource("SettingsToggle"), IsChecked = value, IsEnabled = enabled, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(toggle, name);
        toggle.Checked += (_, _) => changed(true); toggle.Unchecked += (_, _) => changed(false);
        return toggle;
    }

    // A switch alone in a table column, centered under the column's heading. The style leaves 16 DIP at the switch's left for a
    // label; without one, that room put the switch 8 DIP right of the column's middle.
    private static void CenterInColumn(CheckBox toggle)
    {
        toggle.HorizontalAlignment = HorizontalAlignment.Center;
        toggle.Padding = new Thickness(0);
    }

    // The history: how long it is kept ("退出时清空" keeps it in memory only), the clear button beside the title, and what went
    // wrong reading the saved file, with what can be done about it.
    private void NoticeHistorySection(NoticeCenter center)
    {
        var clear = ActionButton(Loc.T($"清空（{center.Hub.Notices.Count} 条）", $"Clear ({center.Hub.Notices.Count})"), () => { center.Clear(); _app.Agents?.ClearRecords(); ShowPage(NoticesSettingsPage); });
        AutomationProperties.SetName(clear, Loc.T("清空通知历史", "Clear notice history"));
        SectionTitle(Loc.T("通知历史", "Notice history"), clear, () => Loc.T("最多保留 500 条。", "At most 500 are kept."));
        int[] hours = [1, 24, 72, 168, 720];
        var labels = new List<string> { Loc.T("退出时清空", "Until exit") };
        labels.AddRange(hours.Select(h => h < 24 ? Loc.T($"{h} 小时", $"{h} h") : Loc.T($"{h / 24} 天", Loc.Count(h / 24, "day", "days"))));
        int index = !S.NoticeHistory ? 0 : Array.IndexOf(hours, S.NoticeHistoryHours) is var at && at >= 0 ? at + 1 : 2;
        var keep = new ComboBox { Width = 120, Style = (Style)FindResource("SettingsCombo"), ItemsSource = labels, SelectedIndex = index };
        AutomationProperties.SetName(keep, Loc.T("保留时间", "Keep for"));
        keep.SelectionChanged += (_, _) =>
        {
            int chosen = keep.SelectedIndex;
            if (chosen < 0) return;
            Change(s => { s.NoticeHistory = chosen > 0; if (chosen > 0) s.NoticeHistoryHours = hours[chosen - 1]; });
        };
        var rows = new List<FrameworkElement> { Row(Loc.T("保留时间", "Keep for"), keep) };
        Button Rebuild() => ActionButton(Loc.T("清空并重建", "Clear and start again"), () => { center.ResetHistory(); ShowPage(NoticesSettingsPage); });
        string Reason() => center.HistoryState == NoticeHistoryState.Refused && center.HistoryRefusal is { } refusal ? NoticeStorage.Describe(refusal, center.HistoryClosable) : NoticeHistory.Describe(center.HistoryState);
        if (center.HistoryState == NoticeHistoryState.Unreadable || center.HistoryState == NoticeHistoryState.Refused && center.HistoryRefusal is null)
            rows.Add(Row(Loc.T("无法读取已保存的通知", "Saved notices unreadable"), Rebuild(), TextLine(Reason(), 11, _palette.Negative)));
        else if (center.HistoryState is NoticeHistoryState.Unavailable or NoticeHistoryState.Refused or NoticeHistoryState.Denied)
        {
            // Follows a retry while the page shows.
            var reason = StatusLine(() => center.HistoryState is NoticeHistoryState.Unavailable or NoticeHistoryState.Refused or NoticeHistoryState.Denied
                ? (Reason(), true) : (Loc.T("已读取。", "Read."), false));
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            void Add(Button button) { if (buttons.Children.Count > 0) button.Margin = new Thickness(8, 0, 0, 0); buttons.Children.Add(button); }
            string title;
            if (center.HistoryState == NoticeHistoryState.Refused)
            {
                title = Loc.T("无法使用保存通知的文件夹", "The notices folder cannot be used");
                if (center.HistoryRefusal == NoticeStorage.FolderTrust.Shared && center.HistoryClosable)
                    Add(ActionButton(Loc.T("仅限本人访问", "Make it mine only"), async () => { await center.CloseHistoryFolderAsync(); ShowPage(NoticesSettingsPage); }));
            }
            else
            {
                title = center.HistoryState == NoticeHistoryState.Denied ? Loc.T("没有权限读取已保存的通知", "Saved notices not readable") : Loc.T("暂时无法读取已保存的通知", "Saved notices not reachable");
                Add(ActionButton(Loc.T("重试", "Retry"), center.RetryHistory));
                if (center.HistoryState == NoticeHistoryState.Denied) Add(Rebuild());
            }
            rows.Add(Row(title, buttons, reason));
        }
        Group([.. rows]);
    }

    // ----- Apps (the page itself: SettingsNotices.Apps.cs) -----

    // The status lines follow the sources while the page is shown; the banner switches read Windows again whenever the settings
    // window comes forward, so one changed in Windows Settings meanwhile shows as it is.
    private void WatchNotices(NoticeCenter center)
    {
        var watcher = new Border();
        Action refresh = () => { foreach (var line in _noticeStatusLines.ToList()) line(); };
        EventHandler banners = (_, _) => { foreach (var read in _bannerSwitches.ToList()) read(); };
        watcher.Loaded += (_, _) => { center.Changed += refresh; Activated += banners; };
        watcher.Unloaded += (_, _) => { center.Changed -= refresh; Activated -= banners; };
        Target.Children.Add(watcher);
    }

    // Each shown banner switch's reading of Windows (BannerSwitch); filled as the page is built, emptied with it.
    private readonly List<Action> _bannerSwitches = [];

    private TextBlock StatusLine(Func<(string Text, bool Problem)> read)
    {
        var line = TextLine("", 11.5, TextSecondary);
        line.TextWrapping = TextWrapping.Wrap; line.TextTrimming = TextTrimming.None; line.Margin = new Thickness(0, 2, 0, 0);
        AutomationProperties.SetLiveSetting(line, AutomationLiveSetting.Polite);
        // An empty line takes no room, so a line whose state may come later (the local channel failing) can always be on the page.
        void Update() { var (text, problem) = read(); line.Text = text; line.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed; line.Foreground = UI.Brush(problem ? _palette.Negative : TextSecondary); }
        Update();
        _noticeStatusLines.Add(Update);
        return line;
    }

    // How the settings learn whether brim is found in a terminal and add BrimDeck's folder to PATH; the rendering of this page
    // for checking puts its own in their place, so that it shows every state without reading or writing the registry.
    internal Func<bool> BrimOnPath = BrimCommand.OnPath;
    internal Func<string?> BrimAddToPath = BrimCommand.AddForUser;

    // Shown while BrimDeck's folder is not in PATH (the installer could not add it, or this is a portable copy), laid out as
    // AccessRow is: what is wrong and what follows from it, the button that sets it right for the current user, and behind the
    // info mark how to do the same by hand, with the folder to enter (which the second button copies: a description cannot be
    // copied from). A change that failed says why and points to doing it by hand. Once the folder is in PATH the row only
    // says what is left to do (open a new terminal), and is gone the next time the page is built. The registry is read when
    // the page is built and after the button, not with every refresh.
    private FrameworkElement PathRow()
    {
        bool onPath = BrimOnPath(), added = false;
        string problem = "", folder = BrimCommand.Folder;
        var title = TextLine("", 13, _palette.Negative, FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        var help = HelpIcon(Loc.T("brim 命令未加入 PATH", "brim is not on PATH"), () => Loc.T(
            "手动添加：在开始菜单搜索“环境变量”，打开“编辑账户的环境变量”，在“用户变量”中选中 Path，点“编辑”，再点“新建”，填入下面的目录，确定后重新打开终端。\n",
            "To add it by hand: search the Start menu for \"environment variables\", open \"Edit environment variables for your account\", select Path under \"User variables\", choose Edit, then New, enter the folder below, confirm, and open a new terminal.\n") + folder, 14);
        var heading = new HelpHeading(title, help) { HorizontalAlignment = HorizontalAlignment.Left };
        var detail = StatusLine(() => problem.Length > 0 ? (problem, true)
            : added ? (Loc.T("重新打开终端后生效", "Open a new terminal to use it"), false)
            : onPath ? ("", false)
            : (Loc.T("终端、脚本和 AI 工具的钩子找不到 brim，无法通过它向 BrimDeck 发送提示。", "Terminals, scripts and the hooks of AI tools do not find brim, and cannot send notices to BrimDeck through it."), false));
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 12, 10) };
        labels.Children.Add(heading); labels.Children.Add(detail);
        var row = new Grid { MinHeight = 44 };
        row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        string copyName = Loc.T("复制目录", "Copy folder");
        Button? copy = null;
        copy = ActionButton(copyName, () =>
        {
            bool done = NoticeCenter.Copy(folder);
            copy!.Content = done ? Loc.T("已复制", "Copied") : Loc.T("复制失败", "Copy failed");
            var back = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            back.Tick += (_, _) => { back.Stop(); copy.Content = copyName; };
            back.Start();
        });
        copy.ToolTip = folder;
        var add = ActionButton(Loc.T("加入 PATH", "Add to PATH"), () => { });
        // Drawn as a button, with its border and fill ("添加应用" on this page is drawn so): it is what sets the row right, and
        // must not read as one more word beside the title.
        add.Style = (Style)FindResource("SettingsOutlineButton");
        var controls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(copy); controls.Children.Add(add);
        Grid.SetColumn(controls, 1);
        row.Children.Add(labels); row.Children.Add(controls);
        void Update()
        {
            title.Text = onPath ? added ? Loc.T("brim 命令已加入 PATH", "brim is on PATH now") : "" : Loc.T("brim 命令未加入 PATH", "brim is not on PATH");
            title.Foreground = UI.Brush(onPath ? TextPrimary : _palette.Negative);
            // In PATH there is nothing left to do by hand.
            help.Visibility = controls.Visibility = onPath ? Visibility.Collapsed : Visibility.Visible;
            row.Visibility = title.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        add.Click += (_, _) =>
        {
            string? failed = BrimAddToPath();
            onPath = added = failed is null;
            problem = failed is null ? "" : Loc.T("无法修改 PATH：", "PATH could not be changed: ") + failed.TrimEnd('.', '。', ' ') + Loc.T("。请按标题旁的说明手动添加。", ". Add it by hand as the description beside the title says.");
            foreach (var line in _noticeStatusLines.ToList()) line();
        };
        Update(); _noticeStatusLines.Add(Update);
        return row;
    }

    // Shown while Windows has not allowed BrimDeck to read notifications (or reading failed), with the way to change that.
    private FrameworkElement AccessRow(NoticeCenter center)
    {
        var allow = ActionButton(Loc.T("允许访问", "Allow access"), async () => { await center.RequestWindowsAccessAsync(); });
        var settings = ActionButton(Loc.T("打开系统设置", "Open Windows settings"), () => UI.OpenUrl("ms-settings:privacy-notifications"));
        var controls = new StackPanel { Orientation = Orientation.Horizontal }; controls.Children.Add(allow); controls.Children.Add(settings);
        var title = TextLine("", 13, _palette.Negative, FontWeights.SemiBold);
        var detail = StatusLine(() => center.WindowsState switch
        {
            NoticeSourceState.NeedsAccess => (Loc.T("允许后，BrimDeck 才能收到各个应用的通知。", "Once allowed, BrimDeck can receive apps' notifications."), false),
            NoticeSourceState.Denied => (Loc.T("在“隐私和安全性 › 通知”中允许应用访问通知", "Allow apps to access notifications in Privacy & security › Notifications"), false),
            NoticeSourceState.Failed => (Loc.T("稍后重试。", "Trying again shortly.") + (center.WindowsFailure.Length > 0 ? " " + center.WindowsFailure : ""), false),
            _ => ("", false)
        });
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 12, 10) };
        labels.Children.Add(title); labels.Children.Add(detail);
        var row = new Grid { MinHeight = 44 };
        row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(labels); controls.VerticalAlignment = VerticalAlignment.Center; Grid.SetColumn(controls, 1); row.Children.Add(controls);
        void Update()
        {
            var state = center.WindowsState;
            title.Text = state switch
            {
                NoticeSourceState.NeedsAccess => Loc.T("未获准读取 Windows 通知", "Not allowed to read Windows notifications"),
                NoticeSourceState.Denied => Loc.T("Windows 拒绝了读取通知", "Windows denies reading notifications"),
                NoticeSourceState.Failed => Loc.T("读取 Windows 通知失败", "Reading Windows notifications failed"),
                _ => ""
            };
            allow.Visibility = state == NoticeSourceState.NeedsAccess ? Visibility.Visible : Visibility.Collapsed;
            settings.Visibility = state == NoticeSourceState.Denied ? Visibility.Visible : Visibility.Collapsed;
            row.Visibility = title.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        Update(); _noticeStatusLines.Add(Update);
        return row;
    }

    // Windows' own banner switch of an application, as Windows has it now (NoticeBanners.Shown), read again when the settings window
    // comes forward. Switching it writes Windows' setting at once; one that does not stay is put back and said under the name. Off
    // and unchangeable while the application's notifications are off in Windows; none for an id Windows keeps no setting under.
    private CheckBox? BannerSwitch(NoticeCenter center, string appId, string name)
    {
        if (!NoticeBanners.Usable(appId) || appId == WindowsNoticeSource.OwnAppId) return null;
        bool reading = false;
        CheckBox? toggle = null;
        toggle = NoticeToggle(name + " · " + Loc.T("系统横幅", "System banner"), false, value =>
        {
            if (reading) return;
            if (NoticeBanners.SetShown(center.BannerRegistry, appId, value)) _bannerNotes.Remove(appId);
            else _bannerNotes[appId] = value ? Loc.T("未能打开系统横幅，请在 Windows 设置中打开", "The system banner could not be turned on; turn it on in Windows Settings")
                : Loc.T("未能关闭系统横幅，请在 Windows 设置中关闭", "The system banner could not be turned off; turn it off in Windows Settings");
            Read();
        });
        CenterInColumn(toggle);
        void Read()
        {
            bool? shown;
            try { shown = NoticeBanners.Shown(center.BannerRegistry, appId); }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException) { shown = null; }
            if (shown is null) _bannerNotes[appId] = NotificationsOffNote;
            else if (_bannerNotes.TryGetValue(appId, out var note) && note == NotificationsOffNote) _bannerNotes.Remove(appId);
            reading = true;
            toggle!.IsChecked = shown == true;
            toggle.IsEnabled = shown is not null;
            reading = false;
            foreach (var line in _noticeStatusLines.ToList()) line();
        }
        Read();
        _bannerSwitches.Add(Read);
        return toggle;
    }

    // What went wrong with an application's banner switch, said under its name, by application id.
    private readonly Dictionary<string, string> _bannerNotes = new(StringComparer.OrdinalIgnoreCase);
    // The note of an application whose notifications are off in Windows altogether (no banner to switch, nothing reaches BrimDeck).
    private static string NotificationsOffNote => Loc.T("Windows 中已关闭这个应用的通知", "This app's notifications are off in Windows");

    // Whether an application's notices show on the island as they arrive ("岛上提示"); off, they only go to the notices page
    // (NoticeAppRule.Level Silent). The level they show at is fixed (NoticeLevels.Resolve).
    private CheckBox IslandSwitch(string key, string name, NoticeAppRule? rule, Action? refreshLooks = null)
    {
        var toggle = NoticeToggle(name + " · " + Loc.T("岛上提示", "On the island"), rule?.Level != NoticeLevel.Silent, value =>
        {
            EditRule(key, name, r => r.Level = value ? NoticeLevel.Auto : NoticeLevel.Silent);
            foreach (var line in _noticeStatusLines.ToList()) line();
            // The own looks open under the row say whether the notices show.
            refreshLooks?.Invoke();
        });
        CenterInColumn(toggle);
        return toggle;
    }

    // Changes an application's rule as a notice's menu on the notices page does (NoticeSourceRules.Edit).
    private void EditRule(string key, string name, Action<NoticeAppRule> edit) => Change(s => NoticeSourceRules.Edit(s, key, name, edit), DeckRefresh.Notices);

    // One kind of an application's notices that its own looks set apart: its name, what it is, the level it shows at, and its look
    // in NoticeLevelStyles. Shown reads the look; Pick does too, making the calls' own look on their first change.
    private sealed record LookKind(string Name, string About, NoticeLevel Level, Func<NoticeLevelStyles, NoticeStyle> Shown, Func<NoticeLevelStyles, NoticeStyle> Pick);

    // The kinds an application's own looks list: a program's two levels (its messages ask for either); else its notices or
    // messages (level 2), a chat's calls while they are read and shown ("提示来电"), and a clock's, a calendar's or a to-do
    // list's notices that stay until handled.
    private static List<LookKind> LookKinds(string key, string name, NoticeAppRule? rule)
    {
        if (ProgramSource(key))
            return
            [
                new(Loc.T("闪动", "Flash"), Loc.T("用 --level flash 或不指定等级发送时，提示一次。", "Sent with --level flash or no level; shown once."), NoticeLevel.Glow, s => s.Flash, s => s.Flash),
                new(Loc.T("常驻", "Stay"), Loc.T("用 --level persistent 发送或请求审批、回答时，留在岛上直到处理。", "Sent with --level persistent, or asking for an approval or an answer; stays until handled."),
                    NoticeLevel.Persistent, s => s.Stay, s => s.Stay)
            ];
        bool chat = key.StartsWith("flash:", StringComparison.Ordinal) || NoticeGlyphs.App(key, name) is NoticeGlyph.Chat;
        var kinds = new List<LookKind>
        {
            chat ? new(Loc.T("消息", "Messages"), Loc.T("收到新消息时，提示一次后恢复原样。", "When a new message arrives; shown once."), NoticeLevel.Glow, s => s.Flash, s => s.Flash)
                 : new(Loc.T("通知", "Notices"), Loc.T("收到通知时，提示一次后恢复原样。", "When a notice arrives; shown once."), NoticeLevel.Glow, s => s.Flash, s => s.Flash)
        };
        if (ReadsCalls(key, rule) && rule!.Calls)
            kinds.Add(new(Loc.T("来电", "Calls"), Loc.T("来电时，留在岛上直到接听、挂断或展开面板。", "When a call comes in; stays until answered, declined or the panel is opened."),
                NoticeLevel.Persistent, s => s.ForCall(), s => s.Call ??= s.Stay.Copy()));
        if (key.StartsWith("windows:", StringComparison.Ordinal) && NoticeTimeSources.ForApp(key["windows:".Length..]) is { } source)
            kinds.Add(source.Role switch
            {
                NoticeTimeRole.Clock => new(Loc.T("闹钟与计时器", "Alarms and timers"), Loc.T("闹钟响铃或计时器结束时，留在岛上直到处理。", "When an alarm rings or a timer ends; stays until handled."),
                    NoticeLevel.Persistent, s => s.Stay, s => s.Stay),
                NoticeTimeRole.Reminders => new(Loc.T("提醒", "Reminders"), Loc.T("提醒到时，留在岛上直到处理。", "When a reminder is due; stays until handled."), NoticeLevel.Persistent, s => s.Stay, s => s.Stay),
                _ => new(Loc.T("日程提醒", "Event reminders"), Loc.T("日程开始前，留在岛上直到处理。", "Before an event starts; stays until handled."), NoticeLevel.Persistent, s => s.Stay, s => s.Stay)
            });
        return kinds;
    }

    // A source of the command line or WSL, whose messages may ask for any level.
    private static bool ProgramSource(string key) => NoticeSourceRules.ProgramSource(key);

    // A chat whose ringing calls BrimDeck reads, from the windows it shows for them (CallWindowWatch): WeChat, DingTalk and Feishu
    // while their message content is read. QQ's calls are not read.
    private static bool ReadsCalls(string key, NoticeAppRule? rule)
        => rule?.ReadContent == true && key is WeChatRows.AppKey or DingTalkPopups.AppKey or FeishuBanners.AppKey;

    // Under an application's row: "提示来电" for a chat whose calls are read, and "提示样式": the General page's looks, or its own
    // ("自定义", a copy of the General page's the first time; going back puts them aside, and choosing "自定义" again brings them
    // back). Its own looks list each kind of its notices (LookKinds) with a form for its look. While its notices do not show on
    // the island, both are dimmed and its own looks are not listed. A change of either builds this part again, not the page.
    private FrameworkElement OwnLooks(string key, string name, string? iconRef)
    {
        var holder = new Border { Margin = new Thickness(32, 0, 0, 8) };
        void Build()
        {
            var rule = S.NoticeRule(key);
            bool shows = S.NoticeReceives(key) && rule?.Level != NoticeLevel.Silent;
            var panel = new StackPanel();
            void Add(FrameworkElement row)
            {
                panel.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
                panel.Children.Add(row);
            }
            if (ReadsCalls(key, rule))
            {
                string title = Loc.T("提示来电", "Show calls");
                var about = TextLine(key == DingTalkPopups.AppKey
                    ? Loc.T("语音、视频来电和会议邀请留在岛上，直到接听、挂断或展开面板。", "Voice and video calls and meeting invitations stay on the island until answered, declined or the panel is opened.")
                    : Loc.T("语音和视频来电留在岛上，直到接听、挂断或展开面板。", "Voice and video calls stay on the island until answered, declined or the panel is opened."), 11.5, TextSecondary);
                about.TextWrapping = TextWrapping.Wrap;
                var calls = NoticeToggle(name + " · " + title, rule!.Calls, value => { EditRule(key, name, r => r.Calls = value); Dispatcher.BeginInvoke(Build); }, shows);
                Add(Row(title, calls, about));
            }
            string styleTitle = Loc.T("提示样式", "Notice style");
            var choice = NoticeSegments(name + " · " + styleTitle, "NoticeOwn" + key, rule?.Styles is not null,
                [(false, Loc.T("通用样式", "General style")), (true, Loc.T("自定义", "Custom"))], own =>
                {
                    EditRule(key, name, r =>
                    {
                        if (own) { r.Styles = r.SavedStyles ?? S.NoticeStyles.CopyForApp(); r.SavedStyles = null; }
                        else { r.SavedStyles = r.Styles; r.Styles = null; }
                    });
                    foreach (var line in _noticeStatusLines.ToList()) line();
                    // After the segment has handed its choice over.
                    Dispatcher.BeginInvoke(Build);
                }, Loc.IsEnglish ? 240 : 200);
            choice.IsEnabled = shows;
            var off = shows ? null : TextLine(Loc.T("这个应用的通知不在岛上显示", "This app's notices do not show on the island"), 11.5, TextSecondary);
            Add(Row(styleTitle, choice, off, () => Loc.T("通用样式：按“通知 › 通用”页的闪动、常驻样式显示。\n自定义：只用于这个应用，优先于“通用”页和消息自己指定的样式。",
                "General style: as the Notices › General page shows flash and stay notices.\nCustom: for this app only, before the General page and what a message asks for.")));
            if (shows && rule?.Styles is { } styles)
                foreach (var kind in LookKinds(key, name, rule))
                {
                    Add(LookKindRow(kind.Name, kind.About, () =>
                    {
                        if (S.NoticeRule(key)?.Styles is { } now) _app.Notices.SendLookSample(name, iconRef, kind.Name, kind.Level, kind.Shown(now));
                    }));
                    var look = kind.Shown(styles);
                    void Edit(Action<NoticeStyle> change) => EditRule(key, name, r => { r.Styles ??= S.NoticeStyles.Copy(); change(kind.Pick(r.Styles)); });
                    FrameworkElement? time = null;
                    if (kind.Level != NoticeLevel.Persistent)
                    {
                        string title = Loc.T("停留时间", "Shown for");
                        time = LookCell(title, LookSlider(name + " " + kind.Name + " " + title, look.Seconds, NoticeStyle.SecondsSteps,
                            seconds => seconds.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + Loc.T(" 秒", " s"), seconds => Edit(own => own.Seconds = seconds)));
                    }
                    panel.Children.Add(LookForm(time, look, kind.Level, Edit, "NoticeOwn" + key + kind.Name, name + " " + kind.Name, Loc.T("跟随应用图标的颜色", "The app icon's color")));
                }
            holder.Child = panel;
        }
        Build();
        return holder;
    }

    // The icon a row shows: the application's own, read from its notices, else the one AppBrandIcons gives (a watched chat's
    // program, a common chat's built-in icon, a Windows application's Start menu entry), else its first letter on a plate. An icon still being read takes the plate's place when it arrives.
    private FrameworkElement NoticeAppIcon(string name, string? iconRef, double size, NoticeCenter center)
    {
        Image Picture(System.Windows.Media.Imaging.BitmapSource image)
        {
            var picture = new Image { Source = image, Width = size, Height = size, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(picture, BitmapScalingMode.HighQuality);
            return picture;
        }
        if (center.Icons.Get(iconRef, out _) is { } image) return Picture(image);
        var plate = NoticeLetter.Plate(name, size, (Color)ColorConverter.ConvertFromString(_palette.Accent), iconRef: iconRef);
        if (!center.Icons.IsLoading(iconRef)) return plate;
        var holder = new Border { Child = plate };
        void Arrived(string loaded)
        {
            if (loaded != iconRef) return;
            center.Icons.Loaded -= Arrived;
            if (center.Icons.Get(iconRef, out _) is { } icon) holder.Child = Picture(icon);
        }
        center.Icons.Loaded += Arrived;
        return holder;
    }

    // The sources that send through brim (a script or a program of the user's) and WSL applications' desktop notifications. Each
    // is received without a row; one is listed to be set apart, chosen in "管理来源" from those that have sent, as a source is
    // known only by the name its first notice gives. A coding agent's hook is not one of them (AgentSource). Last, what brim
    // notify list and remove may reach.
    private void ProgramSourcesSection(NoticeCenter center)
    {
        // brim.exe, the command line; a copy without it (an older folder) has brim-notify's program in its place.
        var helper = BrimCommand.Installed ? BrimCommand.File : WslNoticeBridge.HelperPath;
        var copy = ActionButton(Loc.T("复制命令行路径", "Copy command line path"), () => { try { Clipboard.SetText(helper); } catch (System.Runtime.InteropServices.ExternalException) { } });
        copy.ToolTip = helper;
        string manageName = Loc.T("管理来源", "Manage sources");
        var manage = AddAppButton(manageName, ProgramSourceMenu, manageName);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(copy); actions.Children.Add(manage);
        SectionTitle(Loc.T("命令行与程序", "Command line and programs"), actions, () => Loc.T(
            "BrimDeck 自带命令行工具 brim。自己写的脚本或程序可以用它把提示发到岛上，用法见使用说明。\n程序第一次用 brim 发来提示后，才能在“管理来源”中选出它，单独关闭岛上提示或接收；取消选出后恢复默认设置。",
            "BrimDeck comes with a command line tool, brim. Scripts and programs of your own can use it to show notices on the island; see the documentation for how.\nOnce a program has sent its first notice through brim, it can be chosen in Manage sources and kept off the island or not received; taking it off the list goes back to the default settings."));
        var listed = S.NoticeApps.Where(rule => ProgramSource(rule.Key) && !AgentSource(center, rule.Key)).ToList();
        var rows = new List<FrameworkElement>();
        var pipe = StatusLine(() => center.PipeError is { } error ? (Loc.T("本地通道不可用：", "The local channel is unavailable: ") + error, true) : ("", false));
        var pipeRow = new Border { Child = pipe, Padding = new Thickness(0, 10, 0, 10) };
        void ShowPipe() => pipeRow.Visibility = pipe.Visibility;
        ShowPipe(); _noticeStatusLines.Add(ShowPipe);
        rows.Add(pipeRow);
        // brim is found in a terminal only while BrimDeck's folder is in PATH, where the installer puts it. Where that did not
        // work, or for a portable copy, this row says so and adds it for the current user. The registry is read when the page
        // is built and after the button, not with every refresh of the status lines.
        if (BrimCommand.Installed) rows.Add(PathRow());
        if (listed.Count == 0)
        {
            // What brim is first, since most never use it; then why a program shows here only once it has sent.
            var what = TextLine(Loc.T("BrimDeck 自带命令行工具 brim。自己写的脚本或程序可以用它把提示发到岛上，例如编译完成、备份结束时提醒你。通常无需使用，用法见",
                "BrimDeck comes with a command line tool, brim. Scripts and programs of your own can use it to show notices on the island, such as when a build or a backup finishes. It is not needed otherwise; see "), 12, TextSecondary);
            what.TextWrapping = TextWrapping.Wrap; what.LineHeight = 18;
            what.Inlines.Add(InlineLink(Loc.T("使用说明 ↗", "the documentation ↗"), Updates.GitHubUpdates.RepositoryUrl + Loc.T("/blob/main/docs/zh-CN/notices.md#brim-命令", "/blob/main/docs/en-US/notices.md#the-brim-command")));
            what.Inlines.Add(new System.Windows.Documents.Run(Loc.T("。", ".")));
            var when = TextLine(Loc.T("程序第一次用 brim 发来提示后，这里才能列出它的名称。这些提示默认都会接收；要单独关闭或调整某个程序，请在“管理来源”中选出它。",
                "A program can be listed here only once its first notice through brim has given its name. Its notices are received by default; to turn one off or set it apart, choose it in Manage sources."), 12, TextSecondary);
            when.TextWrapping = TextWrapping.Wrap; when.LineHeight = 18; when.Margin = new Thickness(0, 6, 0, 0);
            var none = new StackPanel(); none.Children.Add(what); none.Children.Add(when);
            rows.Add(new Border { Child = none, Padding = new Thickness(0, 13, 0, 13) });
        }
        else
        {
            rows.Add(AppColumns(windows: false));
            foreach (var rule in listed) rows.Add(NoticeAppRow(center, rule.Key, SourceName(rule.Key, AppName(center, rule)), windows: false));
        }
        // What brim notify list and remove may reach (NoticeEntries): without this, the notices the command line sent only.
        rows.Add(Toggle(Loc.T("允许命令行读取和删除所有通知", "Let the command line list and remove all notices"), S.NoticeCommandAccess, value => Change(s => s.NoticeCommandAccess = value),
            help: Loc.T("关闭时，命令行只能读取和删除它自己发来的提示。\n开启后，可以读取和删除 BrimDeck 收到的所有通知，包括微信、QQ 等应用的通知；删除 Windows 应用的通知时，Windows 通知中心里的也会删除。本机的任何程序都可以使用命令行。",
                "When off, the command line lists and removes only the notices it sent.\nWhen on, it lists and removes every notice BrimDeck receives, WeChat's, QQ's and other apps' included; removing a Windows app's notice also removes it from Windows' notification center. Any program on this PC can use the command line.")));
        GroupShown([.. rows]);
    }

    // A source a coding agent's hook sends under: its tool is set on the "AI 编程工具" page, not among the command line's sources.
    // Known by its notices (NoticeKnownApp.Agent), and a built-in tool by its name before it has sent.
    private static bool AgentSource(NoticeCenter center, string key) => NoticeSourceRules.AgentSource(center.Hub.KnownApps, key);

    // A WSL source is named with its distribution, as the same name may send from Windows and from each distribution.
    private static string SourceName(string key, string name)
    {
        string rest = key.StartsWith("cli:", StringComparison.Ordinal) ? key[4..] : key.StartsWith("wsl:", StringComparison.Ordinal) ? key[4..] : "";
        int colon = rest.IndexOf(':');
        return colon > 0 && rest[(colon + 1)..] == name ? name + " · " + rest[..colon] : name;
    }

    // WSL: one switch per distribution; none on by default.
    private void WslSection(NoticeCenter center)
    {
        SectionTitle("WSL", help: () => Loc.T("开启后，该发行版中的程序可以用命令行工具和 notify-send 在岛上提示。BrimDeck 不会为此启动发行版；发行版中你的程序全部结束 5 分钟后，接收程序自行退出，不妨碍 WSL 停止发行版。",
            "Once on, programs in the distribution can show notices with the command line tool and notify-send. BrimDeck never starts a distribution for this; 5 minutes after the last of your programs there ended, the receiving agent ends by itself, so WSL can stop the distribution."));
        var rows = new List<FrameworkElement>();
        foreach (var name in WslLocations.Distributions())
        {
            bool on = S.NoticeWslDistros.Contains(name, StringComparer.OrdinalIgnoreCase);
            var toggle = NoticeToggle(name, on, value => Change(s =>
            {
                if (!value) s.NoticeWslDistros.RemoveAll(d => string.Equals(d, name, StringComparison.OrdinalIgnoreCase));
                else if (!s.NoticeWslDistros.Contains(name, StringComparer.OrdinalIgnoreCase)) s.NoticeWslDistros.Add(name);
            }));
            rows.Add(Row(name, toggle, StatusLine(() => on ? WslStatus(center, name) : ("", false))));
        }
        if (rows.Count == 0)
        {
            var none = TextLine(Loc.T("未检测到 WSL 发行版", "No WSL distribution was found"), 12, TextSecondary);
            rows.Add(new Border { Child = none, MinHeight = 44, Padding = new Thickness(0, 13, 0, 13) });
        }
        Group([.. rows]);
    }

    private static (string, bool) WslStatus(NoticeCenter center, string name)
    {
        if (!center.WslStates.TryGetValue(name, out var state)) return ("", false);
        // The agent ended by itself (W2); said apart from the states below, which are the agent's own.
        if (state.State == WslAgentState.Idle)
            return (Loc.T("发行版中已没有你的程序在运行，接收程序已退出；发行版下次运行时自动接入", "Nothing of yours runs there any more, so the agent ended; it connects again the next time the distribution runs"), false);
        var (text, warning) = state.State switch
        {
            WslAgentState.NotRunning => (Loc.T("发行版未运行，运行后自动接入", "The distribution is not running; it connects once it runs"), false),
            WslAgentState.NotPackaged => (state.Detail.Length > 0
                ? Loc.T($"此版本没有附带适用于该发行版（{state.Detail}）的接收程序", $"This build has no agent for this distribution ({state.Detail})")
                : Loc.T("此版本没有附带 WSL 接收程序", "This build has no WSL agent"), true),
            WslAgentState.Unsupported => (Loc.T($"该发行版的处理器架构或 C 库（{state.Detail}）没有可用的接收程序", $"No agent runs on this distribution's processor or C library ({state.Detail})"), true),
            WslAgentState.Installing => (Loc.T("正在安装接收程序…", "Installing the agent…"), false),
            WslAgentState.Starting => (Loc.T("正在启动…", "Starting…"), false),
            WslAgentState.Server or WslAgentState.Monitor => (Loc.T("正在接收", "Receiving"), false),
            WslAgentState.MonitorDenied => (Loc.T("已有通知服务，且总线不允许监视；命令行工具仍可用", "Another notification service runs and the bus does not allow watching it; the command line tool still works"), true),
            WslAgentState.NoBus => (Loc.T("没有可用的会话总线；命令行工具仍可用", "No session bus is available; the command line tool still works"), true),
            WslAgentState.Failed => (Loc.T("连接失败，稍后重试", "Connection failed; trying again later") + (state.Detail.Length > 0 ? Loc.T("（", " (") + state.Detail + Loc.T("）", ")") : ""), true),
            _ => ("", false)
        };
        if (!state.Conflict) return (text, warning);
        return (text + Loc.T("。~/.local/bin 中已有你自己的同名文件，未改动它", ". A file of your own of the same name in ~/.local/bin was left as it is"), true);
    }

    private void NoticeSizeControls()
    {
        var dimensions = new Grid { Margin = new Thickness(0, 8, 0, 0) }; dimensions.ColumnDefinitions.Add(new()); dimensions.ColumnDefinitions.Add(new());
        var width = Dimension(Loc.T("宽度", "Width"), S.NoticesWidth, 440, 1200, value => Resize(s => s.NoticesWidth = value, DeckPage.Notices)); width.Margin = new Thickness(0, 0, 20, 0); dimensions.Children.Add(width);
        var height = Dimension(Loc.T("高度", "Height"), S.NoticesHeight, 140, 400, value => Resize(s => s.NoticesHeight = value, DeckPage.Notices)); height.Margin = new Thickness(20, 0, 0, 0); Grid.SetColumn(height, 1); dimensions.Children.Add(height);
        Target.Children.Add(dimensions);
    }
}
