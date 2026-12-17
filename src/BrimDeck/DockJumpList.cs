using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The dock's application menu reads the application's Jump List the way Windows' own taskbar menu does
// (PixelPerch taskbar/jumplist.rs): its pinned tasks and custom categories out of the shell's
// .customDestinations-ms and .automaticDestinations-ms files, and its recent and frequent destinations from
// IApplicationDocumentLists (falling back to the automatic destinations file). Items are launched through their
// serialized shell link (IContextMenu), PIDL (ShellExecuteEx) or packaged-app activation manager - never by passing a
// raw command line. Every call is best-effort: an application without a list, or a shell that refuses, yields nothing.
internal static class DockJumpList
{
    internal enum JumpActionKind { Path, ShellLink, Pidl, Uwp }
    internal sealed record Entry(
        string Label, string Launch, string FilePath,
        JumpActionKind Kind = JumpActionKind.Path, string Arguments = "", byte[]? Bytes = null, string IconLocation = "");
    internal sealed record Section(string Title, IReadOnlyList<Entry> Entries);

    private const int MaxPerList = 5, MaxCustomItems = 10, MaxTotalItems = 15, AppDocListRecent = 0, AppDocListFrequent = 1;
    private const int SigdnNormalDisplay = 0, SigdnDesktopAbsoluteParsing = unchecked((int)0x80028000), SigdnFileSysPath = unchecked((int)0x80058000);
    private const long MaxFileBytes = 2 * 1024 * 1024;
    private const long LoadBudgetMs = 180;
    private const uint CustomFooter = 0xBABFFBAB;
    private const uint StgmRead = 0x0, StgmShareDenyWrite = 0x20, StgmShareExclusive = 0x10;
    private static readonly byte[] ShellLinkClsid = [0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    // Loads the Jump List for an application: Pinned, its custom/named categories, Recent, Frequent and Tasks,
    // de-duplicated and capped the way Windows and PixelPerch present them.
    public static IReadOnlyList<Section> For(DockItem item)
    {
        try
        {
            long deadline = Environment.TickCount64 + LoadBudgetMs;
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string recentDir = Path.Combine(appData, @"Microsoft\Windows\Recent");
            string customDir = Path.Combine(recentDir, "CustomDestinations");
            string autoDir = Path.Combine(recentDir, "AutomaticDestinations");
            var candidates = Candidates(item).ToList();
            if (candidates.Count == 0) return [];

            (string Id, string Custom, string Auto)? found = null;
            foreach (string id in candidates)
            {
                if (Environment.TickCount64 >= deadline) break;
                string hash = JumpListModel.AppIdHash(id);
                string customPath = Path.Combine(customDir, hash + ".customDestinations-ms");
                string autoPath = Path.Combine(autoDir, hash + ".automaticDestinations-ms");
                if (File.Exists(customPath) || File.Exists(autoPath)) { found = (id, customPath, autoPath); break; }
            }
            if (found is null)
            {
                // Even without destination files, query the documented list for the primary AppID.
                var docOnly = QueryDocList(candidates[0], AppDocListRecent, deadline);
                return Combine([], false, [], docOnly, []);
            }

            string appId = found.Value.Id, customFile = found.Value.Custom, autoFile = found.Value.Auto;
            bool hasCustomFile = File.Exists(customFile);
            var blocks = hasCustomFile && WithinSize(customFile) && Environment.TickCount64 < deadline
                ? ParseCustom(File.ReadAllBytes(customFile), deadline)
                : [];
            var docRecent = QueryDocList(appId, AppDocListRecent, deadline);
            bool wantsFrequent = blocks.Any(block => block.Kind == BlockKind.Frequent);
            var docFrequent = wantsFrequent && Environment.TickCount64 < deadline
                ? QueryDocList(appId, AppDocListFrequent, deadline)
                : [];
            List<Entry> pinned = [], autoRecent = [], autoFrequent = [];
            if (File.Exists(autoFile) && WithinSize(autoFile) && Environment.TickCount64 < deadline)
            {
                bool needRecent = docRecent.Count == 0 && !hasCustomFile;
                bool needFrequent = wantsFrequent && docFrequent.Count == 0;
                (pinned, autoRecent, autoFrequent) = ReadAutomatic(autoFile, needRecent, needFrequent, deadline);
            }
            var recent = docRecent.Count > 0 ? docRecent : autoRecent;
            var frequent = docFrequent.Count > 0 ? docFrequent : autoFrequent;

            var custom = new List<CustomCategory>();
            foreach (var block in blocks)
            {
                if (block.Kind == BlockKind.Frequent) { custom.Add(new(CustomKind.Frequent, "", [])); continue; }
                if (block.Kind == BlockKind.Recent) { custom.Add(new(CustomKind.Recent, "", [])); continue; }
                if (Environment.TickCount64 >= deadline) break;
                var items = new List<Entry>();
                foreach (byte[] link in block.Links)
                {
                    if (Environment.TickCount64 >= deadline) break;
                    if (ExtractFromStream(link, null) is { } entry) items.Add(entry);
                }
                custom.Add(new(block.Kind == BlockKind.Tasks ? CustomKind.Tasks : CustomKind.Named, block.Title, items));
            }
            return Combine(custom, hasCustomFile, pinned, recent, frequent);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or NotSupportedException
            or TypeLoadException or IOException or ArgumentException or InvalidOperationException or System.Security.SecurityException)
        {
            return [];
        }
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
        if (item.Target.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && DockWindows.DescribePinned(item.Target) is { AppId.Length: > 0 } pin)
            foreach (string variant in IdVariants(pin.AppId)) Add(variant);
        string exe = item.ExePath.Length > 0 ? item.ExePath : item.Target;
        if (exe.Length > 0 && !exe.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            Add(KnownFolderId(exe));
            Add(exe);
        }
        return ids;
    }

    // "Package!App" ids are asked whole first, then cut at each '!' as packaged applications register shorter ids;
    // a sub-profile ("Family!App.Suffix") is also asked without its .Suffix, as its Jump List lives under the base id.
    private static IEnumerable<string> IdVariants(string? appId)
    {
        string id = (appId ?? "").Trim();
        if (id.Length == 0) yield break;
        yield return id;
        for (int cut = id.LastIndexOf('!'); cut > 0; cut = id.LastIndexOf('!', cut - 1)) yield return id[..cut];
        int bang = id.IndexOf('!');
        if (bang > 0)
        {
            string family = id[..bang], app = id[(bang + 1)..];
            for (int dot = app.LastIndexOf('.'); dot > 0; dot = app.LastIndexOf('.', dot - 1))
                yield return family + "!" + app[..dot];
        }
    }

    private static bool IsExplorer(string path) =>
        path.Length > 0 && Path.GetFileName(path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase);

    // A path under a known folder as the shell's implicit AppID writes it: "{GUID}\rest" (the longest folder wins).
    // Anything else is returned as given.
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

    private static bool WithinSize(string path)
    {
        try { var info = new FileInfo(path); return info.Exists && info.Length <= MaxFileBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    // ---- Sections ----

    private enum CustomKind { Named, Frequent, Recent, Tasks }
    private sealed record CustomCategory(CustomKind Kind, string Title, List<Entry> Items);

    private static IReadOnlyList<Section> Combine(List<CustomCategory> custom, bool hasCustomFile,
        List<Entry> pinned, List<Entry> recent, List<Entry> frequent)
    {
        var sections = new List<Section>();
        var seen = new Dictionary<string, List<string?>>(StringComparer.Ordinal);
        bool IsNew(Entry it)
        {
            string name = it.Kind == JumpActionKind.Uwp && it.Arguments.Length > 0
                ? (it.Label + "|" + it.Arguments).ToLowerInvariant() : it.Label.ToLowerInvariant();
            string? file = it.FilePath.Length > 0 ? it.FilePath.ToLowerInvariant() : null;
            if (!seen.TryGetValue(name, out var listed)) { listed = []; seen[name] = listed; }
            if (listed.Any(l => l is null || file is null || string.Equals(l, file, StringComparison.Ordinal))) return false;
            listed.Add(file);
            return true;
        }

        var nonTask = new List<(string Title, List<Entry> Items, int Limit)>();
        var tasks = new List<List<Entry>>();
        bool hadKnown = false;
        foreach (var category in custom)
        {
            switch (category.Kind)
            {
                case CustomKind.Named: nonTask.Add((category.Title.Trim(), category.Items, MaxCustomItems)); break;
                case CustomKind.Recent: hadKnown = true; nonTask.Add(("Recent", [.. recent], MaxPerList)); break;
                case CustomKind.Frequent: hadKnown = true; nonTask.Add(("Frequent", [.. frequent], MaxPerList)); break;
                case CustomKind.Tasks: tasks.Add(category.Items); break;
            }
        }
        int taskCount = tasks.Sum(items => items.Count(it => it.Label.Length > 0));
        int nonTaskBudget = Math.Max(0, MaxTotalItems - Math.Min(taskCount, MaxTotalItems));

        void Push(string title, List<Entry> items, int limit, int budget, ref int used)
        {
            if (used >= budget) return;
            var kept = new List<Entry>();
            foreach (var it in items)
            {
                if (used >= budget || kept.Count >= limit) break;
                if (it.Label.Length == 0) continue;
                if (!IsNew(it)) continue;
                kept.Add(it);
                used++;
            }
            if (kept.Count > 0) sections.Add(new Section(title, kept));
        }

        int nonTaskUsed = 0;
        if (pinned.Count > 0) Push("Pinned", pinned, MaxPerList, nonTaskBudget, ref nonTaskUsed);
        foreach (var (title, items, limit) in nonTask) Push(title, items, limit, nonTaskBudget, ref nonTaskUsed);
        if (!hasCustomFile && !hadKnown && recent.Count > 0) Push("Recent", recent, MaxPerList, nonTaskBudget, ref nonTaskUsed);

        int total = nonTaskUsed;
        foreach (var list in tasks) Push("Tasks", list, MaxTotalItems, MaxTotalItems, ref total);
        return sections;
    }

    // ---- Custom destinations (.customDestinations-ms) ----

    private enum BlockKind { Named, Frequent, Recent, Tasks }
    private sealed record CustomBlock(BlockKind Kind, string Title, List<byte[]> Links);

    private static List<CustomBlock> ParseCustom(byte[] bytes, long deadline)
    {
        var output = new List<CustomBlock>();
        if (bytes.Length < 12 || bytes.Length > MaxFileBytes || U32(bytes, 0) != 2) return output;
        uint categoryCount = U32(bytes, 4);
        int pos = 12;
        for (int c = 0; c < Math.Min((int)categoryCount, 16); c++)
        {
            if (Environment.TickCount64 >= deadline || pos + 4 > bytes.Length) break;
            uint type = U32(bytes, pos);
            pos += 4;
            if (type == 0)
            {
                if (pos + 2 > bytes.Length) break;
                int chars = U16(bytes, pos); pos += 2;
                if (pos + chars * 2 + 4 > bytes.Length) break;
                string title = ResolveIndirectString(DecodeUtf16(bytes, pos, chars * 2)); pos += chars * 2;
                uint count = U32(bytes, pos); pos += 4;
                output.Add(new(BlockKind.Named, title, ReadLinks(bytes, ref pos, (int)Math.Min(count, 32u), deadline)));
            }
            else if (type == 1)
            {
                if (pos + 4 > bytes.Length) break;
                uint id = U32(bytes, pos); pos += 4;
                if (id == 1) output.Add(new(BlockKind.Frequent, "", []));
                else if (id == 2) output.Add(new(BlockKind.Recent, "", []));
            }
            else if (type == 2)
            {
                if (pos + 4 > bytes.Length) break;
                uint count = U32(bytes, pos); pos += 4;
                output.Add(new(BlockKind.Tasks, "", ReadLinks(bytes, ref pos, (int)Math.Min(count, 32u), deadline)));
            }
            else break;
            if (pos + 4 <= bytes.Length && U32(bytes, pos) == CustomFooter) pos += 4;
        }
        return output;
    }

    private static List<byte[]> ReadLinks(byte[] bytes, ref int pos, int count, long deadline)
    {
        var links = new List<byte[]>();
        for (int i = 0; i < count && Environment.TickCount64 < deadline; i++)
        {
            if (!ReadCustomLink(bytes, ref pos, out byte[]? link)) break;
            if (link is not null) links.Add(link);
        }
        return links;
    }

    // A link block is the ShellLink CLSID followed by a serialized IShellLinkW stream; loading it tells how many
    // bytes it takes, which is where the next block starts (PixelPerch read_custom_shell_link).
    private static bool ReadCustomLink(byte[] bytes, ref int pos, out byte[]? linkBytes)
    {
        linkBytes = null;
        int clsidEnd = pos + 16;
        if (clsidEnd > bytes.Length || !bytes.AsSpan(pos, 16).SequenceEqual(ShellLinkClsid)) return false;
        byte[] rest = bytes[clsidEnd..];
        if (rest.Length < 4) return false;
        IStream? stream = null;
        object? link = null;
        try
        {
            stream = MemStream(rest);
            if (stream is null) return false;
            link = CreateShellLink();
            if (link is not IPersistStream persist || persist.Load(stream) != 0) return false;
            IntPtr position = Marshal.AllocHGlobal(8);
            long consumed;
            try { stream.Seek(0, 1, position); consumed = Marshal.ReadInt64(position); }
            finally { Marshal.FreeHGlobal(position); }
            if (consumed <= 0 || clsidEnd + consumed > bytes.Length) return false;
            linkBytes = rest[..(int)consumed];
            pos = clsidEnd + (int)consumed;
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or NotSupportedException)
        {
            return false;
        }
        finally { Release(link); Release(stream); }
    }

    // ---- Automatic destinations (.automaticDestinations-ms compound file) ----

    private static (List<Entry> Pinned, List<Entry> Recent, List<Entry> Frequent) ReadAutomatic(string path, bool needRecent, bool needFrequent, long deadline)
    {
        var none = (new List<Entry>(), new List<Entry>(), new List<Entry>());
        IStorage? storage = null;
        try
        {
            if (StgOpenStorage(path, null, StgmRead | StgmShareDenyWrite, IntPtr.Zero, 0, out storage) != 0 || storage is null) return none;
            if (storage.OpenStream("DestList", IntPtr.Zero, StgmRead | StgmShareExclusive, 0, out IStream? destStream) != 0 || destStream is null) return none;
            byte[]? destBytes;
            try { destBytes = ReadStreamAll(destStream); }
            finally { Release(destStream); }
            if (destBytes is null) return none;
            var entries = JumpListModel.ParseDestList(destBytes);
            var (pinned, recent, frequent) = JumpListModel.SplitDestList(entries);

            List<Entry> Load(List<JumpDestEntry> list, int limit)
            {
                var result = new List<Entry>();
                foreach (var item in list)
                {
                    if (result.Count >= limit || Environment.TickCount64 >= deadline) break;
                    IStream? stream = null;
                    if (storage.OpenStream(item.EntryId.ToString("x"), IntPtr.Zero, StgmRead | StgmShareExclusive, 0, out stream) != 0 || stream is null) continue;
                    byte[]? bytes;
                    try { bytes = ReadStreamAll(stream); }
                    finally { Release(stream); }
                    if (bytes is null || bytes.Length == 0) continue;
                    if (ExtractFromStream(bytes, item.Label) is { } entry && !JumpListModel.IsRawUri(entry.Label)) result.Add(entry);
                }
                return result;
            }

            return (Load(pinned, MaxPerList), needRecent ? Load(recent, MaxPerList * 2) : [], needFrequent ? Load(frequent, MaxPerList * 2) : []);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException or NotSupportedException)
        {
            return none;
        }
        finally { Release(storage); }
    }

    // ---- Shell link extraction ----

    private static Entry? ExtractFromStream(byte[] bytes, string? fallbackLabel)
    {
        IStream? stream = null;
        object? link = null;
        try
        {
            stream = MemStream(bytes);
            if (stream is null) return null;
            link = CreateShellLink();
            if (link is not IPersistStream persist || persist.Load(stream) != 0) return null;
            return ExtractShellLink(link, bytes, fallbackLabel);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException or NotSupportedException)
        {
            return null;
        }
        finally { Release(link); Release(stream); }
    }

    private static Entry? ExtractShellLink(object linkObject, byte[]? linkBytes, string? fallbackLabel)
    {
        try
        {
            var link = (IShellLinkW)linkObject;
            IPropertyStore? store = null;
            try { store = linkObject as IPropertyStore; } catch (InvalidCastException) { }
            if (GetBool(store, PKeyDestListSeparator)) return null;

            string target = LinkString((buffer, size) => link.GetPath(buffer, size, IntPtr.Zero, 0));
            string args = LinkString((buffer, size) => link.GetArguments(buffer, size));
            string description = LinkString((buffer, size) => link.GetDescription(buffer, size));
            string icon = "";
            var iconBuffer = new StringBuilder(1024);
            if (link.GetIconLocation(iconBuffer, iconBuffer.Capacity, out _) == 0)
            {
                icon = Environment.ExpandEnvironmentVariables(iconBuffer.ToString());
                if (!File.Exists(icon) && !icon.Contains(',')) icon = icon.Trim();
            }
            byte[] pidl = LinkPidl(link);

            string title = GetString(store, PKeyTitle);
            string aumid = GetString(store, PKeyAppUserModelId);
            if (!aumid.Contains('!')) aumid = "";
            if (aumid.Length > 0)
            {
                target = "";
                if (args.Length == 0)
                {
                    args = GetString(store, PKeyActivationContext);
                    if (args.Length == 0) args = GetString(store, PKeyLinkArguments);
                }
                if (icon.Length == 0 || !File.Exists(icon)) icon = ResolveUwpLogo(GetString(store, PKeyLogoUri), aumid);
            }

            string pidlName = pidl.Length > 0 && aumid.Length == 0 ? PidlDisplayName(pidl) : "";
            string fallback = fallbackLabel is not null && !JumpListModel.IsRawUri(fallbackLabel) ? fallbackLabel.Trim() : "";
            string raw = new[] { title, description, pidlName, fallback }.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "";
            string label = raw.Length > 0 ? JumpListModel.CleanLabel(ResolveIndirectString(raw)) : "";
            if (label.Length == 0 || JumpListModel.IsRawUri(label))
            {
                label = target.Length > 0 ? Path.GetFileName(target) is { Length: > 0 } name ? name : "" : "";
                if (JumpListModel.IsRawUri(label)) label = "";
            }
            if (label.Length == 0) return null;

            JumpActionKind kind;
            byte[]? actionBytes = null;
            string launch;
            if (aumid.Length > 0) { kind = JumpActionKind.Uwp; launch = aumid; }
            else if (linkBytes is { Length: > 0 }) { kind = JumpActionKind.ShellLink; actionBytes = linkBytes; launch = target; }
            else if (pidl.Length > 0) { kind = JumpActionKind.Pidl; actionBytes = pidl; launch = target; }
            else return null;
            return new Entry(label, launch, target, kind, args, actionBytes, icon);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
        {
            return null;
        }
    }

    private delegate int LinkStringCall(StringBuilder buffer, int size);

    private static string LinkString(LinkStringCall call)
    {
        try
        {
            var buffer = new StringBuilder(1024);
            return call(buffer, buffer.Capacity) == 0 ? buffer.ToString() : "";
        }
        catch (COMException) { return ""; }
    }

    private static byte[] LinkPidl(IShellLinkW link)
    {
        IntPtr pidl = IntPtr.Zero;
        try
        {
            if (link.GetIDList(out pidl) != 0 || pidl == IntPtr.Zero) return [];
            uint size = ILGetSize(pidl);
            if (size == 0 || size > 64 * 1024) return [];
            var bytes = new byte[size];
            Marshal.Copy(pidl, bytes, 0, (int)size);
            return bytes;
        }
        catch (COMException) { return []; }
        finally { if (pidl != IntPtr.Zero) Marshal.FreeCoTaskMem(pidl); }
    }

    private static string PidlDisplayName(byte[] pidl)
    {
        IntPtr memory = IntPtr.Zero;
        try
        {
            memory = Marshal.AllocCoTaskMem(pidl.Length);
            Marshal.Copy(pidl, 0, memory, pidl.Length);
            var iid = typeof(IShellItem).GUID;
            if (SHCreateItemFromIDList(memory, ref iid, out IShellItem? item) != 0 || item is null) return "";
            try { return DisplayName(item, SigdnNormalDisplay).Trim(); }
            finally { Marshal.ReleaseComObject(item); }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return ""; }
        finally { if (memory != IntPtr.Zero) Marshal.FreeCoTaskMem(memory); }
    }

    // ---- Application Document Lists (Recent / Frequent) ----

    private static List<Entry> QueryDocList(string appId, int kind, long deadline)
    {
        var entries = new List<Entry>();
        if (appId.Length == 0 || Environment.TickCount64 >= deadline) return entries;
        try
        {
            var classId = Type.GetTypeFromCLSID(ApplicationDocumentListsClass);
            if (classId is null || Activator.CreateInstance(classId) is not IApplicationDocumentLists lists) return entries;
            try
            {
                if (lists.SetAppID(appId) != 0) return entries;
                var arrayId = typeof(IObjectArray).GUID;
                if (lists.GetList(kind, (uint)(MaxPerList * 2), ref arrayId, out var array) != 0 || array is null) return entries;
                try
                {
                    if (array.GetCount(out uint count) != 0) return entries;
                    for (uint i = 0; i < count && entries.Count < MaxPerList * 2 && Environment.TickCount64 < deadline; i++)
                    {
                        var itemId = typeof(IShellItem).GUID;
                        if (array.GetAt(i, ref itemId, out object? item) != 0 || item is not IShellItem shell) { Release(item); continue; }
                        try
                        {
                            string rawLabel = DisplayName(shell, SigdnNormalDisplay);
                            string label = JumpListModel.CleanLabel(ResolveIndirectString(rawLabel));
                            if (label.Length == 0 || JumpListModel.IsRawUri(label)) continue;
                            string path = DisplayName(shell, SigdnFileSysPath);
                            string launch = path.Length > 0 ? path : DisplayName(shell, SigdnDesktopAbsoluteParsing);
                            if (launch.Length == 0) continue;
                            if (entries.Any(seen => seen.Launch.Equals(launch, StringComparison.OrdinalIgnoreCase))) continue;
                            entries.Add(new Entry(label, launch, path));
                        }
                        finally { Release(item); }
                    }
                }
                finally { Release(array); }
            }
            finally { Release(lists); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or NotSupportedException or TypeLoadException) { }
        return entries;
    }

    private static string DisplayName(IShellItem item, int kind)
    {
        if (item.GetDisplayName(kind, out IntPtr name) != 0 || name == IntPtr.Zero) return "";
        try { return Marshal.PtrToStringUni(name) ?? ""; }
        finally { Marshal.FreeCoTaskMem(name); }
    }

    // ---- Launching ----

    // Opens a destination as the shell would: a file or folder with what Windows opens it with, a serialized shell
    // link through its context menu's default command, a PIDL through ShellExecuteEx, a packaged app through the
    // Application Activation Manager.
    public static bool Launch(Entry entry)
    {
        try
        {
            AllowSetForegroundWindow(AsfwAny);
            switch (entry.Kind)
            {
                case JumpActionKind.Uwp:
                {
                    var classId = Type.GetTypeFromCLSID(ApplicationActivationManagerClass);
                    if (classId is null || Activator.CreateInstance(classId) is not IApplicationActivationManager manager) return false;
                    try { return manager.ActivateApplication(entry.Launch, entry.Arguments, 0, out _) >= 0; }
                    finally { Release(manager); }
                }
                case JumpActionKind.Pidl:
                    return entry.Bytes is { Length: > 0 } pidl && InvokePidl(pidl);
                case JumpActionKind.ShellLink:
                    return entry.Bytes is { Length: > 0 } link && InvokeShellLink(link);
                default:
                    Process.Start(new ProcessStartInfo(entry.Launch) { UseShellExecute = true });
                    return true;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException
            or ArgumentException or COMException or InvalidCastException) { return false; }
    }

    private static bool InvokeShellLink(byte[] bytes)
    {
        IStream? stream = null;
        object? link = null;
        IntPtr menu = IntPtr.Zero;
        try
        {
            stream = MemStream(bytes);
            if (stream is null) return false;
            link = CreateShellLink();
            if (link is not IPersistStream persist || persist.Load(stream) != 0) return false;
            if (link is not IContextMenu context) return false;
            menu = CreatePopupMenu();
            if (menu == IntPtr.Zero) return false;
            if (context.QueryContextMenu(menu, 0, 1, 0x7FFF, 0x00000040 /* CMF_DEFAULTONLY */) < 0) return false;
            uint def = GetMenuDefaultItem(menu, 0, 0);
            uint command = def != 0xFFFFFFFF && def >= 1 ? def - 1 : 0;
            var info = new CMINVOKECOMMANDINFO
            {
                cbSize = (uint)Marshal.SizeOf<CMINVOKECOMMANDINFO>(), fMask = 0x400 /* SEE_MASK_FLAG_NO_UI */,
                lpVerb = new IntPtr((int)command), nShow = 1
            };
            return context.InvokeCommand(ref info) >= 0;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException) { return false; }
        finally
        {
            if (menu != IntPtr.Zero) DestroyMenu(menu);
            Release(link);
            Release(stream);
        }
    }

    private static bool InvokePidl(byte[] pidl)
    {
        IntPtr memory = IntPtr.Zero;
        try
        {
            memory = Marshal.AllocCoTaskMem(pidl.Length);
            Marshal.Copy(pidl, 0, memory, pidl.Length);
            var info = new SHELLEXECUTEINFO
            {
                cbSize = (uint)Marshal.SizeOf<SHELLEXECUTEINFO>(),
                fMask = 0x4 /* SEE_MASK_INVOKEIDLIST */ | 0x400 /* SEE_MASK_FLAG_NO_UI */,
                lpIDList = memory, nShow = 1
            };
            return ShellExecuteExW(ref info);
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return false; }
        finally { if (memory != IntPtr.Zero) Marshal.FreeCoTaskMem(memory); }
    }

    // ---- Property store, strings, UWP icons ----

    private static string GetString(IPropertyStore? store, PropertyKey key)
    {
        if (store is null) return "";
        var value = default(PropVariant);
        try
        {
            if (store.GetValue(ref key, out value) != 0) return "";
            if (value.vt == 31 /* VT_LPWSTR */) return Marshal.PtrToStringUni(value.ptr) ?? "";
            if (value.vt == 30 /* VT_LPSTR */) return Marshal.PtrToStringAnsi(value.ptr) ?? "";
            return "";
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return ""; }
        finally { PropVariantClear(ref value); }
    }

    private static bool GetBool(IPropertyStore? store, PropertyKey key)
    {
        if (store is null) return false;
        var value = default(PropVariant);
        try
        {
            if (store.GetValue(ref key, out value) != 0) return false;
            return value.vt == 11 /* VT_BOOL */ && (short)value.bits != 0;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return false; }
        finally { PropVariantClear(ref value); }
    }

    private static string ResolveIndirectString(string raw)
    {
        string trimmed = raw.Trim();
        if (!trimmed.StartsWith('@')) return trimmed;
        try
        {
            var buffer = new StringBuilder(1024);
            if (SHLoadIndirectString(trimmed, buffer, (uint)buffer.Capacity, IntPtr.Zero) == 0 && buffer.Length > 0)
                return buffer.ToString();
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException) { }
        return trimmed;
    }

    // A packaged app's logo URI: a plain path is expanded; ms-appdata:///local|roaming|temp resolves under the
    // package's LocalState/RoamingState/TempState. ms-appx and missing files fall back to no icon (the app's own).
    private static string ResolveUwpLogo(string uri, string aumid)
    {
        string trimmed = uri.Trim();
        if (trimmed.Length == 0) return "";
        int bang = aumid.IndexOf('!');
        string family = bang > 0 ? aumid[..bang] : aumid;
        string lower = trimmed.ToLowerInvariant();
        try
        {
            if (lower.StartsWith("ms-appdata:///", StringComparison.Ordinal))
            {
                string rest = trimmed["ms-appdata:///".Length..];
                int slash = rest.IndexOf('/');
                if (slash <= 0) return "";
                string bucket = rest[..slash].ToLowerInvariant(), rel = Uri.UnescapeDataString(rest[(slash + 1)..]).Replace('/', '\\');
                string folder = bucket switch { "local" => "LocalState", "roaming" => "RoamingState", "temp" => "TempState", _ => "" };
                if (folder.Length == 0 || rel.Length == 0 || rel.Contains("..") || rel.Contains(':') || rel.StartsWith('\\')) return "";
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var candidate = Path.Combine(local, "Packages", family, folder, rel);
                return File.Exists(candidate) ? candidate : "";
            }
            if (lower.StartsWith("ms-appx:", StringComparison.Ordinal)) return "";
            string expanded = Environment.ExpandEnvironmentVariables(trimmed);
            return File.Exists(expanded) ? expanded : "";
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return ""; }
    }

    // ---- Native helpers ----

    private static object? CreateShellLink() =>
        Type.GetTypeFromCLSID(ShellLinkClass) is { } type ? Activator.CreateInstance(type) : null;

    private static IStream? MemStream(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try { return SHCreateMemStream(handle.AddrOfPinnedObject(), (uint)bytes.Length); }
        finally { handle.Free(); }
    }

    private static byte[]? ReadStreamAll(IStream stream)
    {
        try
        {
            stream.Stat(out STATSTG stat, 1 /* STATFLAG_NONAME */);
            int size = (int)Math.Min((long)stat.cbSize, MaxFileBytes);
            if (size <= 0) return [];
            var buffer = new byte[size];
            IntPtr read = Marshal.AllocHGlobal(4);
            try
            {
                stream.Read(buffer, size, read);
                int got = Marshal.ReadInt32(read);
                if (got <= 0) return [];
                if (got < buffer.Length) Array.Resize(ref buffer, got);
                return buffer;
            }
            finally { Marshal.FreeHGlobal(read); }
        }
        catch (COMException) { return null; }
    }

    private static void Release(object? instance)
    {
        if (instance is not null && Marshal.IsComObject(instance))
        {
            try { Marshal.ReleaseComObject(instance); } catch (Exception ex) when (ex is InvalidComObjectException or COMException) { }
        }
    }

    private static ushort U16(byte[] b, int at) => (ushort)(b[at] | b[at + 1] << 8);
    private static uint U32(byte[] b, int at) => (uint)(b[at] | b[at + 1] << 8 | b[at + 2] << 16 | b[at + 3] << 24);
    private static string DecodeUtf16(byte[] b, int at, int bytes)
    {
        var sb = new StringBuilder(bytes / 2);
        for (int i = 0; i + 1 < bytes; i += 2)
        {
            char c = (char)(b[at + i] | b[at + i + 1] << 8);
            if (c == '\0') break;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ApplicationDocumentListsClass = new("86bec222-30f2-47e0-9f25-60d11cd75c28");
    private static readonly Guid ApplicationActivationManagerClass = new("45BA127D-10A8-46EA-8AB7-56EA9078943C");
    private const uint AsfwAny = 0xFFFFFFFF;
    private static readonly PropertyKey PKeyTitle = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);
    private static readonly PropertyKey PKeyDestListSeparator = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 6);
    private static readonly PropertyKey PKeyAppUserModelId = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
    private static readonly PropertyKey PKeyActivationContext = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 20);
    private static readonly PropertyKey PKeyLogoUri = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 29);
    private static readonly PropertyKey PKeyLinkArguments = new(new Guid("436F2667-14E2-4FEB-B30A-146C53B5B674"), 100);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid FormatId; public uint Pid; public PropertyKey(Guid formatId, uint pid) { FormatId = formatId; Pid = pid; } }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptr;
        [FieldOffset(8)] public long bits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CMINVOKECOMMANDINFO
    {
        public uint cbSize, fMask;
        public IntPtr hwnd, lpVerb, lpParameters, lpDirectory;
        public int nShow;
        public uint dwHotKey;
        public IntPtr hIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHELLEXECUTEINFO
    {
        public uint cbSize, fMask;
        public IntPtr hwnd, lpVerb, lpFile, lpParameters, lpDirectory;
        public int nShow;
        public IntPtr hInstApp, lpIDList, lpClass, hkeyClass;
        public uint dwHotKey;
        public IntPtr hIcon, hProcess;
    }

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
    [ComImport, Guid("00000109-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistStream
    {
        [PreserveSig] int GetClassID(out Guid clsid);
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.Interface)] IStream stream);
        [PreserveSig] int Save([MarshalAs(UnmanagedType.Interface)] IStream stream, bool clearDirty);
        [PreserveSig] int GetSizeMax(out long size);
    }
    [ComImport, Guid("0000000b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStorage
    {
        // Only OpenStream is used; CreateStream keeps the vtable slot in front of it.
        [PreserveSig] int CreateStream(IntPtr name, uint mode, uint reserved1, uint reserved2, out IStream stream);
        [PreserveSig] int OpenStream([MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr reserved1, uint mode, uint reserved2,
            [MarshalAs(UnmanagedType.Interface)] out IStream? stream);
    }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig] int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int cch, IntPtr findData, uint flags);
        [PreserveSig] int GetIDList(out IntPtr pidl);
        [PreserveSig] int SetIDList(IntPtr pidl);
        [PreserveSig] int GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int cch);
        [PreserveSig] int SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int cch);
        [PreserveSig] int SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int cch);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        [PreserveSig] int GetHotkey(out ushort hotkey);
        [PreserveSig] int SetHotkey(ushort hotkey);
        [PreserveSig] int GetShowCmd(out int showCmd);
        [PreserveSig] int SetShowCmd(int showCmd);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int cch, out int index);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        [PreserveSig] int SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        [PreserveSig] int Resolve(IntPtr hwnd, uint flags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }
    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint index, uint first, uint last, uint flags);
        [PreserveSig] int InvokeCommand(ref CMINVOKECOMMANDINFO info);
        [PreserveSig] int GetCommandString(nuint id, uint flags, IntPtr reserved, IntPtr name, uint cch);
    }
    [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode)]
    private static extern int StgOpenStorage([MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.Interface)] IStorage? priority,
        uint mode, IntPtr exclude, uint reserved, [MarshalAs(UnmanagedType.Interface)] out IStorage? storage);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
    [DllImport("shlwapi.dll")] private static extern IStream? SHCreateMemStream(IntPtr data, uint size);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHLoadIndirectString(string source, StringBuilder output, uint cch, IntPtr reserved);
    [DllImport("shell32.dll")] private static extern int SHCreateItemFromIDList(IntPtr pidl, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);
    [DllImport("shell32.dll")] private static extern uint ILGetSize(IntPtr pidl);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool ShellExecuteExW(ref SHELLEXECUTEINFO info);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern uint GetMenuDefaultItem(IntPtr menu, uint byPosition, uint flags);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
}