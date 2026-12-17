using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Native;

namespace BrimDeck;

// "Agent" (AgentsSettingsPage): finds the coding agents installed on this PC and turns each on or off, which adds BrimDeck's
// hooks to its settings or takes them out again. The tools' table says where each tool's approvals and questions are answered,
// and what is still to do once one is on (SettingsAgents.Tools.cs); the styles of the tools' notices and the way to connect a
// tool that is not listed follow (AgentStylesSection, OtherToolsSection).
public sealed partial class SettingsWindow
{
    internal const int AgentsSettingsPage = 21;
    // Why the last turning on (On) or off of a tool failed, by the tool's id, until the tool is turned on or off again or the tools
    // are looked for again.
    private readonly Dictionary<string, (bool On, string Reason)> _agentProblems = new(StringComparer.Ordinal);
    // Set once the user looked for the tools while this window is open: the page then says what was found.
    private bool _agentsLooked;
    // Set while a background lookup runs (so WSL distros never block the UI thread); the one distribution looked in alone, if so.
    private bool _agentsLooking;
    private string? _agentsLookingDistro;
    // Process-level cache of last-known WSL hook states and brim-runtime presence (keyed by WslAgentEntry.Key),
    // so reopening Settings shows the last result without waking stopped WSL distributions.
    private static readonly Dictionary<string, HookState> s_agentWslStates = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, bool> s_agentWslHasBrim = new(StringComparer.Ordinal);
    // Per-window keys already probed (or confirmed stopped) so rebuilding the page never loops on stopped distros.
    private readonly HashSet<string> _agentWslChecked = new(StringComparer.Ordinal);
    private readonly HashSet<string> _agentWslStopped = new(StringComparer.Ordinal);
    // Per-target mutation versions and in-flight keys so stale background reads never overwrite user toggles and WSL I/O stays off the UI thread.
    private readonly Dictionary<string, int> _agentWslVersions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _agentWslBusy = new(StringComparer.Ordinal);
    private bool _agentWslStatesLoading;

    // A Windows or WSL tool row in the "Agent" table.
    private sealed record AgentTarget(AgentHarness Harness, WslAgentEntry? Wsl)
    {
        public string Key => Wsl is null ? Harness.Id : Wsl.Key;
        public string SeenKey => Wsl is null ? Harness.Id : WslAgentHarnesses.SeenKey(Wsl.Distro, Harness.Id);
        public bool IsWsl => Wsl is not null;
        public bool NeedsWslNotices(DeckSettings settings)
            => Wsl is not null && !settings.NoticeWslDistros.Contains(Wsl.Distro, StringComparer.OrdinalIgnoreCase);
    }

    // brim.exe beside BrimDeck (or the development router BRIMDECK_HOOK_BRIM names), as the hooks run it; the hooks need it, so
    // without it nothing can be turned on.
    private static string BrimFile => BrimCommand.HookFile;

    // Whether each tool's hooks are in place, whether brim.exe is there, and the change of a tool's hooks (on: install; null when
    // done, else why not). The rendering of this page for checking puts its own in their place, so that no file is read or written.
    internal Func<AgentHarness, HookState> AgentHookState = harness => AgentHookFiles.State(harness, AgentPaths.Current(), BrimFile);
    internal Func<bool> AgentBrimPresent = () => File.Exists(BrimFile);
    internal Func<AgentHarness, bool, string?> AgentHookChange = (harness, on)
        => on ? AgentHookFiles.Install(harness, AgentPaths.Current(), BrimFile) : AgentHookFiles.Uninstall(harness, AgentPaths.Current());
    internal Func<IReadOnlyList<string>> AgentWslDistros = WslLocations.Distributions;
    internal Func<Task<HashSet<string>>> AgentWslRunningDistros = () => WslNoticeBridge.RunningDistributionsAsync(CancellationToken.None, anyWsl1: true);
    internal Func<IReadOnlyList<string>, List<WslAgentEntry>> AgentWslDiscover = distros => WslAgentHarnesses.Discover(distros);
    internal Func<WslAgentEntry, AgentHarness, HookState> AgentWslHookState = (entry, harness) => WslAgentHarnesses.State(entry, harness);
    internal Func<WslAgentEntry, bool> AgentWslBrimPresent = entry => entry.HasBrimRuntime();
    internal Func<WslAgentEntry, AgentHarness, bool, string?> AgentWslHookChange = (entry, harness, on)
        => on ? WslAgentHarnesses.Install(entry, harness) : WslAgentHarnesses.Uninstall(entry, harness);

    private void AgentsSettings()
    {
        var intro = TextLine(Loc.T("开启后，岛上显示工具的会话状态，并在每轮对话完成时发出通知。审批与提问能否在岛上处理，见下表。",
            "Once a tool is turned on, the island shows its sessions’ state and tells you when a turn finishes. The table shows whether each tool’s approvals and questions can be answered on the island."), 12.5, TextSecondary);
        intro.TextWrapping = TextWrapping.Wrap; intro.Margin = new Thickness(0, 0, 0, 24);
        intro.Inlines.Add(new Run(" "));
        intro.Inlines.Add(InlineLink(Loc.T("使用说明 ↗", "How it works ↗"), Updates.GitHubUpdates.RepositoryUrl + Loc.T("/blob/main/docs/zh-CN/agents.md", "/blob/main/docs/en-US/agents.md")));
        _content.Children.Add(intro);

        bool brim = AgentBrimPresent();
        var winTargets = S.AgentHarnessesFound.Select(AgentHarnesses.Find).OfType<AgentHarness>().Select(h => new AgentTarget(h, null)).ToList();
        var wslTargets = S.AgentWslFound
            .Select(e => (Entry: e, Harness: AgentHarnesses.Find(e.HarnessId)))
            .Where(x => x.Harness is not null)
            .Select(x => new AgentTarget(x.Harness!, x.Entry))
            .ToList();
        List<AgentTarget> targets = [.. winTargets, .. wslTargets];

        var states = new Dictionary<string, HookState>(StringComparer.Ordinal);
        foreach (var t in winTargets) states[t.Key] = AgentHookState(t.Harness);
        var toProbe = new List<AgentTarget>();
        foreach (var t in wslTargets)
        {
            states[t.Key] = s_agentWslStates.TryGetValue(t.Key, out var cached) ? cached : HookState.Missing;
            if (!_agentWslChecked.Contains(t.Key) && !_agentWslBusy.Contains(t.Key)) toProbe.Add(t);
        }
        if (toProbe.Count > 0 && !_agentWslStatesLoading) LoadWslAgentStates(toProbe);

        // "重新查找" once there is a list to look again for; until then the empty table holds the button that looks.
        Button? again = null;
        if (targets.Count > 0 || _agentsLooked)
        {
            again = ActionButton(_agentsLooking ? Loc.T("正在查找…", "Looking…") : Loc.T("重新查找", "Look again"), () => FindAgents());
            again.Style = (Style)FindResource("SettingsOutlineButton");
            again.IsEnabled = !_agentsLooking;
        }
        SectionTitle(Loc.T("本机的工具", "Tools on this PC"), again, () => Loc.T(
            $"支持：{SupportedAgents()}。\n不支持：{UnsupportedAgents()}。\n开启时在工具的设置文件中加入 Hooks，关闭时删除。",
            $"Supported: {SupportedAgents()}.\nNot supported: {UnsupportedAgents()}.\nOn adds hooks to the tool’s settings file; off removes them."));
        WatchAgents(targets);
        AgentToolsGroup(targets, states, brim);

        AgentStylesSection([.. targets.Where(t => IsOn(states[t.Key])).Select(t => t.Harness).DistinctBy(h => h.Id)]);
        OtherToolsSection();
    }

    // Probes only currently running WSL distributions on page open so stopped distributions are never woken by
    // \\wsl.localhost access; stopped distributions keep their last cached state until the user clicks Look again or toggles them.
    private void LoadWslAgentStates(List<AgentTarget> targets)
    {
        _agentWslStatesLoading = true;
        var getRunning = AgentWslRunningDistros;
        var checkState = AgentWslHookState;
        var checkBrim = AgentWslBrimPresent;
        var versions = targets.ToDictionary(t => t.Key, t => _agentWslVersions.GetValueOrDefault(t.Key), StringComparer.Ordinal);
        Task.Run(async () =>
        {
            var running = await getRunning();
            var runningKeys = WslAgentHarnesses.RunningEntries(targets.Select(t => t.Wsl!), running)
                .Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            var results = new List<(string Key, bool Running, HookState State, bool HasBrim)>(targets.Count);
            foreach (var t in targets)
            {
                if (!runningKeys.Contains(t.Key))
                {
                    results.Add((t.Key, false, default, default));
                    continue;
                }
                results.Add((t.Key, true, checkState(t.Wsl!, t.Harness), checkBrim(t.Wsl!)));
            }
            return results;
        })
            .ContinueWith(task => Dispatcher.BeginInvoke(() =>
            {
                _agentWslStatesLoading = false;
                if (!task.IsCompletedSuccessfully) return;
                bool changed = false;
                foreach (var (key, isRunning, state, hasBrim) in task.Result)
                {
                    _agentWslChecked.Add(key);
                    if (_agentWslBusy.Contains(key) || _agentWslVersions.GetValueOrDefault(key) != versions[key]) continue;
                    if (!isRunning)
                    {
                        if (_agentWslStopped.Add(key) && !s_agentWslStates.ContainsKey(key)) changed = true;
                        continue;
                    }
                    if (_agentWslStopped.Remove(key)) changed = true;
                    if (!s_agentWslStates.TryGetValue(key, out var prev) || prev != state) { s_agentWslStates[key] = state; changed = true; }
                    if (!s_agentWslHasBrim.TryGetValue(key, out var prevBrim) || prevBrim != hasBrim) { s_agentWslHasBrim[key] = hasBrim; changed = true; }
                }
                if (changed && _page == AgentsSettingsPage && _shownPopups.Count == 0) ShowPage(AgentsSettingsPage);
            }), TaskScheduler.Default);
    }

    // Each name kept on one line where the list wraps ("TRAE CN" broke after "TRAE").
    private static string SupportedAgents() => AgentNames(AgentHarnesses.All.Select(h => h.Name));

    // The tools found but not supported: they are not listed, and are named here. Why each is not is in docs/agents.md.
    private static string UnsupportedAgents() => AgentNames(Loc.IsEnglish
        ? ["QwenWork CN", "QwenWork"]
        : ["千问办公", "QwenWork"]);

    private static string AgentNames(IEnumerable<string> names) => string.Join(Loc.T("、", ", "), names.Select(name => name.Replace(' ', ' ')));

    // Looks for the tools by their settings folders and program locations, and lists those found: in Windows and in each WSL
    // distribution whose notices are on (reading one starts it, and only those can pass a session on), or in the one distribution
    // only, whose list alone is then replaced.
    private void FindAgents(string? only = null)
    {
        if (_agentsLooking) return;
        _agentsLooking = true;
        _agentsLookingDistro = only;
        IReadOnlyList<string> enabledDistros = only is null ? [.. S.NoticeWslDistros] : [only];
        var listDistros = AgentWslDistros;
        var discoverWsl = AgentWslDiscover;
        var checkWslState = AgentWslHookState;
        var checkWslBrim = AgentWslBrimPresent;
        var startVersions = new Dictionary<string, int>(_agentWslVersions, StringComparer.Ordinal);
        if (_page == AgentsSettingsPage && _shownPopups.Count == 0) ShowPage(AgentsSettingsPage);

        Task.Run(() =>
        {
            var paths = AgentPaths.Current();
            var running = new DesktopDataDirectories();
            var winFound = only is not null ? null
                : AgentHarnesses.All.Where(h => AgentHarnesses.Detected(h, paths, p => File.Exists(p) || Directory.Exists(p), running.Find)).Select(h => h.Id).ToList();
            var targetDistros = WslAgentHarnesses.TargetDistributions(listDistros(), enabledDistros);
            var wslFound = targetDistros.Count > 0 ? discoverWsl(targetDistros) : [];
            var wslStates = new Dictionary<string, HookState>(StringComparer.Ordinal);
            var wslBrims = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var entry in wslFound)
                if (AgentHarnesses.Find(entry.HarnessId) is { } h)
                {
                    wslStates[entry.Key] = checkWslState(entry, h);
                    wslBrims[entry.Key] = checkWslBrim(entry);
                }
            return (winFound, wslFound, wslStates, wslBrims);
        }).ContinueWith(task => Dispatcher.BeginInvoke(() =>
        {
            _agentsLooking = false;
            _agentsLookingDistro = null;
            if (!task.IsCompletedSuccessfully)
            {
                if (_page == AgentsSettingsPage && _shownPopups.Count == 0) ShowPage(AgentsSettingsPage);
                return;
            }
            var (winFound, wslFound, wslStates, wslBrims) = task.Result;
            _agentsLooked = true;
            // Looking in one distribution keeps what the others had.
            bool Kept(string distro) => only is not null && !string.Equals(distro, only, StringComparison.OrdinalIgnoreCase);
            wslFound = [.. S.AgentWslFound.Where(e => Kept(e.Distro)), .. wslFound];
            var keptKeys = wslFound.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var oldKey in s_agentWslStates.Keys.Where(k => !keptKeys.Contains(k)).ToList())
            { s_agentWslStates.Remove(oldKey); s_agentWslHasBrim.Remove(oldKey); }
            bool Redone(string key) => S.AgentWslFound.FirstOrDefault(e => e.Key == key) is not { } entry || !Kept(entry.Distro);
            _agentWslChecked.RemoveWhere(Redone);
            _agentWslStopped.RemoveWhere(Redone);
            foreach (var (key, state) in wslStates)
            {
                _agentWslChecked.Add(key);
                if (_agentWslBusy.Contains(key) || _agentWslVersions.GetValueOrDefault(key) != startVersions.GetValueOrDefault(key)) continue;
                s_agentWslStates[key] = state;
                s_agentWslHasBrim[key] = wslBrims.GetValueOrDefault(key);
                _agentProblems.Remove(key);
            }
            winFound ??= [.. S.AgentHarnessesFound];
            foreach (var winId in winFound) _agentProblems.Remove(winId);
            _agentFlyout = null;
            Change(s => { s.AgentHarnessesFound = winFound; s.AgentWslFound = wslFound; });
            if (_page == AgentsSettingsPage && _shownPopups.Count == 0) ShowPage(AgentsSettingsPage);
        }), TaskScheduler.Default);
    }

    // Turns each tool on (installs or updates its hooks) or off, then builds the page again with what each now has. A tool turned
    // on, updated or off has a session to report again before it counts as connected. one: the tool's own switch, whose steps
    // (what is left to do in the tool) open once it is on. WSL targets run off the UI thread so \\wsl.localhost I/O never stalls settings.
    private void TurnAgents(IEnumerable<AgentTarget> targets, bool on, bool one = false)
    {
        var list = targets.ToList();
        var winTargets = list.Where(t => !t.IsWsl).ToList();
        var wslTargets = list.Where(t => t.IsWsl && !_agentWslBusy.Contains(t.Key)).ToList();
        var changed = new List<string>();
        _agentFlyout = null;
        foreach (var target in winTargets)
        {
            _agentProblems.Remove(target.Key);
            string? failed = AgentHookChange(target.Harness, on);
            if (failed is not null) { _agentProblems[target.Key] = (on, failed); continue; }
            changed.Add(target.SeenKey);
            if (one && on && target.Harness.Steps.Count > 0) _agentFlyout = target.Key;
        }
        if (changed.Count > 0 && S.AgentHarnessesSeen.Intersect(changed).Any()) Change(s => s.AgentHarnessesSeen.RemoveAll(changed.Contains));
        if (wslTargets.Count == 0) { ShowPage(AgentsSettingsPage); return; }

        foreach (var target in wslTargets)
        {
            _agentWslBusy.Add(target.Key);
            _agentProblems.Remove(target.Key);
            _agentWslVersions[target.Key] = _agentWslVersions.GetValueOrDefault(target.Key) + 1;
        }
        ShowPage(AgentsSettingsPage);

        var changeWsl = AgentWslHookChange;
        var checkWslState = AgentWslHookState;
        var checkWslBrim = AgentWslBrimPresent;
        Task.Run(() =>
        {
            var results = new List<(AgentTarget Target, string? Failed, HookState State, bool HasBrim)>(wslTargets.Count);
            foreach (var target in wslTargets)
            {
                string? failed = changeWsl(target.Wsl!, target.Harness, on);
                HookState state = failed is null ? checkWslState(target.Wsl!, target.Harness) : HookState.Missing;
                bool hasBrim = failed is null && checkWslBrim(target.Wsl!);
                results.Add((target, failed, state, hasBrim));
            }
            return results;
        }).ContinueWith(task => Dispatcher.BeginInvoke(() =>
        {
            var wslChanged = new List<string>();
            foreach (var target in wslTargets)
            {
                _agentWslBusy.Remove(target.Key);
                _agentWslVersions[target.Key] = _agentWslVersions.GetValueOrDefault(target.Key) + 1;
            }
            if (!task.IsCompletedSuccessfully)
            {
                string reason = task.Exception?.GetBaseException().Message ?? Loc.T("无法访问 WSL 文件系统。", "Could not access the WSL filesystem.");
                foreach (var target in wslTargets) _agentProblems[target.Key] = (on, reason);
            }
            else
            {
                foreach (var (target, failed, state, hasBrim) in task.Result)
                {
                    if (failed is not null) { _agentProblems[target.Key] = (on, failed); continue; }
                    s_agentWslStates[target.Key] = state;
                    s_agentWslHasBrim[target.Key] = hasBrim;
                    _agentWslChecked.Add(target.Key);
                    _agentWslStopped.Remove(target.Key);
                    wslChanged.Add(target.SeenKey);
                    if (one && on && (!hasBrim && !target.NeedsWslNotices(S) || target.Harness.Steps.Count > 0)) _agentFlyout = target.Key;
                }
            }
            if (wslChanged.Count > 0 && S.AgentHarnessesSeen.Intersect(wslChanged).Any()) Change(s => s.AgentHarnessesSeen.RemoveAll(wslChanged.Contains));
            if (_page == AgentsSettingsPage && _shownPopups.Count == 0) ShowPage(AgentsSettingsPage);
        }), TaskScheduler.Default);
    }

    private void EnableWslDistro(string distro)
    {
        _agentFlyout = null;
        foreach (var entry in S.AgentWslFound.Where(e => string.Equals(e.Distro, distro, StringComparison.OrdinalIgnoreCase)))
        {
            s_agentWslHasBrim.Remove(entry.Key);
            _agentWslChecked.Remove(entry.Key);
        }
        Change(s =>
        {
            if (!s.NoticeWslDistros.Contains(distro, StringComparer.OrdinalIgnoreCase))
                s.NoticeWslDistros.Add(distro);
        });
        ShowPage(AgentsSettingsPage);
    }

    // The first report from a listed tool changes its status to "Connected". A list the user is choosing from
    // keeps its place until it closes, then the page can show the new status.
    private void WatchAgents(IReadOnlyList<AgentTarget> targets)
    {
        if (targets.Count == 0) return;
        string Seen() => string.Join(",", targets.Where(t => S.AgentHarnessesSeen.Contains(t.SeenKey)).Select(t => t.Key));
        string built = Seen();
        var watcher = new Border();
        var retry = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        void Check()
        {
            retry.Stop();
            if (!watcher.IsLoaded || _page != AgentsSettingsPage || Seen() == built) return;
            if (_shownPopups.Count > 0) retry.Start();
            else ShowPage(AgentsSettingsPage);
        }
        void Reported() => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, Check);
        retry.Tick += (_, _) => Check();
        watcher.Loaded += (_, _) => { _app.AgentSeen += Reported; Check(); };
        watcher.Unloaded += (_, _) => { _app.AgentSeen -= Reported; retry.Stop(); };
        Target.Children.Add(watcher);
    }
}
