using System.IO;
using System.Runtime.InteropServices;
using System.Windows;

namespace BrimDeck;

// Puts a verification code on the clipboard when the user clicks "copy code" on a notice, and nowhere else: nothing here runs
// unless that click happened. The copy asks Windows to keep it out of the clipboard history and the cloud clipboard
// (CanIncludeInClipboardHistory and CanUploadToCloudClipboard 0, ExcludeClipboardContentFromMonitorProcessing), which BrimDeck's own
// clipboard page honours as well (ClipboardWatch). The code then stays on the clipboard like anything else copied.
internal static class NoticeCodeClipboard
{
    // True when the code is on the clipboard. The clipboard may be held by another application for a moment.
    public static bool Copy(string code)
    {
        if (code.Length == 0) return false;
        var data = new DataObject();
        data.SetText(code, TextDataFormat.UnicodeText);
        data.SetData("ExcludeClipboardContentFromMonitorProcessing", new MemoryStream(BitConverter.GetBytes(1)));
        data.SetData("CanIncludeInClipboardHistory", new MemoryStream(BitConverter.GetBytes(0)));
        data.SetData("CanUploadToCloudClipboard", new MemoryStream(BitConverter.GetBytes(0)));
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetDataObject(data, true); return true; }
            catch (ExternalException) { Thread.Sleep(30); }
        }
        return false;
    }
}
