using System.Text.RegularExpressions;

// The rule of OwnerModal (src/BrimDeck/OwnerModal.cs): Window.ShowDialog disables every visible window of the thread, so a dialog
// over the settings would also stop the island from expanding or collapsing. Every window dialog is shown through ShowModal, which
// blocks only the dialog's owner. A file or folder picker takes its owner as an argument and blocks only that window already.
static class OwnerModalTests
{
    public static void Run(Action<string, bool> check)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BrimDeck.sln"))) root = root.Parent;
        if (root is null) { check("Owner modal: the source tree is found", false); return; }
        string sep = Path.DirectorySeparatorChar.ToString();
        var found = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains(sep + "obj" + sep) && !file.Contains(sep + "bin" + sep))
            .Where(file => Path.GetFileName(file) != "OwnerModal.cs")
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"\.ShowDialog\(\s*\)"))
            .Select(Path.GetFileName).ToList();
        check("Owner modal: no window dialog is shown with ShowDialog(), which disables the island too" + (found.Count > 0
            ? $" ({string.Join(", ", found)}: use ShowModal())" : ""), found.Count == 0);
    }
}
