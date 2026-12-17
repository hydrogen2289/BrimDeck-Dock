using System.IO;
using System.Windows;
using System.Windows.Controls;
using BrimDeck.Core;

namespace BrimDeck;

// The data folder at start (About › 数据存储): one the user moved the data to that cannot be reached now (a drive not plugged
// in) is asked about before anything is read, so BrimDeck never starts an empty copy in its place.
internal static class DataStartup
{
    public const string DeleteSwitch = "--delete-data";

    // Read before any settings or services can create data in the default folder.
    public static bool Load()
    {
        while (true)
        {
            if (!DataHome.TryLoad(out var error))
            {
                if (Retry(DataHome.PlacePath, error)) continue;
                return false;
            }
            if (DataHome.Places.Root is not { } root) return true;
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.Directory) != 0) return true;
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or DriveNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Retry(root, ex)) continue;
                return false;
            }
            var dialog = new DataUnavailableDialog(root);
            dialog.ShowModal();
            switch (dialog.Choice)
            {
                case DataUnavailableDialog.Answer.Retry: continue;
                case DataUnavailableDialog.Answer.Default:
                    try { DataHome.Save(DataHome.Places with { Root = null }); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (Retry(DataHome.PlacePath, ex, saving: true)) continue;
                        return false;
                    }
                    return true;
                default: return false;
            }
        }
    }

    private static bool Retry(string path, Exception error, bool saving = false)
    {
        Loc.Use(Loc.SystemLanguage());
        string reason = error is InvalidDataException
            ? Loc.T("数据位置配置文件已损坏或格式不正确。请检查文件内容。", "The data location file is damaged or invalid. Check its contents.")
            : DataMove.Reason(error) switch
            {
                DataMove.Denied => saving
                    ? Loc.T("当前用户没有写入权限。请检查文件和文件夹的权限。", "You do not have write access. Check the file and folder permissions.")
                    : Loc.T("当前用户没有读取权限。请检查文件和文件夹的权限。", "You do not have read access. Check the file and folder permissions."),
                DataMove.InUse => Loc.T("文件正被其他程序占用。请关闭占用它的程序。", "Another program is using the file. Close that program."),
                _ => error.Message,
            };
        string title = saving ? Loc.T("无法保存数据位置配置", "Could not save the data location")
            : Loc.T("无法读取数据位置", "Could not read the data location");
        string text = Loc.T($"BrimDeck 暂时无法启动。{reason}\n\n{path}\n\n数据位置未更改。解决问题后请重试，或选择“取消”退出。",
            $"BrimDeck cannot start. {reason}\n\n{path}\n\nThe data location is unchanged. Fix the problem and retry, or cancel to exit.");
        return MessageBox.Show(text, title, MessageBoxButton.RetryCancel, MessageBoxImage.Warning) == MessageBoxResult.Retry;
    }

    internal static string FolderProblem(Exception error) => DataMove.Reason(error) switch
    {
        DataMove.Denied => Loc.T("当前用户没有读取权限。", "You do not have read access."),
        DataMove.Missing => Loc.T("找不到文件夹或磁盘。", "The folder or drive could not be found."),
        _ => error.Message,
    };

    // A disconnected optional drive must not delay startup or change where that part is stored.
    internal static async Task CheckParts(CancellationToken stop)
    {
        var parts = DataHome.Places.Parts;
        if (parts.Count == 0) return;
        var errors = await Task.Run(() => parts.Select(pair =>
            (pair.Key, pair.Value, Error: DataHome.FolderError(pair.Value))).Where(p => p.Error is not null).ToList());
        if (stop.IsCancellationRequested || errors.Count == 0) return;
        var details = string.Join("\n\n", errors.Select(p =>
            $"{SettingsWindow.PartName(p.Key)}\n{p.Value}\n{FolderProblem(p.Error!)} {SettingsWindow.PartPaused(p.Key)}"));
        MessageBox.Show(Loc.T($"部分数据位置暂时无法访问，原路径已保留。\n\n{details}\n\n可在“设置 → 关于 → 数据存储”中检查这些位置。",
            $"Some data folders are unavailable. Their paths have been kept.\n\n{details}\n\nCheck them in Settings → About → Data storage."),
            "BrimDeck", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

}

// Asked at start when the data folder cannot be reached: try again, go back to the default folder, or leave BrimDeck closed.
internal sealed class DataUnavailableDialog : ControlDialog
{
    public enum Answer { Exit, Default, Retry }
    public Answer Choice { get; private set; } = Answer.Exit;

    public DataUnavailableDialog(string root) : base(SettingsTheme.System, LocalizedTitle())
    {
        ShowInTaskbar = true;
        string drive = Path.GetPathRoot(root) ?? "";
        bool noDrive = drive.Length > 0 && !Directory.Exists(drive);
        Add(noDrive
            ? Loc.T($"BrimDeck 的数据保存在 {root}，但现在找不到 {drive.TrimEnd('\\').TrimEnd(':')} 盘，可能是移动硬盘没有接入或网络位置没有连接。为避免在别处生成一份空白数据，BrimDeck 暂不启动。",
                $"BrimDeck keeps its data in {root}, but drive {drive.TrimEnd('\\')} cannot be found now. A removable drive may be unplugged, or a network location disconnected. BrimDeck does not start, so that no empty data is made elsewhere.")
            : Loc.T($"BrimDeck 的数据保存在 {root}，但现在找不到这个文件夹。为避免在别处生成一份空白数据，BrimDeck 暂不启动。",
                $"BrimDeck keeps its data in {root}, but this folder cannot be found now. BrimDeck does not start, so that no empty data is made elsewhere."), 14, 13, Palette.Primary);
        var notice = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 12, 14, 12), Margin = new Thickness(0, 16, 0, 0), Background = UI.Brush(Palette.Inset) };
        notice.Child = Text(Loc.T($"选择“改回默认位置”后，BrimDeck 使用 {DataHome.Default} 中的数据；那里没有数据时，从初始设置开始。{root} 中的数据不会改动，可以之后在“关于”页重新选择它。",
            $"With \"Use the default place\", BrimDeck uses the data in {DataHome.Default}, starting from the initial settings if there is none. The data in {root} is left as it is; you can choose it again later on the About page."), 12, Palette.Secondary);
        Body.Children.Add(notice);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        Button Make(string text, Answer answer, bool primary)
        {
            var button = new Button { Content = text, Style = (Style)FindResource(primary ? "ControlDialogPrimaryButton" : "ControlDialogButton"), Margin = new Thickness(10, 0, 0, 0) };
            button.Click += (_, _) => { Choice = answer; Close(); };
            buttons.Children.Add(button);
            return button;
        }
        var exit = Make(Loc.T("退出", "Exit"), Answer.Exit, false); exit.IsCancel = true; exit.Margin = new Thickness(0);
        Make(Loc.T("改回默认位置", "Use the default place"), Answer.Default, false);
        var retry = Make(Loc.T("重试", "Try again"), Answer.Retry, true);
        Body.Children.Add(buttons);
        Content = new Border { Background = UI.Brush(Palette.Surface), Padding = new Thickness(28, 24, 28, 24), Child = Body };
        Loaded += (_, _) => retry.Focus();
    }

    // Asked before the settings are read: in the language of Windows, as a first start is.
    private static string LocalizedTitle()
    {
        Loc.Use(Loc.SystemLanguage());
        return Loc.T("无法访问数据位置", "The data folder cannot be reached");
    }
}
