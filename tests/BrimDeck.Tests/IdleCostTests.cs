using BrimDeck.Core;

internal static class IdleCostTests
{
    public static void Run(Action<string, bool> check)
    {
        var title = new MarqueeCycle(100, 24, 6, .04);
        var rest = title.StretchAt(0);
        var glide = title.StretchAt(rest.End);
        var carousel = new GlideCycle(40, Discrete: true);
        check("Marquee rests without a clock before gliding, and discrete carousel jumps without moving frames",
            !rest.Moving && glide.Moving && title.Shift(0) == 0 && title.Shift((glide.Start + glide.End) / 2) < 0
            && !carousel.StretchAt(0).Moving && !carousel.StretchAt(carousel.GlideEnd).Moving
            && carousel.Shift(0) == 0 && carousel.Shift(carousel.GlideEnd) == -carousel.Travel);
        Readings(check);
    }

    private static void Readings(Action<string, bool> check)
    {
        check("Idle cost: every whole percent matches formatted text", Enumerable.Range(0, 2001).Select(i => i / 2000d - .0001)
            .Append(double.NaN).Append(2).Append(-1).All(share => MonitorFormat.WholePercent(share).ToString(System.Globalization.CultureInfo.InvariantCulture) == MonitorFormat.Percent(share)));

        CompactMonitorItems[] order = [CompactMonitorItems.Download, CompactMonitorItems.Cpu, CompactMonitorItems.Columns, CompactMonitorItems.Upload, CompactMonitorItems.Memory, CompactMonitorItems.Gpu];
        var shown = CompactMonitorItems.Cpu | CompactMonitorItems.Memory | CompactMonitorItems.Download | CompactMonitorItems.Columns;
        double now = .3;
        Func<CompactMonitorItems, double> width = item => item == CompactMonitorItems.Columns ? 30 : 41, presence = item => item == CompactMonitorItems.Memory ? now : 1;
        var (old, oldTotal) = CompactMonitor.Arrange(order, shown, width, 6, presence);
        var kept = new List<(CompactMonitorItems Item, double X, double Width, double Presence)>();
        double total = CompactMonitor.Arrange(order, shown, width, 6, presence, kept);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) { total = CompactMonitor.Arrange(order, shown, width, 6, presence, kept); total += CompactMonitor.Width(shown, width, 6); }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        check($"Idle cost: arranging into a reused list matches and allocates nothing ({allocated} B for 1000)",
            total >= 0 && kept.SequenceEqual(old) && CompactMonitor.Arrange(order, shown, width, 6, presence, kept) == oldTotal && allocated == 0);

        static MonitorSnapshot Cores(params double[] usage) => MonitorSnapshot.Empty(usage.Length, "") with
        {
            Cpu = new CpuSample([.. usage.Select((u, i) => new CoreSample(i, 0, CoreTier.Unknown, i + 1, u, Reading<double>.Unavailable(""), null))], Reading<double>.Unavailable(""))
        };
        var random = new Random(3);
        bool sameCpu = true;
        for (int n = 1; n < 40; n++)
        {
            var cores = Enumerable.Range(0, n).Select(i => new CoreSample(i, random.Next(3), CoreTier.Unknown, i + 1, random.NextDouble(), Reading<double>.Unavailable(""), null)).ToList();
            var cpu = new CpuSample(cores, Reading<double>.Unavailable(""));
            sameCpu &= cpu.Usage == cores.Average(core => core.Usage) && cpu.GroupCount == cores.Max(core => core.Group) + 1;
        }
        check("Idle cost: columns take busiest finite core level and CpuSample matches average usage and group count",
            ReadingLevels.Of(CompactMonitorItems.Columns, Cores(.1, .97, .3)) == ReadingLevels.OfShare(.97)
            && ReadingLevels.Of(CompactMonitorItems.Columns, Cores(double.NaN, .1)) == ReadingLevels.OfShare(.1)
            && ReadingLevels.Of(CompactMonitorItems.Columns, Cores(.2, double.NaN, .9)) == ReadingLevels.OfShare(.9)
            && sameCpu && new CpuSample([], Reading<double>.Unavailable("")) is { Usage: 0, GroupCount: 0 });
    }
}
