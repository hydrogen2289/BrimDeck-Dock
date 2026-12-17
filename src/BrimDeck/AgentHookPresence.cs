using System.Windows.Threading;
using BrimDeck.Core.Agents;
using BrimDeck.Native;

namespace BrimDeck;

// Whether BrimDeck's hooks are in any coding tool's settings, which keeps "Agent" in the notices page's source filter before the
// first agent notice arrives (NoticeFamilies.Shown). Only the tools the settings found (DeckSettings.AgentHarnessesFound) can
// have them: those are the only ones the settings page installs to. Their settings files are read off the UI thread, each time
// the notices page comes into view, and the panels are told when the answer changes.
internal static class AgentHookPresence
{
    private static bool s_present, s_checking;

    public static bool Present => s_present;
    public static event Action? Changed;

    public static void Refresh(IReadOnlyList<string> found, Dispatcher dispatcher)
    {
        if (s_checking) return;
        var harnesses = found.Select(AgentHarnesses.Find).OfType<AgentHarness>().ToList();
        if (harnesses.Count == 0) { Set(false); return; }
        s_checking = true;
        string brim = BrimCommand.HookFile;
        Task.Run(() =>
        {
            var paths = AgentPaths.Current();
            return harnesses.Any(harness => AgentHookFiles.State(harness, paths, brim) is HookState.Installed or HookState.Outdated);
        }).ContinueWith(task => dispatcher.BeginInvoke(() =>
        {
            s_checking = false;
            if (task.IsCompletedSuccessfully) Set(task.Result);
        }), TaskScheduler.Default);
    }

    private static void Set(bool present)
    {
        if (s_present == present) return;
        s_present = present;
        Changed?.Invoke();
    }
}
