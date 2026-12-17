namespace BrimDeck.Core;

// Whether WPF draws on the graphics card or in software, from the adapters that render BrimDeck's windows (RenderAdapters in the
// app finds them). An adapter that shares memory with the processor, as an integrated GPU does, puts every texture and render
// target WPF makes, and what its driver keeps for them, into BrimDeck's own memory: on an Intel Arc integrated GPU (Core Ultra 9
// 185H, 2026-12-09) Task Manager showed a median of 213 MB while music played and 127 MB without, still rising after seven
// minutes, against 55 MB and 58 MB drawn in software, at no more processor time. A discrete GPU keeps them in its own memory
// (83 MB and 65 MB on that laptop's NVIDIA GPU), so drawing stays on it.
public enum RenderAdapters
{
    // Every adapter has memory of its own.
    Discrete = 0,
    // Every adapter shares memory with the processor.
    SharedMemory = 1,
    // Some of each: displays on different GPUs. The windows on a discrete GPU keep its drawing.
    Mixed = 2,
    // Not found out (no adapter answered, or the probe failed): drawing stays as it was before the check.
    Unknown = 3,
}

public static class RenderPath
{
    // sharesMemory: for each adapter, whether it shares memory with the processor, or null when it could not be asked.
    public static RenderAdapters Classify(IEnumerable<bool?> sharesMemory)
    {
        bool shared = false, own = false;
        foreach (var adapter in sharesMemory)
        {
            if (adapter is null) return RenderAdapters.Unknown;
            if (adapter.Value) shared = true; else own = true;
        }
        return (shared, own) switch
        {
            (true, false) => RenderAdapters.SharedMemory,
            (false, true) => RenderAdapters.Discrete,
            (true, true) => RenderAdapters.Mixed,
            _ => RenderAdapters.Unknown,
        };
    }

    // Drawing in software: every adapter shares memory with the processor.
    public static bool Software(RenderAdapters adapters) => adapters == RenderAdapters.SharedMemory;
}
