using BrimDeck.Core.ClipboardSync;

// A copy made here and handed back by an input method's service, through its own client on this computer, is told from a
// copy made on another device. The pixels themselves are compared in the Windows checks (PicturePixelsChecks).
static class LocalCopiesTests
{
    public static void Run(Action<string, bool> check)
    {
        var now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);
        var copies = new LocalCopies(() => now);
        var textKey = new object(); var history = Guid.NewGuid();
        copies.RememberText("晚上一起吃饭吗？", textKey);
        copies.Link(textKey, history);
        bool found = copies.FindText("晚上一起吃饭吗？", out var linked);
        check("A text copied here is found with its history entry", found && linked == history && !copies.FindText("晚上一起吃饭吗", out _));

        byte[] picture = [1, 2, 3], other = [4, 5, 6];
        var pictureKey = new object();
        copies.RememberPicture(other, 400, 150, new object());
        copies.RememberPicture(picture, 400, 150, pictureKey);
        copies.Link(pictureKey, history);
        var asked = new List<byte[]>();
        bool same = copies.FindPicture(400, 150, png => { asked.Add(png); return ReferenceEquals(png, picture); }, out var pictureEntry);
        check("A picture copied here is found with its history entry, the newest of its size asked first",
            copies.HasPicture(400, 150) && same && pictureEntry == history && asked.Count == 1 && ReferenceEquals(asked[0], picture));

        asked.Clear();
        check("Pictures of another size are not compared at all",
            !copies.HasPicture(401, 150) && !copies.FindPicture(401, 150, png => { asked.Add(png); return true; }, out _) && asked.Count == 0);

        now += LocalCopies.Window + TimeSpan.FromSeconds(1);
        check("Copies older than the window are forgotten", !copies.FindText("晚上一起吃饭吗？", out _) && !copies.HasPicture(400, 150));

        var pictures = Enumerable.Range(0, 5).Select(i => new byte[] { (byte)i }).ToList();
        foreach (var png in pictures) copies.RememberPicture(png, 20, 20, new object());
        var kept = new List<byte[]>();
        copies.FindPicture(20, 20, png => { kept.Add(png); return false; }, out _);
        check("Only the last four pictures are kept", kept.Count == 4 && !kept.Contains(pictures[0]));

        copies.RememberText("a", new object());
        copies.Clear();
        check("Clearing forgets every copy", !copies.FindText("a", out _) && !copies.HasPicture(20, 20));
    }
}
