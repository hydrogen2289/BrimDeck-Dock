using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock's application menu reads the application's recent and frequent destinations from the shell's
// Application Document Lists (IApplicationDocumentLists, CLSID_ApplicationDocumentLists): the same "Recent" and
// "Frequent" lists Windows' own jump list shows for a taskbar button. PixelPerch's dock offers the same two, plus
// the app's pinned tasks, which live in the shell's link data files and are not read here.
// Every call is best-effort: an application without a list, or a shell that refuses, simply yields nothing.
internal static class DockJumpList
{
    internal sealed record Entry(string Label, string Launch, string FilePath);
    internal sealed record Section(string Title, IReadOnlyList<Entry> Entries);

    private const int MaxPerList = 5, AppDocListRecent = 0, AppDocListFrequent = 1;
    private const int SigdnNormalDisplay = 0, SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000), SigdnFileSysPath = unchecked((int)0x80058000);

    // Recent and then frequent destinations for an application, each up to five; frequent ones already in recent
    // are left out. Empty when the application has neither.
    public static IReadOnlyList<Section> For(DockItem item)
    {
        IReadOnlyList<Section> none = [];
        try
        {
            var classId = Type.GetTypeFromCLSID(ApplicationDocumentListsClass);
            if (classId is null || Activator.CreateInstance(classId) is not IApplicationDocumentLists lists) return none;
            try
            {
                foreach (string appId in Candidates(item))
                {
                    if (lists.SetAppID(appId) != 0) continue;
                    var recent = Read(lists, AppDocListRecent);
                    var frequent = Read(lists, AppDocListFrequent);
                    if (recent.Count == 0 && frequent.Count == 0) continue;
                    var fresh = frequent.Where(entry => !recent.Any(seen => seen.Launch.Equals(entry.Launch, StringComparison.OrdinalIgnoreCase))).ToList();
                    var sections = new List<Section>();
                    if (recent.Count > 0) sections.Add(new Section("最近", recent));
                    if (fresh.Count > 0) sections.Add(new Section("常用", fresh));
                    return sections;
                }
            }
            finally { Marshal.ReleaseComObject(lists); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or NotSupportedException or TypeLoadException) { }
        return none;
    }

    // The AppUserModelIDs to ask, the application's own first: the id of its window or pin, then its executable
    // as the shell names it (under a known folder's GUID, then as the full path). Explorer answers to its own id.
    internal static IEnumerable<string> Candidates(DockItem item)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        void Add(string? id)
        {
            id = (id ?? "").Trim();
            if (id.Length > 0 && seen.Add(id)) ids.Add(id);
        }
        foreach (string variant in IdVariants(item.AppId)) Add(variant);
        if (IsExplorer(item.ExePath) || IsExplorer(item.Target)) Add("Microsoft.Windows.Explorer");
        if (item.Target.StartsWith(DockModel.AppsFolderPrefix, StringComparison.OrdinalIgnoreCase))
            foreach (string variant in IdVariants(item.Target[DockModel.AppsFolderPrefix.Length..])) Add(variant);
        string exe = item.ExePath.Length > 0 ? item.ExePath : item.Target;
        if (exe.Length > 0 && !exe.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            Add(KnownFolderId(exe));
            Add(exe);
        }
        return ids;
    }

    // "Package!App" ids are asked whole first, then cut at each '!' as packaged applications register shorter ids.
    private static IEnumerable<string> IdVariants(string? appId)
    {
        string id = (appId ?? "").Trim();
        if (id.Length == 0) yield break;
        yield return id;
        for (int cut = id.LastIndexOf('!'); cut > 0; cut = id.LastIndexOf('!', cut - 1)) yield return id[..cut];
    }

    private static bool IsExplorer(string path) =>
        path.Length > 0 && Path.GetFileName(path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);

    // A path under a known folder as the shell's implicit AppID writes it: "{GUID}\rest" (UserProgramFiles under
    // LocalAppData first, the longest folder winning). Anything else is returned as given.
    internal static string KnownFolderId(string path)
    {
        if (path.Length == 0 || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return path;
        try
        {
            string full = Path.GetFullPath(path);
            foreach (var (folder, id) in KnownFolders)
            {
                if (full.Length == folder.Length && full.Equals(folder, StringComparison.OrdinalIgnoreCase)) return id;
                if (full.Length > folder.Length && full.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && full[folder.Length] == '\\')
                    return id + full[folder.Length..];
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return path;
    }

    private static readonly (string Folder, string Id)[] KnownFolders = BuildKnownFolders();

    private static (string Folder, string Id)[] BuildKnownFolders()
    {
        var list = new List<(string, string)>();
        void Add(string? folder, string id)
        {
            folder = (folder ?? "").TrimEnd('\\');
            if (folder.Length > 0) list.Add((folder, id));
        }
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "{F38BF404-1D43-42F2-9305-67DE0B28FC23}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.System), "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.SystemX86), "{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "{905E63B6-C1BF-494E-B29C-65B732D3D21A}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}");
        Add(local.Length > 0 ? Path.Combine(local, "Programs") : null, "{5CD7AEE2-2219-4A67-B85D-6C9CE15660CB}");
        Add(local, "{F1B32785-6FBA-4FCF-9D55-7B8E7F157091}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "{3EB685DB-65F9-4CF6-A03A-E3EF65729F3D}");
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "{5E6C858F-0E22-4760-9AFE-EA3317B67173}");
        list.Sort((a, b) => b.Item1.Length.CompareTo(a.Item1.Length));
        return [.. list];
    }

    private static List<Entry> Read(IApplicationDocumentLists lists, int kind)
    {
        var entries = new List<Entry>();
        var arrayId = typeof(IObjectArray).GUID;
        if (lists.GetList(kind, MaxPerList, ref arrayId, out var array) != 0 || array is null) return entries;
        try
        {
            if (array.GetCount(out uint count) != 0) return entries;
            for (uint i = 0; i < count && entries.Count < MaxPerList; i++)
            {
                var itemId = typeof(IShellItem).GUID;
                if (array.GetAt(i, ref itemId, out object? item) != 0 || item is not IShellItem shell) continue;
                try
                {
                    string label = DisplayName(shell, SigdnNormalDisplay).Trim();
                    string path = DisplayName(shell, SigdnFileSysPath);
                    string launch = path.Length > 0 ? path : DisplayName(shell, SigdnDesktopAbsoluteParsing);
                    if (label.Length == 0 || launch.Length == 0) continue;
                    if (entries.Any(seen => seen.Launch.Equals(launch, StringComparison.OrdinalIgnoreCase))) continue;
                    entries.Add(new Entry(label, launch, path));
                }
                finally { Marshal.ReleaseComObject(item); }
            }
        }
        finally { Marshal.ReleaseComObject(array); }
        return entries;
    }

    private static string DisplayName(IShellItem item, int kind)
    {
        if (item.GetDisplayName(kind, out IntPtr name) != 0 || name == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(name) ?? ""; }
        finally { CoTaskMemFree(name); }
    }

    // Opens a destination as the shell would: a file or folder with what Windows opens it with.
    public static bool Launch(Entry entry)
    {
        try
        {
            Process.Start(new ProcessStartInfo(entry.Launch) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static readonly Guid ApplicationDocumentListsClass = new("86bec222-30f2-47e0-9f25-60d11cd75c28");

    // IApplicationDocumentLists and what it returns, in vtable order (only the methods used are declared).
    [ComImport, Guid("3c594f9f-9f30-47a1-979a-c9e83d3d0a06"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationDocumentLists
    {
        [PreserveSig] int SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        [PreserveSig] int GetList(int listType, uint itemsDesired, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IObjectArray? list);
    }
    [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? item);
    }
    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(int kind, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr memory);
}