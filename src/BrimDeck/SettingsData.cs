using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// About › 数据存储: where the data is, the parts kept in folders of their own, and moving them (DataMover). Moving closes
// BrimDeck; it opens again when the move is done and says here how it went (ShowDataMoveResult).
public sealed partial class SettingsWindow
{
    private bool _dataOpen;

    internal static string PartName(DataPart part) => part switch
    {
        DataPart.Agenda => Loc.T("日程、待办和便签", "Events, to-dos and notes"),
        DataPart.Shelf => Loc.T("剪贴板记录与文件中转", "Clipboard history and file transfer"),
        DataPart.Notices => Loc.T("通知历史", "Notice history"),
        DataPart.Updates => Loc.T("更新下载", "Update downloads"),
        DataPart.Themes => Loc.T("自定义主题", "Custom themes"),
        _ => Loc.T("配置备份", "Settings backups"),
    };

    // What stops while a part's folder cannot be reached.
    internal static string PartPaused(DataPart part) => part switch
    {
        DataPart.Agenda => Loc.T("日程暂停读取和保存，接入后自动恢复。", "The planner is not read or saved; it resumes once the folder is back."),
        DataPart.Shelf => Loc.T("剪贴板记录暂停保存，接入后自动恢复。", "The clipboard history is not saved; it resumes once the folder is back."),
        DataPart.Notices => Loc.T("通知历史暂停保存，接入后自动恢复。", "The notice history is not saved; it resumes once the folder is back."),
        DataPart.Updates => Loc.T("暂时无法下载更新。", "Updates cannot be downloaded for now."),
        DataPart.Themes => Loc.T("暂时无法读取自定义主题。", "Custom themes cannot be read for now."),
        _ => Loc.T("导入配置时无法保存备份，导入会被拒绝。", "Importing settings is refused, as no backup can be saved first."),
    };

    private void DataStorage()
    {
        SectionTitle(Loc.T("数据存储", "Data storage"));
        string root = DataHome.Root;
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 10, 12, 10) };
        var heading = new StackPanel { Orientation = Orientation.Horizontal };
        var title = TextLine(Loc.T("数据位置", "Data folder"), 13, TextPrimary, FontWeights.SemiBold); title.VerticalAlignment = VerticalAlignment.Center;
        heading.Children.Add(title);
        var details = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        Button? arrow = null;
        void Show(bool open) { _dataOpen = open; details.Visibility = open ? Visibility.Visible : Visibility.Collapsed; if (arrow is not null) PointArrow(arrow, open); }
        arrow = ChevronButton(Loc.T("单独设置各项的位置", "Where each part is kept"), () => Show(!_dataOpen));
        arrow.Margin = new Thickness(2, 0, 0, 0); heading.Children.Add(arrow);
        labels.Children.Add(heading);
        var where = TextLine(root, 12, TextSecondary); where.TextWrapping = TextWrapping.Wrap; where.Margin = new Thickness(0, 2, 0, 0);
        labels.Children.Add(where);
        if (DataHome.Places.Leftover is { } leftover) labels.Children.Add(LeftoverLine(leftover));

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button Outline(string text, Action action) { var button = ActionButton(text, action); button.Style = (Style)FindResource("SettingsOutlineButton"); button.Margin = new Thickness(8, 0, 0, 0); return button; }
        var change = Outline(Loc.T("更改…", "Change…"), () => ChangeData(null)); change.Margin = new Thickness(0);
        buttons.Children.Add(change);
        buttons.Children.Add(Outline(Loc.T("打开", "Open"), () => OpenDataFolder(root)));
        var back = Outline(Loc.T("恢复默认", "Use default"), () => AskDataMove(null, DataHome.Default));
        back.IsEnabled = DataHome.Moved;
        buttons.Children.Add(back);

        var header = new Grid { MinHeight = 44, Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition()); header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(labels); Grid.SetColumn(buttons, 1); header.Children.Add(buttons);

        var intro = TextLine(Loc.T("数据位置中保存设置、登录信息，以及下列跟随数据位置的各项。", "The data folder holds the settings, sign-ins, and each part below that follows it."), 12, TextSecondary);
        intro.TextWrapping = TextWrapping.Wrap; intro.Margin = new Thickness(0, 10, 0, 0);
        details.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
        details.Children.Add(intro);
        var partsTitle = TextLine(Loc.T("各项位置", "Where each part is kept"), 12, TextSecondary); partsTitle.Margin = new Thickness(0, 14, 0, 4);
        details.Children.Add(partsTitle);
        var sizes = new Dictionary<DataPart, TextBlock>();
        var problems = new Dictionary<DataPart, TextBlock>();
        var opens = new Dictionary<DataPart, Button>();
        foreach (var part in Enum.GetValues<DataPart>())
        {
            details.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
            details.Children.Add(PartRow(part, sizes, problems, opens));
        }

        var row = new StackPanel(); row.Children.Add(header); row.Children.Add(details);
        header.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is not Button) { Show(!_dataOpen); e.Handled = true; } };
        Show(_dataOpen);
        Group(row);

        // Sizes and whether each folder is there are read off the UI thread: a network folder that does not answer holds up nothing.
        var places = DataHome.Places;
        _ = Task.Run(() =>
        {
            long total = FolderSize(root, null);
            var parts = Enum.GetValues<DataPart>().ToDictionary(part => part, part =>
            {
                string folder = places.Parts.TryGetValue(part, out var apart) ? apart : root;
                var error = DataHome.FolderError(folder);
                return (Error: error, Size: error is null ? FolderSize(folder, DataHome.Names(part)) : -1);
            });
            return (total, parts);
        }).ContinueWith(task =>
        {
            if (!task.IsCompletedSuccessfully) return;
            var (total, parts) = task.Result;
            where.Text = total >= 0 ? root + " · " + Loc.T("已用 ", "") + DataMoveWindow.Size(total) + Loc.T("", " used") : root;
            foreach (var (part, (error, size)) in parts)
            {
                if (sizes.TryGetValue(part, out var text) && size >= 0) text.Text += " · " + DataMoveWindow.Size(size);
                if (error is not null && problems.TryGetValue(part, out var problem))
                {
                    problem.Text = DataStartup.FolderProblem(error) + " " + PartPaused(part);
                    problem.Visibility = Visibility.Visible;
                    // Its folder is not there: Open would only say so; Retry looks again.
                    if (opens.TryGetValue(part, out var open)) { open.Content = Loc.T("重试", "Retry"); AutomationProperties.SetName(open, Loc.T("重试", "Retry") + " " + PartName(part)); open.Tag = "retry"; }
                }
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // One part: its name, where it is and its size; "更改…" offers a folder, or following the data folder again.
    private FrameworkElement PartRow(DataPart part, Dictionary<DataPart, TextBlock> sizes, Dictionary<DataPart, TextBlock> problems, Dictionary<DataPart, Button> opens)
    {
        bool apart = DataHome.KeptApart(part);
        string folder = DataHome.Folder(part);
        var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 8, 12, 8) };
        labels.Children.Add(TextLine(PartName(part), 13, TextPrimary));
        var where = TextLine(apart ? folder : Loc.T("跟随数据位置", "Follows the data folder"), 12, TextSecondary); where.TextWrapping = TextWrapping.Wrap;
        labels.Children.Add(where); sizes[part] = where;
        var problem = TextLine("", 12, _palette.Negative); problem.TextWrapping = TextWrapping.Wrap; problem.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(problem, AutomationLiveSetting.Polite);
        labels.Children.Add(problem); problems[part] = problem;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var change = ActionButton(Loc.T("更改…", "Change…"), () => ChangeData(part)); change.Style = (Style)FindResource("SettingsOutlineButton");
        AutomationProperties.SetName(change, Loc.T("更改", "Change") + " " + PartName(part));
        buttons.Children.Add(change);
        if (apart)
        {
            Button? open = null;
            open = ActionButton(Loc.T("打开", "Open"), () => { if ("retry".Equals(open!.Tag)) ShowPage(7); else OpenDataFolder(folder); });
            open.Style = (Style)FindResource("SettingsOutlineButton"); open.Margin = new Thickness(8, 0, 0, 0);
            AutomationProperties.SetName(open, Loc.T("打开", "Open") + " " + PartName(part));
            buttons.Children.Add(open); opens[part] = open;
        }
        // A part's default place is the data folder: going back moves its files there.
        var back = ActionButton(Loc.T("恢复默认", "Use default"), () => AskDataMove(part, DataHome.Root));
        back.Style = (Style)FindResource("SettingsOutlineButton"); back.Margin = new Thickness(8, 0, 0, 0); back.IsEnabled = apart;
        AutomationProperties.SetName(back, Loc.T("恢复默认", "Use default") + " " + PartName(part));
        buttons.Children.Add(back);
        var row = new Grid { MinHeight = 44 };
        row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(labels); Grid.SetColumn(buttons, 1); row.Children.Add(buttons);
        return row;
    }

    // The line under the data folder while files from where it was could not be deleted, with what to do about them.
    private FrameworkElement LeftoverLine(DataLeftover leftover)
    {
        var line = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Fill = UI.Brush(_palette.Caution) };
        var text = TextLine(Loc.T($"原位置还有 {leftover.Files.Count} 个文件未删除", $"{leftover.Files.Count} {(leftover.Files.Count == 1 ? "file" : "files")} could not be deleted from the old place"), 12, TextSecondary);
        line.Children.Add(new MarkedLine(dot, text, 7));
        Button Link(string label, Action action)
        {
            var button = ActionButton(label, action); button.Style = (Style)FindResource("SettingsLink"); button.Margin = new Thickness(10, 0, 0, 0); button.FontSize = 12;
            return button;
        }
        line.Children.Add(Link(Loc.T("查看", "Details"), () => ShowLeftover(null)));
        line.Children.Add(Link(Loc.T("重试删除", "Delete again"), () => _ = DeleteLeftoverAsync(null)));
        return line;
    }

    private static bool Reachable(string folder)
    {
        try { return Directory.Exists(folder); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // The bytes under a folder's given names (all of it: null); -1 when it cannot be read.
    private static long FolderSize(string folder, IReadOnlyList<string>? names)
    {
        try { return DataMove.List(folder, DataMove.Entries(folder, names, DataHome.StaysHome)).Files.Sum(file => file.Length); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return -1; }
    }

    private void OpenDataFolder(string folder)
    {
        if (!Reachable(folder)) { SaveStatus(Loc.T("无法访问这个文件夹。", "The folder cannot be reached."), true); return; }
        OpenFolder(folder);
    }

    // ---- Choosing a place ----

    // Opens the move window with the current place filled in, to edit or to browse from.
    private void ChangeData(DataPart? part) => AskDataMove(part, part is { } p ? DataHome.Folder(p) : DataHome.Root);

    private sealed record DataCheck(bool Ok, string Text);
    private sealed record DataTarget(List<DataCheck> Checks, bool Existing, DateTime? Saved, long ExistingSize);

    // Whether the data can go to the target: room, writing, a folder that can hold the data, no folder inside the other, no link,
    // not the install folder itself.
    private static DataTarget CheckDataTarget(DataPart? part, string from, string to)
    {
        var checks = new List<DataCheck>();
        var names = part is { } p ? DataHome.Names(p) : null;
        long need = FolderSize(from, names);
        if (DataHome.Same(from, to)) checks.Add(new(false, Loc.T("数据已在这个位置", "The data is already here")));
        long? free = Native.DiskSpace.FreeFor(to);
        string drive = Path.GetPathRoot(to)?.TrimEnd('\\') ?? to;
        string named = drive.Length == 2 && drive[1] == ':' ? drive[..1] + " 盘" : drive;
        if (free is null) checks.Add(new(false, Loc.T($"找不到 {named}", $"{drive} cannot be found")));
        else
        {
            bool room = free >= need + 16L * 1024 * 1024;
            string sizes = Loc.T($"需要 {DataMoveWindow.Size(Math.Max(need, 0))}，{named}剩余 {DataMoveWindow.Size(free.Value)}",
                $"{DataMoveWindow.Size(Math.Max(need, 0))} needed, {DataMoveWindow.Size(free.Value)} free on {drive}");
            checks.Add(new(room, (room ? Loc.T("可用空间：", "Free space: ") : Loc.T("空间不足：", "Not enough space: ")) + sizes));
        }
        checks.Add(Writable(to));
        bool there = Reachable(to);
        if (!there) checks.Add(new(true, Loc.T("文件夹不存在，迁移时新建", "The folder does not exist; the move makes it")));
        else if (part is null)
            checks.Add(DataHome.CanHoldData(to) ? new(true, Loc.T("文件夹为空，或是 BrimDeck 的数据文件夹", "The folder is empty, or holds BrimDeck's data"))
                : new(false, Loc.T("文件夹中有其他文件。数据位置中的所有文件都会随数据迁移，卸载时也会一并删除，请选择空文件夹或新文件夹",
                    "The folder holds other files. Everything in the data folder moves with the data and is deleted with it on uninstall; choose an empty or new folder")));
        checks.Add(Overlap(part, from, to));
        // A folder inside the install folder is fine: installs and updates replace only BrimDeck's own files. The install folder
        // itself is not, nor, for the data folder, one holding it, as everything in the data folder moves with the data.
        string install = AppContext.BaseDirectory;
        bool linked = false;
        try { linked = there && (new DirectoryInfo(to).Attributes & FileAttributes.ReparsePoint) != 0; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (linked) checks.Add(new(false, Loc.T("这个文件夹是链接，不能使用", "This folder is a link and cannot be used")));
        else if (DataHome.Same(to, install)) checks.Add(new(false, Loc.T("不能使用 BrimDeck 的安装目录本身，可以使用其中的文件夹", "BrimDeck's install folder itself cannot be used; a folder inside it can")));
        else if (part is null && DataHome.Within(install, to)) checks.Add(new(false, Loc.T("不能使用包含 BrimDeck 安装目录的文件夹", "A folder that holds BrimDeck's install folder cannot be used")));
        else checks.Add(new(true, Loc.T("不是链接，也不是 BrimDeck 的安装目录", "Not a link, and not BrimDeck's install folder")));

        bool existing = false; DateTime? saved = null; long existingSize = 0;
        try
        {
            if (!DataHome.Same(from, to) && Directory.Exists(to))
            {
                if (part is { } kept) existing = DataHome.Names(kept).Any(name => File.Exists(Path.Combine(to, name)) || Directory.Exists(Path.Combine(to, name)));
                else existing = DataMove.Entries(to, null, DataHome.StaysHome).Count > 0;
                if (existing)
                {
                    existingSize = Math.Max(0, FolderSize(to, names));
                    string settings = Path.Combine(to, "settings.json");
                    if (part is null && File.Exists(settings)) saved = File.GetLastWriteTime(settings);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return new(checks, existing, saved, existingSize);
    }

    // The new place against the folders the data is in now: neither inside one nor holding one. The data folder is checked
    // against where it is and every part kept apart (a part's folder holds only its own names, so the data folder cannot share it);
    // a part only against the data folder, which it may also be put back in. A failure says which folder it meets, and how.
    private static DataCheck Overlap(DataPart? part, string from, string to)
    {
        var folders = new List<(string Folder, string Name)>();
        if (part is null)
        {
            folders.Add((from, Loc.T("当前数据位置", "the current data folder")));
            foreach (var (apart, folder) in DataHome.Places.Parts) folders.Add((folder, Loc.T($"“{PartName(apart)}”单独设置的位置", $"the folder the {PartName(apart).ToLowerInvariant()} are kept in")));
        }
        else if (!DataHome.Same(to, DataHome.Root)) folders.Add((DataHome.Root, Loc.T("数据位置", "the data folder")));
        foreach (var (folder, name) in folders)
        {
            if (DataHome.Same(folder, from) && DataHome.Same(to, from)) continue;
            if (DataHome.Same(to, folder)) return new(false, Loc.T($"新位置就是{name}", $"The new place is {name}"));
            if (DataHome.Within(to, folder)) return new(false, Loc.T($"新位置在{name}之内", $"The new place is inside {name}"));
            if (DataHome.Within(folder, to)) return new(false, Loc.T($"新位置包含{name}", $"The new place holds {name}"));
        }
        return new(true, part is null
            ? DataHome.Places.Parts.Count > 0 ? Loc.T("不在当前数据位置和各项单独设置的位置之内，也不包含它们", "Neither inside the current data folder or a part's own folder, nor holding one")
                : Loc.T("不在当前数据位置之内，也不包含当前数据位置", "Neither inside the current data folder nor holding it")
            : Loc.T("不在数据位置之内，也不包含数据位置", "Neither inside the data folder nor holding it"));
    }

    // Writing is tried in the target itself: made if missing, then removed again with the folders above it made for it.
    private static DataCheck Writable(string to)
    {
        string? had = null;
        try
        {
            had = Native.DiskSpace.Existing(to);
            Directory.CreateDirectory(to);
            string probe = Path.Combine(to, ".brimdeck-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return new(true, Loc.T("可以写入", "Can be written to"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(false, ex is UnauthorizedAccessException ? Loc.T("无法写入：没有权限", "Cannot be written to: access denied") : Loc.T("无法写入：", "Cannot be written to: ") + ex.Message.Trim().TrimEnd('.', '。'));
        }
        finally
        {
            if (had is not null)
                for (string? at = to; at is not null && !DataHome.Same(at, had); at = Path.GetDirectoryName(at)) DataMove.RemoveIfEmpty(at);
        }
    }

    // The folder a move goes to, from what was chosen or typed; null when it is not a full path. A part put in the data folder
    // follows it.
    private static string? DataTargetPath(DataPart? part, string text)
    {
        string? to = DataHome.FullPath(text);
        return to is not null && part is not null && DataHome.Same(to, DataHome.Root) ? DataHome.Root : to;
    }

    // The window that says where the data goes, checks the place and starts the move. The new place can be edited; it is
    // checked again once typing stops.
    private void AskDataMove(DataPart? part, string chosen)
    {
        string from = part is { } p ? DataHome.Folder(p) : DataHome.Root;
        string title = part is { } named ? Loc.T($"更改{PartName(named)}的位置", $"Move the {PartName(named).ToLowerInvariant()}") : Loc.T("更改数据位置", "Change the data folder");
        var shell = SyncDialog(title, 480);
        // Laid out on whole device pixels, as the settings window is: each check's letters are drawn from a baseline rounded to a
        // pixel, and MarkedLine centers the tick or cross on them as drawn from where the line starts. Started between pixels, the
        // letters came out up to a pixel lower than the mark's middle.
        shell.Window.UseLayoutRounding = true;
        var body = shell.Body;
        FrameworkElement PathBox(string label, string path)
        {
            var box = new StackPanel { Margin = new Thickness(0, body.Children.Count == 0 ? 0 : 14, 0, 0) };
            box.Children.Add(TextLine(label, 12, TextSecondary));
            var value = TextLine(path, 12.5, TextPrimary); value.TextWrapping = TextWrapping.Wrap;
            box.Children.Add(new Border { Background = UI.Brush(_palette.Inset), BorderBrush = UI.Brush(_palette.Border), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7, 10, 7), Margin = new Thickness(0, 6, 0, 0), Child = value });
            return box;
        }
        body.Children.Add(PathBox(Loc.T("当前位置", "Now"), from));
        var newPlace = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        newPlace.Children.Add(TextLine(Loc.T("新位置", "New place"), 12, TextSecondary));
        var input = new TextBox { Style = (Style)FindResource("SettingsField"), Height = 33, FontSize = 12.5, Padding = new Thickness(9, 0, 9, 0),
            Text = DataTargetPath(part, chosen) ?? chosen };
        AutomationProperties.SetName(input, Loc.T("新位置", "New place"));
        var browse = ActionButton(Loc.T("浏览…", "Browse…"), () => { }); browse.Style = (Style)FindResource("SettingsOutlineButton"); browse.Margin = new Thickness(8, 0, 0, 0);
        AutomationProperties.SetName(browse, Loc.T("浏览新位置", "Browse for the new place"));
        var inputRow = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        inputRow.ColumnDefinitions.Add(new ColumnDefinition()); inputRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        inputRow.Children.Add(input); Grid.SetColumn(browse, 1); inputRow.Children.Add(browse);
        newPlace.Children.Add(inputRow);
        body.Children.Add(newPlace);
        var checks = new StackPanel();
        var checkCard = new Border { Background = UI.Brush(_palette.Inset), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Margin = new Thickness(0, 14, 0, 0), Child = checks };
        AutomationProperties.SetLiveSetting(checks, AutomationLiveSetting.Polite);
        body.Children.Add(checkCard);
        var keep = new CheckBox { Content = TextLine(Loc.T("迁移后保留原位置的文件", "Keep the files in the old place"), 12.5, TextPrimary), Margin = new Thickness(0, 14, 0, 0), IsChecked = false };
        body.Children.Add(keep);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = ActionButton(Loc.T("取消", "Cancel"), shell.Window.Close); cancel.Style = (Style)FindResource("SettingsOutlineButton");
        var go = ActionButton(Loc.T("迁移并重启", "Move and restart"), () => { }, true); go.Margin = new Thickness(8, 0, 0, 0); go.IsEnabled = false;
        buttons.Children.Add(cancel); buttons.Children.Add(go);
        body.Children.Add(buttons);
        DataTarget? target = null;
        string? to = null;
        int round = 0;
        go.Click += (_, _) =>
        {
            if (target is null || to is null) return;
            var request = new DataMoveRequest { Kind = part is null ? "root" : "part", Part = part, From = from, To = to, KeepOld = keep.IsChecked == true, Mode = "move", Theme = S.Theme.ToString(), Language = S.Language };
            if (target.Existing) AskExisting(shell, part, request, target);
            else StartDataMove(shell.Window, request);
        };
        // Each check is a round; one that comes back after the text changed again is dropped.
        void Check()
        {
            int mine = ++round;
            target = null; go.IsEnabled = false;
            checks.Children.Clear();
            to = DataTargetPath(part, input.Text);
            if (to is null)
            {
                checks.Children.Add(CheckLine(new(false, Loc.T(@"请输入完整的文件夹路径，例如 D:\BrimDeck", @"Enter a full folder path, such as D:\BrimDeck"))));
                return;
            }
            // The window opens on the current place: nothing to check until another is typed or chosen.
            if (DataHome.Same(to, from))
            {
                var hint = TextLine(Loc.T("输入新位置，或点击“浏览…”选择文件夹。文件夹不存在时自动新建。", "Type the new place, or choose a folder with Browse…. A folder that does not exist is made."), 12, TextSecondary);
                hint.TextWrapping = TextWrapping.Wrap; checks.Children.Add(hint);
                return;
            }
            checks.Children.Add(TextLine(Loc.T("正在检查新位置…", "Checking the new place…"), 12, TextSecondary));
            string place = to;
            _ = Task.Run(() => CheckDataTarget(part, from, place)).ContinueWith(task =>
            {
                if (mine != round) return;
                checks.Children.Clear();
                if (!task.IsCompletedSuccessfully) { checks.Children.Add(CheckLine(new(false, Loc.T("无法检查新位置", "The new place could not be checked")))); return; }
                target = task.Result;
                foreach (var check in target.Checks) checks.Children.Add(CheckLine(check));
                go.IsEnabled = target.Checks.All(check => check.Ok);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        var typing = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        typing.Tick += (_, _) => { typing.Stop(); Check(); };
        input.TextChanged += (_, _) =>
        {
            // Until the check of what was typed comes back, nothing can start.
            round++; target = null; go.IsEnabled = false;
            typing.Stop(); typing.Start();
        };
        input.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) { typing.Stop(); Check(); e.Handled = true; } };
        browse.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = part is { } chosenPart ? Loc.T($"选择{PartName(chosenPart)}的位置", $"Choose where to keep the {PartName(chosenPart).ToLowerInvariant()}") : Loc.T("选择数据位置", "Choose the data folder"),
            };
            // Starts at the folder in the box, or the nearest one above it that exists.
            if (DataHome.FullPath(input.Text) is { } typed && Native.DiskSpace.Existing(typed) is { } near) dialog.InitialDirectory = near;
            if (dialog.ShowDialog(shell.Window) != true) return;
            input.Text = dialog.FolderName;
            input.CaretIndex = input.Text.Length;
            typing.Stop(); Check();
        };
        shell.Window.Closed += (_, _) => typing.Stop();
        Check();
        shell.Window.ShowModal();
    }

    private FrameworkElement CheckLine(DataCheck check)
    {
        // Both marks are drawn about the middle of their 14 DIP box (the tick spans 4.3 to 9.7, the cross 4 to 10); MarkedLine puts
        // that middle on the middle of the first line's letters.
        var mark = new System.Windows.Shapes.Path { Width = 14, Height = 14, StrokeThickness = 1.6, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round, Data = Geometry.Parse(check.Ok ? "M 3,7.1 L 5.6,9.7 L 11,4.3" : "M 4,4 L 10,10 M 10,4 L 4,10"),
            Stroke = UI.Brush(check.Ok ? _palette.Positive : _palette.Negative) };
        var text = TextLine(check.Text, 12, check.Ok ? TextPrimary : _palette.Negative); text.TextWrapping = TextWrapping.Wrap;
        return new MarkedLine(mark, text, 8) { Margin = new Thickness(0, 3, 0, 3) };
    }

    // The new place already holds data: use it, or put it aside and move the current data there.
    private void AskExisting(SyncDialogShell shell, DataPart? part, DataMoveRequest request, DataTarget target)
    {
        string title = part is null ? Loc.T("新位置已有 BrimDeck 数据", "The new place already has BrimDeck data") : Loc.T("新位置已有这一项的数据", "The new place already has this part's data");
        var body = new StackPanel();
        string what = target.Saved is { } saved
            ? Loc.T($"{request.To} 中已有一份 BrimDeck 数据：设置最后保存于 {saved:yyyy-MM-dd HH:mm}，共 {DataMoveWindow.Size(target.ExistingSize)}。它可能来自重装系统之前，或另一台电脑。",
                $"{request.To} already holds BrimDeck data: settings last saved {saved:yyyy-MM-dd HH:mm}, {DataMoveWindow.Size(target.ExistingSize)} in all. It may be from before Windows was reinstalled, or from another PC.")
            : Loc.T($"{request.To} 中已有数据，共 {DataMoveWindow.Size(target.ExistingSize)}。", $"{request.To} already holds data, {DataMoveWindow.Size(target.ExistingSize)} in all.");
        var intro = TextLine(what, 12.5, TextPrimary); intro.TextWrapping = TextWrapping.Wrap; body.Children.Add(intro);
        var legend = TextLine(Loc.T("选择使用哪一份数据", "Which data to use"), 12, TextSecondary); legend.Margin = new Thickness(0, 14, 0, 8); body.Children.Add(legend);
        RadioButton Option(string head, string detail, bool chosen)
        {
            var content = new StackPanel();
            content.Children.Add(TextLine(head, 13, TextPrimary, FontWeights.SemiBold));
            var line = TextLine(detail, 12, TextSecondary); line.TextWrapping = TextWrapping.Wrap; content.Children.Add(line);
            var option = new RadioButton { Content = content, IsChecked = chosen, GroupName = "DataExisting", Margin = new Thickness(0, 0, 0, 10), VerticalContentAlignment = VerticalAlignment.Top };
            AutomationProperties.SetName(option, head);
            body.Children.Add(option);
            return option;
        }
        var use = Option(Loc.T("使用新位置中的数据", "Use the data in the new place"), Loc.T("当前数据不迁移，保留在原位置，不会删除。", "The current data is not moved; it stays where it is and is not deleted."), true);
        string aside = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(request.To)) + $".replaced-{DateTime.Now:yyyyMMdd}";
        Option(Loc.T("用当前数据替换", "Replace it with the current data"), part is null
            ? Loc.T($"新位置中原有的数据先移到旁边的 {aside} 文件夹保留，再迁移当前数据。", $"The data in the new place first moves to the {aside} folder beside it and is kept there; then the current data moves in.")
            : Loc.T($"新位置中原有的这一项数据先改名（名称后加上 .replaced-{DateTime.Now:yyyyMMdd}）保留，再迁移当前数据。", $"This part's data in the new place is first renamed (with .replaced-{DateTime.Now:yyyyMMdd} added) and kept; then the current data moves in."), false);
        var restart = TextLine(Loc.T("两种方式都需要重启 BrimDeck。", "Either way BrimDeck restarts."), 12, TextSecondary); restart.Margin = new Thickness(0, 4, 0, 0); body.Children.Add(restart);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = ActionButton(Loc.T("取消", "Cancel"), shell.Window.Close); cancel.Style = (Style)FindResource("SettingsOutlineButton");
        var go = ActionButton(Loc.T("继续", "Continue"), () => StartDataMove(shell.Window, request with { Mode = use.IsChecked == true ? "use" : "replace" }), true);
        go.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(cancel); buttons.Children.Add(go); body.Children.Add(buttons);
        shell.Window.Title = title;
        shell.Window.Content = SyncDialogFrame(title, body, shell.Window.Close);
    }

    private void StartDataMove(Window dialog, DataMoveRequest request)
    {
        if (!DataMover.Start(request))
        {
            dialog.Close();
            SaveStatus(Loc.T("无法开始迁移，数据保持原样。", "The move could not start; the data is unchanged."), true);
            return;
        }
        dialog.Close();
        _app.ExitApplication();
    }

    // ---- After a move ----

    // BrimDeck opened again after a move: the About page, and what failed or was left behind.
    internal void ShowDataMoveResult(DataMoveResult result)
    {
        _dataOpen = result.Kind == "part";
        ShowPage(7);
        if (!result.Ok) ShowMoveFailed(result);
        else if (DataHome.Places.Leftover is not null) ShowLeftover(result);
    }

    private static string MoveReason(DataMoveResult result)
    {
        string file = result.File;
        string drive = Path.GetPathRoot(result.To)?.TrimEnd('\\') ?? "";
        string named = drive.Length == 2 && drive[1] == ':' ? drive[..1] + " 盘" : drive;
        return result.Reason switch
        {
            DataMove.DiskFull => Loc.T($"{named}空间不足。", $"{drive} is full.") + (result.Needed > 0 ? Loc.T($"还需要约 {DataMoveWindow.Size(result.Needed)}。", $" About {DataMoveWindow.Size(result.Needed)} more is needed.") : "")
                + (file.Length > 0 ? Loc.T($"出错的文件：{file}", $" Failed at: {file}") : ""),
            DataMove.InUse => Loc.T($"文件正被其他程序使用：{file}", $"A file is in use by another program: {file}"),
            DataMove.Denied => Loc.T($"拒绝访问：{(file.Length > 0 ? file : result.To)}", $"Access denied: {(file.Length > 0 ? file : result.To)}"),
            DataMove.Missing => Loc.T("找不到新位置，可能是磁盘被拔出或网络位置断开。", "The new place cannot be found. A drive may have been unplugged, or a network location disconnected."),
            DataMove.Mismatch => Loc.T($"核对时发现复制的文件与原文件大小不一致：{file}", $"A copy does not match its original in size: {file}"),
            DataMove.Exists => Loc.T($"新位置已有同名文件：{file}", $"The new place already has a file of the same name: {file}"),
            "busy" => Loc.T("BrimDeck 没有在 60 秒内关闭。", "BrimDeck did not close within 60 seconds."),
            "source-unavailable" => Loc.T($"无法读取原位置 {file}。请检查磁盘连接和读取权限。", $"Cannot read the original folder {file}. Check the drive and read permissions."),
            _ => result.Detail.Length > 0 ? result.Detail : Loc.T("发生了未知错误。", "Something unexpected went wrong."),
        };
    }

    private void ShowMoveFailed(DataMoveResult result)
    {
        string title = Loc.T("迁移失败，已退回原位置", "The move failed; the data stays where it was");
        var shell = SyncDialog(title, 480);
        var body = shell.Body;
        var first = TextLine(Loc.T($"BrimDeck 继续使用原位置 {result.From}，其中的数据没有改动。", $"BrimDeck goes on using {result.From}; the data there is unchanged."), 12.5, TextPrimary);
        first.TextWrapping = TextWrapping.Wrap; body.Children.Add(first);
        var reason = new StackPanel();
        reason.Children.Add(TextLine(Loc.T("原因", "Why"), 11.5, _palette.Negative));
        string why = MoveReason(result);
        var whyText = TextLine(why, 12.5, TextPrimary); whyText.TextWrapping = TextWrapping.Wrap; whyText.Margin = new Thickness(0, 2, 0, 0);
        reason.Children.Add(whyText);
        body.Children.Add(new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 12), Margin = new Thickness(0, 14, 0, 0),
            Background = UI.Brush(_palette.Dark ? "#3A2024" : "#FBEDEE"), Child = reason });
        string copied = result.Copied == 0 || result.Mode == "use" ? "" : result.UndoLeft > 0
            ? Loc.T($"新位置 {result.To} 还有 {result.UndoLeft} 个已复制的文件没有删除，可以手动删除。", $"{result.UndoLeft} copied files could not be deleted from {result.To}; you can delete them yourself.")
            : Loc.T($"已复制到 {result.To} 的文件已删除。", $"The files copied to {result.To} were deleted.");
        if (copied.Length > 0) { var note = TextLine(copied, 12, TextSecondary); note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 14, 0, 0); body.Children.Add(note); }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var copy = ActionButton(Loc.T("复制错误信息", "Copy the details"), () =>
        {
            try { Clipboard.SetText($"{title}\n{why}\n{result.From} → {result.To}\n{result.Reason} {result.File} {result.Detail}".Trim()); } catch (System.Runtime.InteropServices.COMException) { }
        });
        copy.Style = (Style)FindResource("SettingsOutlineButton");
        var ok = ActionButton(Loc.T("确定", "OK"), shell.Window.Close, true); ok.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(copy); buttons.Children.Add(ok); body.Children.Add(buttons);
        shell.Window.ShowModal();
    }

    private static string LeftoverReason(string reason) => reason switch
    {
        DataMove.InUse => Loc.T("文件正被其他程序使用", "In use by another program"),
        DataMove.Denied => Loc.T("拒绝访问", "Access denied"),
        DataMove.Missing => Loc.T("找不到文件", "Not found"),
        _ => Loc.T("无法删除", "Could not be deleted"),
    };

    // The files the move could not delete from the old place: open it, delete them again, or later.
    private void ShowLeftover(DataMoveResult? result)
    {
        if (DataHome.Places.Leftover is not { } leftover) return;
        string title = Loc.T("数据已迁移，原位置有文件未删除", "Moved; some files stay in the old place");
        var shell = SyncDialog(title, 480);
        var body = shell.Body;
        long size = leftover.Files.Sum(file => { try { var info = new FileInfo(Path.Combine(leftover.Folder, file.Path)); return info.Exists ? info.Length : 0; } catch (Exception) { return 0; } });
        string now = result?.Kind == "part" && result.Part is { } part ? DataHome.Folder(part) : DataHome.Root;
        var intro = TextLine(Loc.T($"BrimDeck 现在使用 {now}。原位置 {leftover.Folder} 有 {leftover.Files.Count} 个文件没有删除，仍占用 {DataMoveWindow.Size(size)}：",
            $"BrimDeck now uses {now}. {leftover.Files.Count} files in {leftover.Folder} could not be deleted and still take {DataMoveWindow.Size(size)}:"), 12.5, TextPrimary);
        intro.TextWrapping = TextWrapping.Wrap; body.Children.Add(intro);
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var file in leftover.Files.Take(8))
        {
            var row = new Grid { MinHeight = 30 };
            row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = TextLine(file.Path, 12, TextPrimary); name.TextTrimming = TextTrimming.CharacterEllipsis; name.VerticalAlignment = VerticalAlignment.Center; name.ToolTip = file.Path;
            var why = TextLine(LeftoverReason(file.Reason), 12, TextSecondary); why.VerticalAlignment = VerticalAlignment.Center; why.Margin = new Thickness(12, 0, 0, 0);
            Grid.SetColumn(why, 1); row.Children.Add(name); row.Children.Add(why);
            list.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
            list.Children.Add(row);
        }
        if (leftover.Files.Count > 8)
        {
            list.Children.Add(new Border { Height = 1, Background = UI.Brush(_palette.RowDivider) });
            var more = TextLine(Loc.T($"还有 {leftover.Files.Count - 8} 个", $"{leftover.Files.Count - 8} more"), 12, TextSecondary); more.Margin = new Thickness(0, 6, 0, 0); list.Children.Add(more);
        }
        body.Children.Add(list);
        var note = TextLine(Loc.T("这些文件已不再使用，可以手动删除。删除之前，关于页的“数据存储”中会一直显示这条提醒；下次启动时也会自动重试删除。",
            "These files are no longer used and can be deleted by hand. Until then the About page's data storage shows this; BrimDeck also tries again at its next start."), 12, TextSecondary);
        note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(0, 12, 0, 0); body.Children.Add(note);
        var status = TextLine("", 12, _palette.Negative); status.TextWrapping = TextWrapping.Wrap; status.Margin = new Thickness(0, 8, 0, 0); status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        body.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var open = ActionButton(Loc.T("打开原位置", "Open the old place"), () => OpenDataFolder(leftover.Folder)); open.Style = (Style)FindResource("SettingsOutlineButton");
        var later = ActionButton(Loc.T("稍后", "Later"), shell.Window.Close); later.Style = (Style)FindResource("SettingsOutlineButton"); later.Margin = new Thickness(8, 0, 0, 0);
        Button? again = null;
        again = ActionButton(Loc.T("重试删除", "Delete again"), async () =>
        {
            again!.IsEnabled = false;
            int left = await DeleteLeftoverAsync(null);
            if (left == 0) shell.Window.Close();
            else { status.Text = Loc.T($"仍有 {left} 个文件无法删除。", $"{left} files still cannot be deleted."); status.Visibility = Visibility.Visible; again.IsEnabled = true; }
        }, true);
        again.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(open); buttons.Children.Add(later); buttons.Children.Add(again); body.Children.Add(buttons);
        shell.Window.ShowModal();
    }

    // Deletes the leftover files again and shows the About page as it now is; returns how many stay.
    private async Task<int> DeleteLeftoverAsync(Action? done)
    {
        if (DataHome.Places.Leftover is not { } leftover) return 0;
        var left = await Task.Run(() => DataMove.DeleteAgain(leftover));
        try { DataHome.Save(DataHome.Places with { Leftover = left.Count > 0 ? leftover with { Files = left } : null }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (_page == 7) ShowPage(7);
        done?.Invoke();
        return left.Count;
    }
}
