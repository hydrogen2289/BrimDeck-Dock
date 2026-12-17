using System.IO;
using System.Xml;
using System.Xml.Linq;
using BrimDeck.Core.Notices;

namespace BrimDeck.Native;

internal static class WindowsToastPicture
{
    private static readonly XmlReaderSettings XmlSettings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    internal sealed record Content(IReadOnlyList<string> Texts, string? Picture, ToastLaunch? Launch);

    // Parse only the selected visual binding. Action labels and input hints are not message text.
    internal static Content? ParseToast(WindowsToastStore.Toast toast)
    {
        if (toast.Payload is not { Length: > 0 and <= 1048576 } payload) return null;
        try
        {
            using var reader = XmlReader.Create(new StringReader(payload.TrimStart('\uFEFF')), XmlSettings);
            var root = XElement.Load(reader);
            if (root.Name.LocalName != "toast") return null;
            var ns = root.Name.Namespace;
            var bindings = root.Element(ns + "visual")?.Elements(ns + "binding").ToList();
            var binding = bindings?.FirstOrDefault(b => (string?)b.Attribute("template") == "ToastGeneric") ?? bindings?.FirstOrDefault();
            if (binding is null) return null;
            var texts = new List<string>();
            foreach (var element in binding.Descendants(ns + "text"))
            {
                var text = element.Value.Trim();
                if (text.Length > 2 && text[0] == '{' && text[^1] == '}')
                {
                    if (!toast.Data.TryGetValue(text[1..^1], out var value)) return null;
                    text = value.Trim();
                }
                if (text.Length > 0) texts.Add(text);
            }
            if (texts.Count == 0 && !binding.Descendants(ns + "image").Any()) return null;
            XElement? overrideImage = null, plainImage = null;
            foreach (var img in binding.Descendants(ns + "image"))
            {
                var placement = (string?)img.Attribute("placement");
                if (placement == "appLogoOverride") { overrideImage = img; break; }
                if (placement is null && plainImage is null) plainImage = img;
            }
            var picture = NoticeIntake.IconRef((string?)(overrideImage ?? plainImage)?.Attribute("src"), NoticeOrigin.Windows, null);
            var launch = ToastActivation.Kept(new ToastLaunch((string?)root.Attribute("launch") ?? "", (string?)root.Attribute("activationType") ?? ""));
            return new(texts, picture, launch);
        }
        catch (XmlException) { return null; }
    }
}
