#if MEM_BENCH
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.IO;
using System.Runtime.InteropServices;

namespace BrimDeck;

// Measurement only: tallies the runtime's allocation ticks (one per ~100 KB allocated) by type and thread for a while, then writes
// them to BRIMDECK_ALLOC_TRACE_OUT. Started with BRIMDECK_ALLOC_TRACE=<seconds to wait>,<seconds to record>.
internal sealed class AllocTrace : EventListener
{
    private static AllocTrace? _current;
    private readonly ConcurrentDictionary<(string Type, bool Large, bool Ui), (long Bytes, int Ticks)> _tally = new();
    private static uint _uiThread;
    private volatile bool _recording;

    internal static void Start()
    {
        var spec = Environment.GetEnvironmentVariable("BRIMDECK_ALLOC_TRACE");
        var output = Environment.GetEnvironmentVariable("BRIMDECK_ALLOC_TRACE_OUT");
        if (string.IsNullOrWhiteSpace(spec) || string.IsNullOrWhiteSpace(output)) return;
        var parts = spec.Split(',');
        int wait = int.Parse(parts[0]), record = int.Parse(parts[1]);
        _uiThread = GetCurrentThreadId();
        var trace = _current = new AllocTrace();
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(wait));
            long before = GC.GetTotalAllocatedBytes();
            trace._recording = true;
            await Task.Delay(TimeSpan.FromSeconds(record));
            trace._recording = false;
            long total = GC.GetTotalAllocatedBytes() - before;
            var lines = new List<string> { $"recorded {record} s, allocated {total / 1024.0 / 1024.0:N1} MB ({total / 1024.0 / record:N0} KB/s)" };
            lines.AddRange(trace._tally.OrderByDescending(e => e.Value.Bytes).Take(60)
                .Select(e => $"{e.Value.Bytes / 1024.0:N0} KB\t{e.Value.Ticks}\t{(e.Key.Ui ? "UI" : "bg")}\t{(e.Key.Large ? "LOH" : "soh")}\t{e.Key.Type}"));
            File.WriteAllLines(output, lines);
        });
    }

    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "Microsoft-Windows-DotNETRuntime") EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (!_recording || e.EventName is not { } name || !name.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload is null) return;
        int typeAt = e.PayloadNames!.IndexOf("TypeName"), kindAt = e.PayloadNames.IndexOf("AllocationKind"), amountAt = e.PayloadNames.IndexOf("AllocationAmount64");
        if (amountAt < 0) amountAt = e.PayloadNames.IndexOf("AllocationAmount");
        string type = typeAt >= 0 ? e.Payload[typeAt]?.ToString() ?? "?" : "?";
        bool large = kindAt >= 0 && Convert.ToInt32(e.Payload[kindAt]) == 1;
        long amount = amountAt >= 0 ? Convert.ToInt64(e.Payload[amountAt]) : 100_000;
        var key = (type, large, (uint)e.OSThreadId == _uiThread);
        _tally.AddOrUpdate(key, (amount, 1), (_, v) => (v.Bytes + amount, v.Ticks + 1));
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
#endif
