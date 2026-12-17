using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using BrimDeck;
using BrimDeck.Core.ClipboardSync;
using BrimDeck.Native;
using OleData = System.Runtime.InteropServices.ComTypes.IDataObject;

// Inspect the native OLE data a target would receive without replacing the user's clipboard.
internal static class ClipboardChecks
{
    public static int Run()
    {
        string root = Path.Combine("artifacts", "tmp", $"clipboard-checks-{Guid.NewGuid():N}");
        try
        {
            var copy = new ClipCopy("中文", "", null, 0, 0, "test", Sequence: 42);
            byte[] html = Encoding.UTF8.GetBytes(ClipboardHtml.Wrap("<b>中文</b>") + '\0');
            byte[] rtf = [.. "{\\rtf1\\ansi\\ansicpg936 "u8, 0xD6, 0xD0, 0xCE, 0xC4, 125, 0];
            byte[] binary = [0, 1, 0, 255, 2, 3, 0, 0];
            var rich = new ClipFormats();
            rich.Add("Biff12", _ => binary);
            rich.Add(DataFormats.Rtf, _ => rtf);
            rich.Add(DataFormats.Html, _ => html);
            foreach (var name in new[] { "Preferred DropEffect", "Ole Private Data", "FileContents", "Biff12", "unknown" })
                rich.Add(name, _ => throw new Exception($"Unexpected read of {name}"));

            void Verify(DataObject data)
            {
                Check(data.GetFormats(false).SequenceEqual(["Biff12", DataFormats.Rtf, DataFormats.Html, DataFormats.UnicodeText]), "format order");
                Check(data.GetText() == copy.Text, "Unicode fallback");
                Check(Bytes(data, "Biff12").SequenceEqual(binary), "binary payload");
                Check(Bytes(data, DataFormats.Rtf).SequenceEqual(rtf), "RTF code page");
                Check(Bytes(data, DataFormats.Html).SequenceEqual(html), "HTML byte offsets");
            }
            using (var shelf = new ShelfService(root, Dispatcher.CurrentDispatcher))
            {
                shelf.Copied(copy, rich);
                var entry = shelf.Data.Clips.Single();
                Check(shelf.IsOriginal(entry, 42) && !shelf.IsOriginal(entry, 43) && !shelf.IsOriginal(entry, 0), "sequence guard");
                Verify(shelf.ClipData(entry));
                Check(shelf.ClipData(entry, plain: true).GetFormats(false) is ["UnicodeText"], "plain paste");
                shelf.Save(wait: true);
            }
            using (var shelf = new ShelfService(root, Dispatcher.CurrentDispatcher))
            {
                var entry = shelf.Data.Clips.Single();
                Check(!shelf.IsOriginal(entry, 42), "sequence not persisted");
                Verify(shelf.ClipData(entry));
                shelf.Copied(copy with { Sequence = 43 }, new ClipFormats());
                Check(shelf.Data.Clips.Single() == entry && shelf.ClipData(entry).GetFormats(false) is ["UnicodeText"], "latest copy wins");
                shelf.Save(wait: true);
                string stem = Path.Combine(root, "shelf", entry.Id.ToString("N"));
                Check(!File.Exists(stem + ".formats"), "obsolete formats removed");
                File.WriteAllText(stem + ".html", "<b>old</b>");
                Check(shelf.ClipData(entry).GetFormats(false) is ["HTML Format", "UnicodeText"], "legacy history");
                shelf.DropRich(entry.Id);
                Check(!shelf.IsOriginal(entry, 43) && shelf.ClipData(entry).GetFormats(false) is ["UnicodeText"], "editing");
                shelf.Save(wait: true);
                File.WriteAllBytes(stem + ".formats", [.. "BDF1"u8, 1, 6, .. "Biff12"u8, 255, 255, 255, 127]);
                Check(shelf.ClipData(entry).GetFormats(false) is ["UnicodeText"], "corrupt size fallback");
                shelf.Remove([entry]);
                shelf.Save(wait: true);
                Check(!Directory.EnumerateFiles(Path.GetDirectoryName(stem)!).Any(), "history removal");
            }
            Console.WriteLine("Clipboard: native byte order, storage, replay, editing and fallback passed.");
            return 0;
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException("Clipboard check failed: " + name);
    }

    private static byte[] Bytes(OleData data, string name)
    {
        var format = new FORMATETC { cfFormat = (short)DataFormats.GetDataFormat(name).Id, dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
        data.GetData(ref format, out var medium);
        try
        {
            Check(ClipboardWatch.ReadBytes(medium.unionmember, 1) == null, "oversized format");
            return ClipboardWatch.ReadBytes(medium.unionmember, 1024 * 1024) ?? throw new Exception("Missing " + name);
        }
        finally { ReleaseStgMedium(ref medium); }
    }
    [DllImport("ole32")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
