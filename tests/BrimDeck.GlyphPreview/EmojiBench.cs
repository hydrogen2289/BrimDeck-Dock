using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;
using BrimDeck.Core;

// Trial (#559): emoji drawn now with Direct2D against the PNG made ahead in a browser, in time, memory and looks.
//   dotnet run -c Release --project tests/BrimDeck.GlyphPreview -- emoji <output folder>
internal static class EmojiBench
{
    // Threads: 300 emoji (about three screens) made by 1, 2, 4, 8 and 16 threads at once, each at a size not made before.
    // PNG only: every emoji decoded at 150 % by 1, 4, 8 and 16 threads, the order turned each round; wall time and CPU time.
    public static int PngThreads(int rounds)
    {
        var all = PickerCatalog.EmojiGroups.SelectMany(g => g.Items).Select(i => i.Text).Where(PickerGlyphs.Drawable).ToList();
        int[] counts = [1, 4, 8, 16];
        var wall = counts.ToDictionary(c => c, _ => new List<double>());
        var cpu = counts.ToDictionary(c => c, _ => new List<double>());
        for (int round = -1; round < rounds; round++)
        {
            var order = round % 2 == 0 ? counts : counts.Reverse().ToArray();
            foreach (int threads in order)
            {
                var keys = new System.Collections.Concurrent.ConcurrentQueue<string>(all);
                var used = Process.GetCurrentProcess().TotalProcessorTime;
                var watch = Stopwatch.StartNew();
                var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
                {
                    var canvas = new PickerGlyphs.Canvas();
                    while (keys.TryDequeue(out var t)) { var f = EmojiPictures.Find(t)!.Value; canvas.Decode(PickerGlyphs.KeyOf(t, true, 22, 1.5, Colors.White), f.Data, f.Length); }
                }) { Priority = ThreadPriority.BelowNormal }).ToList();
                workers.ForEach(t => t.Start()); workers.ForEach(t => t.Join());
                if (round < 0) continue; // the first round warms up
                wall[threads].Add(watch.Elapsed.TotalMilliseconds * 100 / all.Count);
                cpu[threads].Add((Process.GetCurrentProcess().TotalProcessorTime - used).TotalMilliseconds * 100 / all.Count);
            }
        }
        foreach (int c in counts)
        {
            var w = wall[c].Order().ToList(); var u = cpu[c].Order().ToList();
            Console.WriteLine($"{c,2} threads, {rounds} rounds of {all.Count}: a screen of 100 in {w[0]:0.00} ms best, {w[w.Count / 2]:0.00} median, {w[^1]:0.00} worst; CPU {u[u.Count / 2]:0.00} ms a screen (median)");
        }
        return 0;
    }

    public static int Threads()
    {
        var all = PickerCatalog.EmojiGroups.SelectMany(g => g.Items).Select(i => i.Text).Where(PickerGlyphs.Drawable).ToList();
        var sample = all.Take(300).ToList();
        int pixels = 26;
        foreach (bool baked in new[] { false, true })
            foreach (int threads in new[] { 1, 2, 4, 8, 16 })
            {
                for (int round = 0; round < 2; round++)
                {
                    int size = pixels++;
                    var keys = new System.Collections.Concurrent.ConcurrentQueue<PickerGlyphs.Key>(sample.Select(t => PickerGlyphs.KeyOf(t, true, size, 1, Colors.White)));
                    var cpu = Process.GetCurrentProcess().TotalProcessorTime;
                    var watch = Stopwatch.StartNew();
                    var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
                    {
                        var canvas = new PickerGlyphs.Canvas();
                        while (keys.TryDequeue(out var key))
                            if (baked) { var f = EmojiPictures.Find(key.Text)!.Value; canvas.Decode(key, f.Data, f.Length); } else canvas.Draw(key);
                    }) { Priority = ThreadPriority.BelowNormal }).ToList();
                    workers.ForEach(t => t.Start());
                    workers.ForEach(t => t.Join());
                    double wall = watch.Elapsed.TotalMilliseconds;
                    double used = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
                    if (round == 1 || !baked) Console.WriteLine($"{(baked ? "PNG  " : "drawn")} {threads,2} threads, {size} px: 300 in {wall,7:0.0} ms, {wall / 3,6:0.0} ms a screen of 100, CPU {used,7:0} ms");
                }
            }
        return 0;
    }

    // Memory: every emoji at 150 % kept, made from PNG ("png") or drawn ("draw"), in a process of its own; Task Manager's figure.
    public static int Memory(string how)
    {
        var all = PickerCatalog.EmojiGroups.SelectMany(g => g.Items).Select(i => i.Text).Where(PickerGlyphs.Drawable).ToList();
        _ = EmojiPictures.Find(all[0]);
        long before = Settle();
        var kept = new System.Collections.Concurrent.ConcurrentBag<PickerGlyphs.Glyph?>();
        int threads = how.Length > 4 && int.TryParse(how[how.TrimEnd("0123456789".ToCharArray()).Length..], out int n) ? n : 1;
        bool png = how.StartsWith("png");
        var queue = new System.Collections.Concurrent.ConcurrentQueue<string>(all);
        var workers = Enumerable.Range(0, threads).Select(_ => new Thread(() =>
        {
            var canvas = new PickerGlyphs.Canvas();
            while (queue.TryDequeue(out var t))
            {
                var key = PickerGlyphs.KeyOf(t, true, 22, 1.5, Colors.White);
                kept.Add(png ? canvas.Decode(key, EmojiPictures.Find(t)!.Value.Data, EmojiPictures.Find(t)!.Value.Length) : canvas.Draw(key));
            }
        })).ToList();
        workers.ForEach(t => t.Start()); workers.ForEach(t => t.Join());
        long after = Settle();
        long pixels = kept.Sum(g => g is null ? 0L : g.Image.PixelWidth * g.Image.PixelHeight * 4L);
        kept.Clear();
        long dropped = Settle();
        Console.WriteLine($"{how}: {all.Count} emoji at 150 %: private working set {before / 1048576.0:0.0} -> {after / 1048576.0:0.0} MB (+{(after - before) / 1048576.0:0.0} MB), the pictures' pixels {pixels / 1048576.0:0.0} MB; pictures let go: {dropped / 1048576.0:0.0} MB");
        return 0;
    }
    private static long Settle()
    {
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Thread.Sleep(300);
        var counters = new Counters { cb = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Counters>() };
        return GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.cb) ? (long)counters.PrivateWorkingSetSize : -1;
    }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct Counters
    {
        public uint cb, PageFaultCount;
        public nuint PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
            QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage, PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }
    [System.Runtime.InteropServices.DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(IntPtr process, ref Counters counters, uint size);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var all = PickerCatalog.EmojiGroups.SelectMany(g => g.Items).Select(i => i.Text).Where(PickerGlyphs.Drawable).ToList();
        int missing = all.Count(t => EmojiPictures.Find(t) is null);
        Console.WriteLine($"{all.Count} emoji drawable here, {missing} without a PNG");
        const double size = 22; // the standard page's emoji size
        var sample = all.Take(300).ToList();
        double Each(Func<string, PickerGlyphs.Glyph?> make, List<string> texts, out long bytes)
        {
            bytes = 0;
            var watch = Stopwatch.StartNew();
            foreach (var t in texts) if (make(t) is { } g) bytes += g.Image.PixelWidth * g.Image.PixelHeight * 4;
            return watch.Elapsed.TotalMilliseconds / texts.Count;
        }
        PickerGlyphs.Key K(string t, double scale) => PickerGlyphs.KeyOf(t, true, size, scale, Colors.White);
        foreach (double scale in new[] { 1.0, 1.5, 2.0 })
        {
            var decode = new PickerGlyphs.Canvas();
            var draw = new PickerGlyphs.Canvas();
            var sampleAt = sample;
            double png = Each(t => { var f = EmojiPictures.Find(t)!.Value; return decode.Decode(K(t, scale), f.Data, f.Length); }, sampleAt, out long pngBytes);
            double drawn = Each(t => draw.Draw(K(t, scale)), sampleAt, out long drawnBytes);
            double again = Each(t => draw.Draw(K(t, scale)), sampleAt, out _);
            Console.WriteLine($"scale {scale:0.00} ({Math.Round(size * scale)} px), {sampleAt.Count} emoji: PNG {png:0.000} ms each; drawn {drawn:0.000} ms each, drawn again {again:0.000} ms each; pictures {pngBytes / 1024} KB from PNG, {drawnBytes / 1024} KB drawn");
        }
        // Every emoji at 150 %: the whole page from PNG, on one thread.
        {
            var decode = new PickerGlyphs.Canvas();
            long bytes = 0;
            var watch = Stopwatch.StartNew();
            foreach (var t in all) if (EmojiPictures.Find(t) is { } f && decode.Decode(K(t, 1.5), f.Data, f.Length) is { } g) bytes += g.Image.PixelWidth * g.Image.PixelHeight * 4;
            Console.WriteLine($"all {all.Count} from PNG at 150 %: {watch.Elapsed.TotalMilliseconds:0} ms, pictures {bytes / 1024 / 1024.0:0.0} MB");
        }
        // Side by side: for each scale a row drawn now and a row from PNG, at one device pixel to a pixel.
        var picks = new[] { "😀", "😂", "🥹", "😍", "🤔", "😭", "👍", "🙏", "❤️", "🔥", "🎉", "🐶", "🐜", "🍎", "☕", "⚽", "🚗", "✈️", "💡", "📌", "✅", "⭐", "🌈", "🧑‍💻" }.Where(all.Contains).ToList();
        var visual = new DrawingVisual();
        int width = 0, y = 0;
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x22)), null, new Rect(0, 0, 4000, 4000));
            var label = new Typeface("Segoe UI");
            foreach (double scale in new[] { 1.0, 1.5, 2.0 })
            {
                int cell = (int)Math.Ceiling(36 * scale);
                foreach (bool baked in new[] { false, true })
                {
                    var canvas = new PickerGlyphs.Canvas();
                    dc.DrawText(new FormattedText($"{scale * 100:0}% {(baked ? "PNG" : "drawn")}", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, label, 12, Brushes.Gray, 1), new Point(4, y + cell / 2 - 8));
                    int x = 90;
                    foreach (var t in picks)
                    {
                        var key = K(t, scale);
                        var g = baked ? canvas.Decode(key, EmojiPictures.Find(t)!.Value.Data, EmojiPictures.Find(t)!.Value.Length) : canvas.Draw(key);
                        if (g is not null)
                        {
                            int w = g.Image.PixelWidth, h = g.Image.PixelHeight;
                            dc.DrawImage(g.Image, new Rect(x + (cell - w) / 2, y + (cell - h) / 2, w, h));
                        }
                        x += cell;
                    }
                    width = Math.Max(width, x + 8);
                    y += cell + 2;
                }
                y += 10;
            }
        }
        var bitmap = new RenderTargetBitmap(width, y, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        string file = Path.Combine(folder, "emoji-compare.png");
        using (var stream = File.Create(file)) encoder.Save(stream);
        Console.WriteLine("Wrote " + Path.GetFullPath(file));
        return 0;
    }
}
