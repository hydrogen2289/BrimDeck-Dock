using System.Runtime.InteropServices;
using BrimDeck;

internal static class HeapPageChecks
{
    public static void Run(Action<string, bool> check)
    {
        // The segment may no longer be readable by the time the working set scan reaches it.
        var header = Marshal.AllocHGlobal(0x30);
        try
        {
            Marshal.WriteInt32(header, 0x10, unchecked((int)0xFFEEFFEE));
            Marshal.WriteIntPtr(header, 0x28, 123);
            check("only segments whose owner was in the heap snapshot match",
                HeapPages.IsHeapSegment(header, [123]) && !HeapPages.IsHeapSegment(header, [456]));
            Marshal.WriteInt32(header, 0x10, 0);
            check("a different segment signature does not match", !HeapPages.IsHeapSegment(header, [123]));
        }
        finally { Marshal.FreeHGlobal(header); }
        check("an inaccessible segment is skipped", !HeapPages.IsHeapSegment(0, [123]));

        // Exercise cleanup while another component creates and releases its own private heaps.
        using var stop = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();
        var churn = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var heap = HeapCreate(0, 65536, 0);
                if (heap == 0 || !HeapDestroy(heap)) throw new InvalidOperationException("Private heap lifecycle failed.");
                started.Set();
            }
        });
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Heap worker did not start.");
            bool optimized = true;
            for (int i = 0; i < 100; i++) optimized &= HeapPages.OptimizeHeaps();
            check("Windows optimizes heaps while private heaps come and go", optimized);
            long bytes = HeapPages.Trim();
            check("trim finds pages for prefetch", bytes > 0 && HeapPages.Out);
            HeapPages.Prefetch();
            check("prefetch completes during private heap turnover", !HeapPages.Out);
        }
        finally { stop.Cancel(); churn.GetAwaiter().GetResult(); }
    }

    [DllImport("kernel32.dll")] private static extern nint HeapCreate(uint options, nuint initialSize, nuint maximumSize);
    [DllImport("kernel32.dll")] private static extern bool HeapDestroy(nint heap);
}
