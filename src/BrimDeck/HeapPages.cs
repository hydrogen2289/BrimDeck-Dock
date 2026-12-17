using System.Runtime.InteropServices;

namespace BrimDeck;

// Takes the pages of the process heap and of the managed heap out of the working set, the figure Task Manager shows, every
// HeapPagesEvery while every panel is collapsed and the settings are closed (App.Memory.cs). While the row is collapsed the render
// thread, the system's components and the collector allocate and free several MB a second; the heaps spread that over everything
// they have committed, so pages given back (a release) were in the working set again within minutes, and the figure rose to
// 120-180 MB with nothing opened (2026-12-08). VirtualUnlock on pages that are not locked only takes them out of the working set:
// their contents stay, a page used again comes back from memory in microseconds, and no heap is locked. A page used all the time
// is back at once; one used now and then, or holding nothing, stays out. Measured against the build before, alternating, four
// minutes each: 134 and 120 MB on average became 75 and 58 MB, the processor time did not rise. The images and the graphics memory
// are not touched. Before a panel opens (the pointer comes near the row, a panel expands) the pages come back in one batch
// (Prefetch), so what the panel draws with does not fault them back one by one on its first frames.
internal static class HeapPages
{
    // The process heap's segments are the private allocations whose header carries the segment signature (0xFFEEFFEE at 0x10)
    // and names the process heap (0x28); a heap of another kind has none, and nothing of it is taken out. The managed heap is the
    // one private reservation of many GB (the collector's regions).
    internal static long Trim()
    {
        // A save, sync and the regular timer can all finish together. One scan covers them.
        if (Interlocked.Exchange(ref _trimming, 1) != 0) return 0;
        try
        {
            long taken = Visit(trim: true);
            Volatile.Write(ref _out, taken > 0);
            return taken;
        }
        finally { Volatile.Write(ref _trimming, 0); }
    }
    private static int _trimming;

    // Whether pages were taken out since the last Prefetch.
    internal static bool Out => Volatile.Read(ref _out);

    // Once after each Trim.
    internal static void Prefetch()
    {
        if (!Interlocked.Exchange(ref _out, false)) return;
        Visit(trim: false);
    }

    private static bool _out;

    // Address hints only. A component can destroy its heap as soon as GetProcessHeaps returns.
    // Never pass a handle from this snapshot to a heap operation.
    private static HashSet<nint> HeapAddresses()
    {
        var set = new HashSet<nint>();
        nint def = GetProcessHeap();
        if (def != 0) set.Add(def);
        uint count = GetProcessHeaps(0, null);
        if (count > 0 && count <= 256)
        {
            var heaps = new nint[count];
            uint read = GetProcessHeaps(count, heaps);
            for (uint i = 0; i < read && i < heaps.Length; i++)
                if (heaps[i] != 0) set.Add(heaps[i]);
        }
        return set;
    }

    // A null heap asks Windows to optimize all low-fragmentation heaps and decommit unused memory.
    // Let the heap manager do the iteration. Even a second handle check would race HeapDestroy.
    internal static bool OptimizeHeaps()
    {
        var options = new HeapOptimizeResourcesInformation { Version = 1 };
        return HeapSetInformation(0, HeapOptimizeResources, ref options, (nuint)Marshal.SizeOf<HeapOptimizeResourcesInformation>());
    }

    private static long Visit(bool trim)
    {
        var heaps = HeapAddresses();
        var ranges = trim ? null : new List<MemoryRange>();
        long taken = 0;
        nint address = 0;
        var info = default(MemoryInfo);
        nint size = Marshal.SizeOf<MemoryInfo>();
        // VirtualQuery walks an allocation's consecutive regions in address order. Keep
        // just its readable prefix until its reservation identifies it as the managed heap.
        // This avoids a dictionary for every private allocation and a second process-wide scan.
        var pending = new List<MemoryRange>();
        void Take(MemoryRange range)
        {
            if (ranges is null) VirtualUnlock(range.Address, range.Size);
            else ranges.Add(range);
            taken += range.Size;
        }
        nint segment = 0;
        bool ours = false;
        while (VirtualQuery(address, out info, size) != 0)
        {
            nint next = info.BaseAddress + info.RegionSize;
            if (next <= address) break;
            if (info.Type == MemPrivate && info.State != MemFree)
            {
                if (info.AllocationBase != segment)
                {
                    pending.Clear();
                    segment = info.AllocationBase;
                    ours = heaps.Contains(segment)
                        || info.State == MemCommit && info.BaseAddress == segment && Readable(info.Protect) && info.RegionSize >= HeaderSize
                        && IsHeapSegment(segment, heaps);
                }
                if (!ours && next - segment >= ManagedReservation)
                {
                    ours = true;
                    foreach (var range in pending) Take(range);
                    pending.Clear();
                }
                if (info.State == MemCommit && Readable(info.Protect))
                {
                    var range = new MemoryRange { Address = info.BaseAddress, Size = info.RegionSize };
                    if (ours) Take(range);
                    else pending.Add(range);
                }
            }
            address = next;
        }
        if (ranges is { Count: > 0 }) PrefetchVirtualMemory(GetCurrentProcess(), (nuint)ranges.Count, [.. ranges], 0);
        return taken;
    }

    // A region can disappear between VirtualQuery and reading the header. Ask Windows to copy it
    // in one operation so an unreadable or partial header is skipped, even during a concurrent trim.
    private const int HeaderSize = 0x30;
    [StructLayout(LayoutKind.Explicit, Size = HeaderSize)]
    private struct SegmentHeader
    {
        [FieldOffset(0x10)] public uint Signature;
        [FieldOffset(0x28)] public nint Heap;
    }

    internal static bool IsHeapSegment(nint address, HashSet<nint> heaps) =>
        ReadProcessMemory(GetCurrentProcess(), address, out var header, HeaderSize, out var read)
        && read == HeaderSize && header.Signature == 0xFFEEFFEE && heaps.Contains(header.Heap);

    private static bool Readable(uint protect) => (protect & 0x100) == 0 && (protect & 0x66) != 0;

    private const uint MemCommit = 0x1000, MemFree = 0x10000, MemPrivate = 0x20000;
    private const long ManagedReservation = 16L << 30;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint BaseAddress, AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public nint RegionSize;
        public uint State, Protect, Type;
    }

    [DllImport("kernel32.dll")] private static extern nint VirtualQuery(nint address, out MemoryInfo info, nint length);
    [DllImport("kernel32.dll")] private static extern bool VirtualUnlock(nint address, nint size);
    [DllImport("kernel32.dll")] private static extern nint GetProcessHeap();
    [DllImport("kernel32.dll")] private static extern uint GetProcessHeaps(uint count, [Out] nint[]? heaps);
    private const int HeapOptimizeResources = 3;
    [StructLayout(LayoutKind.Sequential)] private struct HeapOptimizeResourcesInformation { public uint Version, Flags; }
    [DllImport("kernel32.dll")] private static extern bool HeapSetInformation(nint heap, int informationClass, ref HeapOptimizeResourcesInformation information, nuint size);
    [DllImport("kernel32.dll")] private static extern bool ReadProcessMemory(nint process, nint address, out SegmentHeader header, nuint size, out nuint read);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [StructLayout(LayoutKind.Sequential)] private struct MemoryRange { public nint Address, Size; }
    [DllImport("kernel32.dll")] private static extern bool PrefetchVirtualMemory(nint process, nuint count, MemoryRange[] ranges, uint flags);
}
