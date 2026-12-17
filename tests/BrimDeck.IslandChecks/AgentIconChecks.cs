using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;

// The copies BrimDeck keeps of the icons coding agents' reports name (AgentIconCopies): a large picture is kept at most
// AgentIconCopies.Side pixels a side; the same file gives the same copy; the copy outlives the file; a changed file gives a new
// copy; what is no picture or is out of reach gives none; and Clean deletes only the old copies no session refers to.
//   dotnet run -c Release --project tests/BrimDeck.IslandChecks -- agent-icons
internal static class AgentIconChecks
{
    public static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "brim-agent-icons-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "source"), copies = Path.Combine(root, "copies");
        Directory.CreateDirectory(source);
        AgentIconCopies.Folder = copies;
        try
        {
            string big = Path.Combine(source, "big.png"), small = Path.Combine(source, "small.png"), text = Path.Combine(source, "note.png");
            File.WriteAllBytes(big, Png(600, Colors.SteelBlue));
            File.WriteAllBytes(small, Png(48, Colors.OrangeRed));
            File.WriteAllText(text, "no picture");

            if (AgentIconCopies.Make(big) is not { } first) return Fail("a 600-pixel PNG should be copied");
            if (AgentIconCopies.Read(first) is not { } bytes) return Fail("the copy should be readable");
            var copy = BitmapFrame.Create(new MemoryStream(bytes));
            if (Math.Max(copy.PixelWidth, copy.PixelHeight) > AgentIconCopies.Side) return Fail($"the copy is {copy.PixelWidth}x{copy.PixelHeight}, larger than {AgentIconCopies.Side}");
            if (bytes.Length >= new FileInfo(big).Length) return Fail($"the copy ({bytes.Length} bytes) should be smaller than the file ({new FileInfo(big).Length} bytes)");
            Console.WriteLine($"PASS: a 600-pixel picture is kept at {copy.PixelWidth}x{copy.PixelHeight}, {bytes.Length} bytes");

            if (AgentIconCopies.Make(big) != first) return Fail("the same file should give the same copy");
            if (AgentIconCopies.Make(small) is not { } other || other == first) return Fail("another picture should give another copy");
            var smallCopy = BitmapFrame.Create(new MemoryStream(AgentIconCopies.Read(other)!));
            if (smallCopy.PixelWidth != 48) return Fail($"a 48-pixel picture should stay 48 pixels, not {smallCopy.PixelWidth}");
            Console.WriteLine("PASS: the same file gives the same copy, a small picture is not scaled up");

            // A small PNG packed tighter than WPF packs it is kept as it is; a larger one is never kept whole.
            var tight = File.ReadAllBytes(small);
            var loose = new byte[tight.Length + 100];
            if (!ReferenceEquals(AgentIconCopies.Smaller(tight, loose), tight)) return Fail("a small PNG smaller than its encoding should be kept as it is");
            var shorter = tight[..^1];
            if (!ReferenceEquals(AgentIconCopies.Smaller(tight, shorter), shorter)) return Fail("the encoding should be kept when it is smaller");
            var bigFile = Png(600, Colors.SteelBlue);
            if (AgentIconCopies.Smaller(bigFile, new byte[bigFile.Length + 1]).Length == bigFile.Length) return Fail("a PNG larger than the side should never be kept whole");
            Console.WriteLine("PASS: the smaller of the file and its encoding is kept, and never a picture larger than the side");

            // BrimDeck makes copies on a pool thread (AgentCenter), not on the UI thread.
            string pooled = Path.Combine(source, "pooled.png");
            File.WriteAllBytes(pooled, Png(256, Colors.MediumPurple));
            if (Task.Run(() => AgentIconCopies.Make(pooled)).GetAwaiter().GetResult() is not { } fromPool || AgentIconCopies.Read(fromPool) is null)
                return Fail("a copy should be made on a pool thread");
            Console.WriteLine("PASS: a copy is made on a pool thread");

            File.Delete(big);
            if (AgentIconCopies.Read(first) is null) return Fail("the copy should outlive the file");
            File.WriteAllBytes(big, Png(300, Colors.SeaGreen));
            File.SetLastWriteTimeUtc(big, DateTime.UtcNow.AddMinutes(1));
            if (AgentIconCopies.Make(big) is not { } changed || changed == first) return Fail("a changed file should give a new copy");
            Console.WriteLine("PASS: the copy outlives the file, and a changed file gives a new copy");

            if (AgentIconCopies.Make(text) is not null) return Fail("a file that is no picture should give no copy");
            if (AgentIconCopies.Make(Path.Combine(source, "gone.png")) is not null) return Fail("a missing file should give no copy");
            if (AgentIconCopies.Make(@"\\server\share\icon.png") is not null) return Fail("a network path should give no copy");
            if (AgentIconCopies.Make("icon.png") is not null) return Fail("a relative path should give no copy");
            if (AgentIconCopies.Read("agent-icon:..\\..\\secret") is not null || AgentIconCopies.Read("file:" + small) is not null) return Fail("only a copy's own name should be read");
            Console.WriteLine("PASS: no copy of what is no picture, missing, on a network share or relative; only copies are read");

            // Every copy is made old; Clean keeps the one a session refers to and deletes the rest.
            foreach (var file in Directory.EnumerateFiles(copies)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-1));
            AgentIconCopies.Clean(new HashSet<string>(StringComparer.Ordinal) { other });
            if (AgentIconCopies.Read(other) is null) return Fail("Clean should keep a copy a session refers to");
            if (AgentIconCopies.Read(first) is not null || AgentIconCopies.Read(changed) is not null) return Fail("Clean should delete the copies no session refers to");
            // A copy just made is kept while its report is on the way.
            if (AgentIconCopies.Make(big) is not { } young) return Fail("the changed file should be copied again");
            AgentIconCopies.Clean(new HashSet<string>(StringComparer.Ordinal));
            if (AgentIconCopies.Read(young) is null) return Fail("Clean should keep a copy made within the last minute");
            Console.WriteLine("PASS: Clean deletes only old copies no session refers to");
            return 0;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    // A square PNG of the given size: a filled circle, as an icon is, on a transparent ground.
    private static byte[] Png(int size, Color color)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawEllipse(new SolidColorBrush(color), null, new System.Windows.Point(size / 2d, size / 2d), size / 2d, size / 2d);
        var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static int Fail(string message) { Console.Error.WriteLine("FAIL: " + message); return 1; }
}
