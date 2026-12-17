using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrimDeck;
using BrimDeck.Core;
using BrimDeck.Core.Agenda;

// The collapsed row's one line (CompactLine, CompactText), checked on the row's own parts drawn offscreen at 100 to 300 % and at
// several heights of the row: the system readings, the devices' batteries, the quota rings, the notices and the agents with their
// words, the file count, the title, the weather, the equalizer and every clock: each style, 24 and 12 hours, with and without
// seconds, and each place and kind of date. Each part is put in the row as the window puts it (CompactLine.Top) and rendered.
//   - Every piece of text is drawn through CompactText (or says what it drew, as the clock does): a text block in a part fails.
//   - The text of each part is centred on the row's midline: the middle of its pieces' inks, from the top of the highest to the
//     foot of the lowest, so that a piece alone stands on the midline and pieces stacked (the date over the time, a share over a
//     temperature) stand about it together.
//   - Every piece drawn as text, drawn again alone in its font, size and kind at the very place it was drawn, has the middle of its
//     ink within 0.52 of a device pixel of its line, as the screen draws it at that fraction of a pixel. A piece filled as its
//     outline lies where its outline is put, which the first check sees; its pixels are not measured, as a thin stroke's faint edge
//     row cannot say how much of the row the stroke covers to subpixel precision. Half a pixel off either way, as ink an odd number
//     of rows tall is on a line on a pixel's edge, it stands above the line, not below (CompactRaster.Higher), the clock's too.
//   - A mark set in CompactMark has the middle of its box on the row's midline.
//   - The pixel clock, whose blocks keep to whole device pixels, may stand half a pixel off: an odd number of rows cannot be
//     centred on a line on a pixel's edge (Excepted). Then it stands above the line, as the text does.
// Nothing is shown and no settings are read. With a folder given, each row is also saved enlarged with the midline drawn in.
//   dotnet run -c Release --project tests/BrimDeck.IslandChecks -- line [folder]
internal static class CompactLineChecks
{
    // How far a middle may lie from its line, in device pixels (CompactText.Tolerance), and how far a line from the midline.
    private const double Allowed = CompactText.Tolerance, Placed = .01;

    public static int Run(string? folder)
    {
        // The clock's own fonts are read through pack URIs, which an Application registers.
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var main = new Window();
        app.MainWindow = main;
        Motion.Enabled = false;
        if (folder is not null) Directory.CreateDirectory(folder);
        var failures = new List<string>();
        int pieces = 0, parts = 0;
        int inkPieces = 0, aboveTenth = 0, aboveFifth = 0, aboveQuarter = 0, pixelBlocks = 0, halfAbove = 0, halfBelow = 0;
        double worst = 0, exceptedWorst = 0;
        string worstAt = "", exceptedAt = "";
        var drawn = new List<CompactText.Piece>();
        CompactText.Drawn = drawn.Add;
        try
        {
            // In Chinese and in English: the date's words, the drive's tags and the planner's words are the language's own.
            foreach (string language in new[] { Loc.Chinese, Loc.English })
            foreach (double dpi in new[] { 1, 1.25, 1.5, 1.75, 2, 2.25, 2.5, 3 })
                foreach (double scale in new[] { 1, .875, 1.125, 1.25, 1.5 })
                {
                    Loc.Use(language);
                    // The rings and the letters in them read the scale from the main window.
                    VisualTreeHelper.SetRootDpi(main, new DpiScale(dpi, dpi));
                    var layout = CompactMusicLayout.Calculate(2000, scale, true, 1, true, 0, 0, true, ring: QuotaRing.Single);
                    double row = layout.RowHeight, midline = CompactLine.Middle(row, dpi);
                    string at = $"{language} {dpi * 100:0}% x{scale} (row {row * dpi:0.##} px)";
                    var pictures = new List<(byte[] Pixels, int Width, int Height)>();
                    foreach (var (name, part) in Parts(scale, dpi, layout))
                    {
                        parts++;
                        drawn.Clear();
                        var (host, pixels, width, height) = Render(part, row, dpi);
                        if (folder is not null && scale == 1 && language == Loc.Chinese) pictures.Add((pixels, width, height));
                        void Fail(string what) => failures.Add($"{at} {name}: {what}");
                        if (part is MonitorStrip strip && scale == 1 && language == Loc.Chinese)
                        {
                            strip.CacheScrollingFaces(true);
                            if (VisualTreeHelper.GetChild(strip, 0) is not ContainerVisual faces ||
                                faces.CacheMode is not BitmapCache cache || Math.Abs(cache.RenderAtScale * MainWindow.SystemScale - dpi) > 1e-6)
                                Fail("scrolling readings should cache their steady layer at monitor resolution");
                            for (int i = 1; i < VisualTreeHelper.GetChildrenCount(strip); i++)
                                if (VisualTreeHelper.GetChild(strip, i) is ContainerVisual { CacheMode: not null })
                                    Fail("the animated dials and columns must stay outside the scrolling cache");
                            strip.CacheScrollingFaces(false);
                            if (VisualTreeHelper.GetChild(strip, 0) is ContainerVisual { CacheMode: not null })
                                Fail("a resting strip should release its scrolling cache");
                        }
                        // Text drawn past CompactText.
                        foreach (var element in Tree(part))
                            if (element is TextBlock or TextBoxBase or AccessText or Glyphs or Label)
                                Fail($"{element.GetType().Name} \"{Said(element)}\" is not drawn through CompactText");
                        // The marks in CompactMark: the middle of the box on the midline.
                        foreach (var mark in Tree(part).OfType<CompactMark>())
                            if (mark.Child is FrameworkElement child)
                            {
                                double middle = child.TransformToAncestor(host).Transform(new Point(0, child.ActualHeight / 2)).Y;
                                if (Math.Abs(middle - midline) * dpi > Placed) Fail($"a mark's middle lies {(middle - midline) * dpi:+0.00;-0.00} px off the midline");
                            }
                        var seen = drawn.Where(piece => piece.Text.Trim().Length > 0).Select(piece => (Piece: piece, Middle: Absolute(piece, host))).ToList();
                        if (seen.Count == 0 && Texted(name)) Fail("drew no text through CompactText");
                        pieces += seen.Count;
                        // The lines: alone on the midline, or stacked about it together.
                        foreach (var group in seen.GroupBy(item => item.Piece.Owner))
                        {
                            double top = group.Min(item => item.Middle - item.Piece.Ink / 2), bottom = group.Max(item => item.Middle + item.Piece.Ink / 2);
                            double centre = (top + bottom) / 2;
                            if (Math.Abs(centre - midline) * dpi > Placed)
                                Fail($"\"{string.Join(" / ", group.Select(item => item.Piece.Text).Distinct())}\" stands {(centre - midline) * dpi:+0.00;-0.00} px off the midline");
                        }
                        // The ink of what is drawn as text: each piece drawn again alone, at the same place. The pixel clock's blocks by
                        // their ink in the part.
                        foreach (var (piece, middle) in seen)
                        {
                            double off = piece.Face is { } face && !piece.Outline ? Reference(piece, face, host, middle, dpi)
                                : Excepted(name) && piece.Face is null ? Own(pixels, width, height, piece, host, middle, dpi) : double.NaN;
                            if (double.IsNaN(off))
                            {
                                if (piece.Face is not null && !piece.Outline) Fail($"no measurable reference ink for \"{piece.Text}\"");
                                continue;
                            }
                            if (Excepted(name) && piece.Face is null)
                            {
                                pixelBlocks++;
                                if (Math.Abs(off) > exceptedWorst) { exceptedWorst = Math.Abs(off); exceptedAt = $"{at} {name} \"{piece.Text}\": {off:+0.00;-0.00} px"; }
                                // Whole blocks of whole pixels: an odd number of rows stands half a pixel off a line on a pixel's edge, no more.
                                if (Math.Abs(off) > .5 + Placed) Fail($"\"{piece.Text}\" (pixel blocks) has its ink's middle {off:+0.00;-0.00} px off its line, more than half a pixel");
                                // Half a pixel off, the blocks stand above the line, as the text does.
                                if (off > .495) Fail($"\"{piece.Text}\" (pixel blocks) stands {off:+0.00} px below its line, where the pixel above was allowed");
                                continue;
                            }
                            inkPieces++;
                            if (Math.Abs(off) > .1) aboveTenth++;
                            if (Math.Abs(off) > .2) aboveFifth++;
                            if (Math.Abs(off) > .25) aboveQuarter++;
                            if (Math.Abs(off) > worst) { worst = Math.Abs(off); worstAt = $"{at} {name} \"{piece.Text}\": {off:+0.000000;-0.000000} px"; }
                            // Device coordinates round-trip through DIPs. Discard only binary floating-point noise.
                            if (Math.Round(Math.Abs(off), 10) > Allowed) Fail($"\"{piece.Text}\" ({piece.Kind}) has its ink's middle {off:+0.00;-0.00} px off its line");
                            // Half a pixel either way, the piece takes the pixel above (CompactRaster.Higher): Chinese half a pixel
                            // low reached two rows below the digits beside it.
                            if (off > .495) { halfBelow++; Fail($"\"{piece.Text}\" ({piece.Kind}) stands {off:+0.00} px below its line, where the pixel above was allowed"); }
                            if (off < -.45) halfAbove++;
                        }
                    }
                    if (folder is not null && scale == 1 && language == Loc.Chinese) Save(pictures, (int)Math.Round(midline * dpi), Path.Combine(folder, $"line-{dpi * 100:0}.png"));
                }
        }
        finally { CompactText.Drawn = null; Loc.Use(Loc.Chinese); main.Close(); }
        foreach (var failure in failures.Take(Environment.GetEnvironmentVariable("BRIMDECK_LINE_ALL") is null ? 60 : int.MaxValue)) Console.WriteLine("FAIL " + failure);
        if (failures.Count > 60) Console.WriteLine($"... and {failures.Count - 60} more");
        Console.WriteLine($"{inkPieces} text ink measurements: >0.1 px {aboveTenth}, >0.2 px {aboveFifth}, >0.25 px {aboveQuarter}; about half a pixel above {halfAbove}, below {halfBelow}; {pixelBlocks} pixel-clock measurements counted separately");
        Console.WriteLine($"{parts} parts, {pieces} pieces of text recorded; worst ink drawn as text: {worstAt}");
        Console.WriteLine($"the pixel clock (half a pixel allowed): its blocks up to {exceptedWorst:0.00} px off the line, {exceptedAt}");
        Console.WriteLine(failures.Count == 0
            ? "PASS: at 100 to 300 % and five heights, every piece of the collapsed row's text is drawn through CompactText, stands on the midline (or two about it), and has its ink within 0.52 of a pixel of its line"
            : $"{failures.Count} collapsed row line checks failed");
        return failures.Count == 0 ? 0 : 1;
    }

    // The pixel clock draws its blocks on whole device pixels, seven blocks tall: an odd number of pixels tall where its block is,
    // so its middle lies half a pixel off a midline between two pixels; centred exactly, every block's edges would be blurred.
    private static bool Excepted(string name) => name.StartsWith("clock Pixel", StringComparison.Ordinal);
    // The parts that show words: all but the marks alone (the planner's last level shows its marks with a dot).
    private static bool Texted(string name) => name is not ("Columns" or "quota" or "equalizer") && !name.EndsWith("as a dial alone", StringComparison.Ordinal)
        && !name.EndsWith($"level {AgendaStripView.Levels - 1}", StringComparison.Ordinal);

    private static IEnumerable<FrameworkElement> Tree(DependencyObject root)
    {
        if (root is FrameworkElement element) yield return element;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Tree(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static string Said(FrameworkElement element) => element switch { TextBlock text => text.Text, TextBox box => box.Text, _ => "" };

    // A piece's line in the host's coordinates.
    private static double Absolute(CompactText.Piece piece, Visual host)
        => piece.Owner is Visual owner && owner.FindCommonVisualAncestor(host) is not null ? owner.TransformToAncestor(host).Transform(new Point(piece.Left, piece.Middle)).Y : piece.Middle;

    // The middle of the ink of the piece's sample, drawn by CompactText alone at the same height (and the same fraction of a
    // device pixel), less its line, in device pixels.
    private static double Reference(CompactText.Piece piece, Typeface face, Visual host, double middle, double dpi)
    {
        var (kind, size) = (piece.Kind, piece.Size);
        // Every piece is centred by its kind's sample (CompactText.Sample).
        string sample = CompactText.Sample(kind);
        var keep = CompactText.Drawn;
        CompactText.Drawn = null;
        try
        {
            var visual = new DrawingVisual();
            double advance;
            // The WPF clock measures its sample at 4 DIPs. DirectWrite measures at the piece's
            // horizontal device-pixel phase, which can change how much of a slanted stroke covers an edge row.
            using (var dc = visual.RenderOpen())
            {
                // The clock preserves the shaping and positions of its embedded faces.
                if (piece.Owner is ClockFace)
                {
                    var formatted = new FormattedText(sample, System.Globalization.CultureInfo.CurrentUICulture,
                        FlowDirection.LeftToRight, face, size, Brushes.White, dpi);
                    double baseline = CompactText.PlaceClockText(face, size, kind, middle, dpi);
                    advance = formatted.WidthIncludingTrailingWhitespace;
                    GlyphPaint.Draw(dc, formatted, new Point(4, baseline - formatted.Baseline));
                }
                else
                {
                    double left = piece.Owner.TransformToAncestor(host).Transform(new Point(piece.Left, piece.Middle)).X;
                    double x = (Math.Ceiling(4 * dpi) + PixelGrid.Phase(left * dpi)) / dpi;
                    advance = CompactText.Draw(dc, visual, sample, face, size, Brushes.White, x, middle, dpi);
                }
            }
            int width = (int)Math.Ceiling((advance + 8) * dpi), height = (int)Math.Ceiling((middle + 2 * size) * dpi);
            var bitmap = new RenderTargetBitmap(width, height, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            return Centre(pixels, width, height, 0, width - 1, 0, height - 1) - middle * dpi;
        }
        finally { CompactText.Drawn = keep; }
    }

    // The middle of the ink the part drew in the piece's columns, within a line's height of its line, less the line.
    private static double Own(byte[] pixels, int width, int height, CompactText.Piece piece, Visual host, double middle, double dpi)
    {
        if (piece.Owner is not Visual owner) return double.NaN;
        double left = owner.TransformToAncestor(host).Transform(new Point(piece.Left, 0)).X;
        int from = Math.Max(0, (int)Math.Floor(left * dpi)), to = Math.Min(width - 1, (int)Math.Ceiling((left + piece.Width) * dpi));
        // Half a pixel past its ink each way, and no further: a line stacked over or under it (the time under the date) begins a
        // pixel or more away.
        int top = Math.Max(0, (int)Math.Floor((middle - piece.Ink / 2) * dpi - .5)), bottom = Math.Min(height - 1, (int)Math.Ceiling((middle + piece.Ink / 2) * dpi + .5) - 1);
        return Centre(pixels, width, height, from, to, top, bottom) - middle * dpi;
    }

    // The ink's middle in device pixels, each edge row counted for as much of it as is covered (its most opaque pixel).
    private static double Centre(byte[] pixels, int width, int height, int fromX, int toX, int fromY, int toY)
    {
        var rows = new double[height];
        for (int y = fromY; y <= toY; y++)
            for (int x = fromX; x <= toX; x++) rows[y] = Math.Max(rows[y], pixels[(y * width + x) * 4 + 3] / 255.0);
        int first = Array.FindIndex(rows, v => v > .02), last = Array.FindLastIndex(rows, v => v > .02);
        return first < 0 ? double.NaN : (first + 1 - rows[first] + last + rows[last]) / 2;
    }

    // The row's parts.
    private static IEnumerable<(string Name, FrameworkElement Part)> Parts(double scale, double dpi, CompactMusicLayout layout)
    {
        var look = PanelTheme.Main;
        var settings = new DeckSettings();
        var colors = MonitorThemeColors.Strip(settings, look);
        // Every reading the strip shows, with figures in each: the cores at full load, so the columns show their whole height; a
        // temperature for the processor, the graphics and the drive; the power, the battery, the frame rate and the traffic's totals.
        var core = new CoreSample(0, 0, CoreTier.Performance, 1, 1, 2000d, 4000);
        var drive = new StorageDrive(0, "check", [new StorageVolume(CompactSources.Default[0], "", 1_000_000_000_000, 380_000_000_000)])
        {
            SolidState = true, Temperature = new DiskTemperature("check", 41), Activity = new DiskActivity(.23, 12_400_000, 3_100_000)
        };
        var snapshot = new MonitorSnapshot(DateTimeOffset.Now, 2, new CpuSample([core, core with { Id = 1 }], 3000d) { Temperature = 63 }, new MemorySample(100, 81, 10, 100),
            new NetworkSample(118_000, 181_000) { DownTotalBytes = 3.4e9, UpTotalBytes = 2.1e8 }, new GpuSample(.5, 4_000_000_000UL) { Temperature = 58, DedicatedTotal = 8_000_000_000 },
            Reading<ProcessList>.Unavailable("check"))
        {
            Storage = [drive],
            Power = new PowerSample(42.5, PowerOrigin.Measured, PowerSource.Battery, []),
            Battery = new BatterySample(.76, BatteryState.Charging, 1),
            Frames = new FrameSample(144, "check")
        };
        MonitorStrip Strip(CompactReading reading)
        {
            var strip = new MonitorStrip([reading], colors, scale, false, new StripPresence(), dpi);
            strip.Update(snapshot, false);
            strip.Width = strip.PreferredWidth;
            return strip;
        }
        foreach (var item in Enum.GetValues<CompactMonitorItems>())
        {
            if (item is CompactMonitorItems.None or CompactMonitorItems.All or CompactMonitorItems.Temperature or CompactMonitorItems.Battery) continue;
            yield return ($"{item}", Strip(new CompactReading { Item = item }));
            if (!CompactFigures.Has(item)) continue;
            var every = CompactFigures.Offered(item).ToList();
            yield return ($"{item} with every figure", Strip(new CompactReading { Item = item, Figures = every }));
            yield return ($"{item} with every figure in line", Strip(new CompactReading { Item = item, Figures = every, FiguresInLine = true }));
            if (item != CompactMonitorItems.Storage) yield return ($"{item} as a dial alone", Strip(new CompactReading { Item = item, ShowValue = false }));
            // The drive's temperature alone after its rates, in the row's type.
            else yield return ($"{item} with its rates and temperature", Strip(new CompactReading { Item = item, Figures = [CompactFigures.Speed, CompactFigures.Temperature] }));
        }
        var devices = new DeviceStrip(new StripDevices([new StripDevice("Mouse", DeviceKind.Mouse, 81, false, MemoryLevel.Normal, "#FFFFFF", "#FFFFFF")], true), scale);
        devices.Width = devices.PreferredWidth;
        yield return ("device", devices);
        yield return ("quota", new QuotaCarousel([(new double?[] { 60 }, "#E08A4A", "check", "", false)], layout.RingSize, layout.RingThickness, layout.RingScale, layout.RingGap, 1, 0, animate: false, rowHeight: layout.RowHeight));
        // The words beside the rings (DeckSettings.QuotaRingNames and the rest): a name, two quotas with label, figure and reset,
        // and a stale one; laid in the row, and pinned beside its ring as when it scrolls.
        QuotaStripItem Detailed(bool stale) => new([60], "#E08A4A", "check", "", stale, "Claude 代码",
            [new("5h", "42%", "2h 15m"), new(Loc.T("周", "1w"), "27%", "4d 3h")]);
        yield return ("quota details", new QuotaStrip([Detailed(false), Detailed(true)], layout, Math.Round(12 * layout.Scale), dpi, look));
        yield return ("quota details pinned", QuotaStrip.CreatePinnedRow(Detailed(false), layout, dpi, 400 * layout.Scale, 0, TimeSpan.Zero, false, 0, look, out _));
        // Without rings (QuotaRingStyle.None): the words alone, with a balance's amount as the figure.
        QuotaStripItem Ringless(bool stale) => new([60], "#E08A4A", "check", "", stale, "DeepSeek",
            [new(Loc.T("账户余额", "Account balance"), "¥12.50", "")], Ringless: true);
        yield return ("quota words without rings", new QuotaStrip([Ringless(false), Ringless(true)], layout, Math.Round(12 * layout.Scale), dpi, look));
        yield return ("quota words without rings pinned", QuotaStrip.CreatePinnedRow(Ringless(false), layout, dpi, 400 * layout.Scale, 0, TimeSpan.Zero, false, 0, look, out _));
        // The notices' icon and their number; an agent's words in Chinese; the file count.
        double s = CompactMusicLayout.SafeScale(scale);
        FrameworkElement Stack() => CompactStacks.Stack([(CompactStacks.Icon(null, CompactStacks.Diameter(s), s, look, "Q", Colors.Orange), 0.0)], s);
        yield return ("notices", CompactStacks.Row(Stack(), CompactStacks.Words("18", s, look.Primary), s, dpi));
        // The newest notice's words after the icons (MainWindow.NoticeSummary): the sender, the words, cut with an ellipsis, the total.
        double size = CompactMusicLayout.Half(11.5 * s);
        var summary = new CompactWords("张三 Zhang", size, look.Primary, FontWeights.SemiBold).Add("  ", size, look.Primary).Add("晚上一起吃饭吗？Dinner at 7pm, by the river", size, look.Secondary);
        summary.TrimRun(2, 120 * s);
        yield return ("notice summary", CompactStacks.Row(Stack(), summary.Add("  18", size, look.Primary, FontWeights.SemiBold), s, dpi));
        yield return ("notice summary 2", CompactStacks.Row(Stack(), new CompactWords("产品群", size, look.Primary, FontWeights.SemiBold).Add("  ", size, look.Primary).Add("小林：下午三点的会改到四点", size, look.Secondary), s, dpi));
        yield return ("notice summary 3", CompactStacks.Row(Stack(), new CompactWords("李四", size, look.Primary, FontWeights.SemiBold).Add("  ", size, look.Primary).Add("好，七点见", size, look.Secondary).Add("  3", size, look.Primary, FontWeights.SemiBold), s, dpi));
        yield return ("agents", CompactStacks.Row(Stack(), CompactStacks.Words("3 个运行中", s, look.Secondary).Add("  18", CompactMusicLayout.Half(11.5 * s), look.Primary, FontWeights.SemiBold), s, dpi));
        yield return ("files", CompactStacks.Tray(18, scale, dpi, look));
        // The title, in Chinese, Latin letters and figures.
        yield return ("title", new MusicMarquee { Text = "晴天 Jay 2003", Width = 120 * scale, Height = layout.TextHeight, FontSize = layout.TextFont, Middle = CompactLine.Middle(layout.TextHeight, dpi) });
        // A lyric being sung (its sweep's brushes on its characters): fitting, and too long with fading ends, whose sung part
        // takes the fading brush and the rest the sweep's.
        LyricWord[] words = [new(0, 3), new(1, 4), new(2, 5)];
        foreach (var (name, width, fade) in new[] { ("lyric", 160.0, false), ("lyric fading", 60.0, true) })
        {
            var lyric = new MusicMarquee { Text = "晴天 Jay 2003", Width = width * scale, Height = layout.TextHeight, FontSize = layout.TextFont, Middle = CompactLine.Middle(layout.TextHeight, dpi), InkFade = fade };
            lyric.Karaoke(words, new LyricSweep(4.5, 4, 0));
            yield return (name, lyric);
        }
        yield return ("equalizer", new MusicEqualizer { Bars = 4, Width = layout.EqualizerSize, Height = layout.EqualizerHeight, BarWidth = layout.EqualizerBar, OnRowLine = true });
        // The planner: an event soon, the to-dos and a note, each form, at each level of shortening.
        var now = new DateTime(2026, 11, 22, 16, 10, 0);
        var parcel = new AgendaEvent { Id = "check", Title = "取快递 Parcel 2", Start = now.AddMinutes(20), End = now.AddMinutes(50) };
        var content = new AgendaStripContent(new AgendaStripEvent(parcel, AgendaStripState.Soon, 0), new AgendaStripTodos(3, 0, "交房租 Rent", 0), "周报发给老陈 Report");
        AgendaStripKind[] kinds = [AgendaStripKind.Event, AgendaStripKind.Todo, AgendaStripKind.Note];
        foreach (var eventForm in Enum.GetValues<AgendaStripEventForm>())
            foreach (var todoForm in Enum.GetValues<AgendaStripTodoForm>())
                for (int level = 0; level < AgendaStripView.Levels; level++)
                {
                    var agenda = AgendaStripView.Row(content, kinds, now, eventForm, todoForm, level, 160 * scale, scale, dpi, look).Element;
                    agenda.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    agenda.Width = Math.Ceiling(agenda.DesiredSize.Width);
                    yield return ($"agenda {eventForm} {todoForm} level {level}", agenda);
                }
        // The weather: the temperature; with the place and the condition; with an active warning dot (must not widen the row).
        FrameworkElement Weather(WeatherSettings weather, WeatherLive.WarningDigest? warning = null)
        {
            var badge = CompactWeatherBadge.Build("Southampton", 13, 12, 61, true, weather, scale, look.Primary, look.Secondary, new WeatherInks(look), dpi, look, warning);
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            badge.Width = Math.Ceiling(badge.DesiredSize.Width); badge.Height = badge.DesiredSize.Height;
            return badge;
        }
        var plainWeather = Weather(new WeatherSettings());
        var warnedWeather = Weather(new WeatherSettings(), new WeatherLive.WarningDigest(WarningTone.Red, 2, "暴雨红色预警 +1", null));
        if (Math.Abs(warnedWeather.Width - plainWeather.Width) > 0.01)
            throw new InvalidOperationException($"Compact weather warning dot widened badge from {plainWeather.Width:0.###} to {warnedWeather.Width:0.###}");
        yield return ("weather", plainWeather);
        yield return ("weather with warning dot", warnedWeather);
        yield return ("weather with place and condition", Weather(new WeatherSettings { CompactCity = true, CompactCondition = true }));
        // Every clock style, 24 and 12 hours, with and without seconds; then each place of the date, in digits and in words.
        var time = new DateTime(2026, 12, 2, 21, 44, 38);
        ClockFace Clock(ClockStyle style, bool h24, bool seconds, ClockDate? date)
        {
            var clock = new ClockFace(style, h24, seconds, [Colors.White], time, scale, look, date) { Effect = null, Dpi = dpi };
            clock.Width = clock.ReservedWidth;
            return clock;
        }
        foreach (var style in Enum.GetValues<ClockStyle>())
        {
            foreach (bool h24 in new[] { true, false })
                foreach (bool seconds in new[] { false, true })
                    yield return ($"clock {style} {(h24 ? "24h" : "12h")}{(seconds ? " seconds" : "")}", Clock(style, h24, seconds, null));
            foreach (var position in Enum.GetValues<ClockDatePosition>())
                foreach (var format in Enum.GetValues<ClockDateFormat>())
                    yield return ($"clock {style} date {position} {format}", Clock(style, true, false, new ClockDate(position, format, ClockWeekday.After)));
        }
    }

    // The part in a row of its own, where the window puts it, as device pixels (BGRA).
    private static (Canvas Host, byte[] Pixels, int Width, int Height) Render(FrameworkElement part, double row, double dpi)
    {
        part.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double partWidth = double.IsFinite(part.Width) ? part.Width : part.DesiredSize.Width, partHeight = double.IsFinite(part.Height) ? part.Height : part.DesiredSize.Height;
        double width = Math.Ceiling(partWidth) + 4;
        // No layout rounding: outside a window an element rounds to the system's scale, not to the one rendered at. In the window
        // the parts' tops are whole device pixels (CompactLine.Top) and what stands inside them is kept off the rounding.
        var host = new Canvas { Width = width, Height = row, UseLayoutRounding = false };
        part.UseLayoutRounding = false;
        Canvas.SetLeft(part, Math.Round(2 * dpi) / dpi); Canvas.SetTop(part, CompactLine.Top(row, partHeight, dpi));
        host.Children.Add(part);
        VisualTreeHelper.SetRootDpi(host, new DpiScale(dpi, dpi));
        host.Measure(new Size(width, row)); host.Arrange(new Rect(0, 0, width, row)); host.UpdateLayout();
        int w = (int)Math.Ceiling(width * dpi), h = (int)Math.Ceiling(row * dpi) + 2;
        var bitmap = new RenderTargetBitmap(w, h, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
        bitmap.Render(host);
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        return (host, pixels, w, h);
    }

    // The parts side by side on a dark surface, four times enlarged, with the midline in red.
    private static void Save(List<(byte[] Pixels, int Width, int Height)> pictures, int middle, string path)
    {
        const int Zoom = 4;
        int width = pictures.Sum(picture => picture.Width), height = pictures.Max(picture => picture.Height);
        var sheet = new byte[width * Zoom * height * Zoom * 4];
        int left = 0;
        foreach (var (pixels, w, h) in pictures)
        {
            for (int y = 0; y < height; y++)
                for (int x = 0; x < w; x++)
                {
                    byte b = 0x12, g = 0x12, r = 0x12;
                    if (y < h)
                    {
                        int at = (y * w + x) * 4, alpha = pixels[at + 3];
                        b = (byte)(pixels[at] + b * (255 - alpha) / 255); g = (byte)(pixels[at + 1] + g * (255 - alpha) / 255); r = (byte)(pixels[at + 2] + r * (255 - alpha) / 255);
                    }
                    for (int dy = 0; dy < Zoom; dy++)
                        for (int dx = 0; dx < Zoom; dx++)
                        {
                            int to = ((y * Zoom + dy) * width * Zoom + (left + x) * Zoom + dx) * 4;
                            bool line = y == middle && dy == 0;
                            sheet[to] = line ? (byte)0x30 : b; sheet[to + 1] = line ? (byte)0x30 : g; sheet[to + 2] = line ? (byte)0xFF : r; sheet[to + 3] = 255;
                        }
                }
            left += w;
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width * Zoom, height * Zoom, 96, 96, PixelFormats.Bgra32, null, sheet, width * Zoom * 4)));
        using var file = File.Create(path);
        encoder.Save(file);
    }
}
