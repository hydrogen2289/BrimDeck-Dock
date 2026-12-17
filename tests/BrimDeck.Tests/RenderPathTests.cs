using BrimDeck.Core;

// Drawing in software on GPUs that share memory with the processor (RenderPath).
internal static class RenderPathTests
{
    public static void Run(Action<string, bool> check)
    {
        check("Render path: integrated GPUs only draw in software",
            RenderPath.Classify([true]) == RenderAdapters.SharedMemory && RenderPath.Classify([true, true]) == RenderAdapters.SharedMemory
            && RenderPath.Software(RenderAdapters.SharedMemory));
        check("Render path: a discrete GPU keeps drawing on the GPU",
            RenderPath.Classify([false]) == RenderAdapters.Discrete && !RenderPath.Software(RenderAdapters.Discrete));
        check("Render path: displays on an integrated and a discrete GPU keep drawing on the GPU",
            RenderPath.Classify([true, false]) == RenderAdapters.Mixed && !RenderPath.Software(RenderAdapters.Mixed));
        check("Render path: an adapter that could not be asked, or none, changes nothing",
            RenderPath.Classify([true, null]) == RenderAdapters.Unknown && RenderPath.Classify([]) == RenderAdapters.Unknown
            && !RenderPath.Software(RenderAdapters.Unknown));
    }
}
