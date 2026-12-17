using System.Text.Json.Serialization;

namespace BrimDeck.Core.Agents;

// A coding agent discovered in a WSL distribution's home directory.
public sealed record WslAgentEntry(string HarnessId, string Distro, string Home)
{
    [JsonIgnore] public string Key => $"wsl:{Distro}:{Home}:{HarnessId}";
    [JsonIgnore] public string BrimPath => Home.TrimEnd('/') + "/.local/bin/brim";
    [JsonIgnore] public string AgentPath => Home.TrimEnd('/') + "/.local/share/brimdeck/brimdeck-agent";

    public string UncHome(string? wslRoot = null)
    {
        string root = wslRoot ?? (@"\\wsl.localhost\" + Distro);
        string relative = Home.Trim('/').Replace('/', Path.DirectorySeparatorChar);
        return relative.Length == 0 ? root : Path.Combine(root, relative);
    }

    public AgentPaths Paths(string? wslRoot = null) => new(UncHome(wslRoot), "", "", _ => null);

    // Both ~/.local/bin/brim and ~/.local/share/brimdeck/brimdeck-agent must exist in this user's own home,
    // because the brim wrapper executes "$HOME/.local/share/brimdeck/brimdeck-agent".
    public bool HasBrimRuntime(string? wslRoot = null, Func<string, bool>? fileExists = null)
    {
        fileExists ??= File.Exists;
        string home = UncHome(wslRoot);
        return fileExists(Path.Combine(home, ".local", "bin", "brim"))
            && fileExists(Path.Combine(home, ".local", "share", "brimdeck", "brimdeck-agent"));
    }
}

public enum WslInstalledState { Ready, MissingRuntime, Connected }

// Discovers and manages BrimDeck hooks for AI coding tools installed inside WSL distributions.
// Never probes Windows-only paths (%LOCALAPPDATA%, ProgramFiles, Windows PATH) when scanning a WSL home.
public static class WslAgentHarnesses
{
    public static string SeenKey(string distro, string harnessId) => $"wsl:{distro}:{harnessId}";

    // Status of an installed WSL hook row whose distribution's notices are on: missing per-user runtime > seen session > ready.
    // MissingRuntime precedes Connected so another user's session in the same distro cannot mask a user lacking brim/brimdeck-agent.
    public static WslInstalledState InstalledStatus(bool? hasBrimRuntime, bool seen)
    {
        if (hasBrimRuntime == false) return WslInstalledState.MissingRuntime;
        return seen ? WslInstalledState.Connected : WslInstalledState.Ready;
    }

    public static bool TryParseSeenKey(string key, out string distro, out string harnessId)
    {
        distro = ""; harnessId = "";
        if (!key.StartsWith("wsl:", StringComparison.Ordinal)) return false;
        int split = key.LastIndexOf(':');
        if (split <= 4 || split >= key.Length - 1) return false;
        string d = key[4..split].Trim(), h = key[(split + 1)..].Trim();
        if (d.Length == 0 || h.Length == 0) return false;
        distro = d; harnessId = h;
        return true;
    }

    // The distributions to look in: those installed whose notices are on. Reading a stopped one starts it, and without its notices
    // no session would reach BrimDeck.
    public static IReadOnlyList<string> TargetDistributions(IEnumerable<string> installed, IEnumerable<string> enabled)
    {
        var distinct = installed.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase);
        var allowed = enabled.Where(d => !string.IsNullOrWhiteSpace(d)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. distinct.Where(allowed.Contains)];
    }

    // Filters discovered WSL entries to distributions that are currently running so opening the Agent settings page
    // never probes \\wsl.localhost on stopped distributions (which would start them).
    public static List<WslAgentEntry> RunningEntries(IEnumerable<WslAgentEntry> entries, IReadOnlySet<string> runningDistributions)
        => entries.Where(e => runningDistributions.Contains(e.Distro)).ToList();

    // Enumerates /root and /home/* under a distribution's root path.
    public static IReadOnlyList<(string LinuxHome, string UncHome)> Homes(string distributionRoot)
    {
        var homes = new List<(string, string)>();
        try
        {
            string rootHome = Path.Combine(distributionRoot, "root");
            if (Directory.Exists(rootHome)) homes.Add(("/root", rootHome));
            string users = Path.Combine(distributionRoot, "home");
            if (Directory.Exists(users))
            {
                foreach (var dir in Directory.EnumerateDirectories(users).OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
                {
                    string name = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(name)) homes.Add(("/home/" + name, dir));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return homes;
    }

    // POSIX evidence paths under a WSL home directory for each supported harness.
    public static IEnumerable<string> Evidence(AgentHarness harness, string uncHome) => harness.Id switch
    {
        "claude" => [P(uncHome, ".claude", "settings.json"), P(uncHome, ".claude", "projects"), P(uncHome, ".local", "bin", "claude")],
        "codex" => [P(uncHome, ".codex", "config.toml"), P(uncHome, ".codex", "sessions"), P(uncHome, ".codex", "hooks.json"), P(uncHome, ".local", "bin", "codex")],
        "antigravity" => [P(uncHome, ".local", "bin", "agy"), P(uncHome, ".gemini", "antigravity"), P(uncHome, ".gemini", "antigravity-cli"), P(uncHome, ".gemini", "antigravity-ide"), P(uncHome, ".gemini", "config", "hooks.json")],
        "cursor" => [P(uncHome, ".cursor", "cli-config.json"), P(uncHome, ".cursor", "hooks.json"), P(uncHome, ".local", "bin", "cursor-agent")],
        "codeagent" => [P(uncHome, ".cac", "settings.json"), P(uncHome, ".local", "bin", "codeagent")],
        "qoder" => [P(uncHome, ".qoder", "bin", "qodercli"), P(uncHome, ".qoder", "settings.json")],
        "qoder-cn" => [P(uncHome, ".qoder-cn", "bin"), P(uncHome, ".qoder-cn", "settings.json")],
        "opencode" => [P(uncHome, ".config", "opencode"), P(uncHome, ".local", "share", "opencode", "opencode.db"), P(uncHome, ".local", "bin", "opencode"), P(uncHome, ".opencode", "bin", "opencode")],
        "kimi" => [P(uncHome, ".kimi-code", "config.toml"), P(uncHome, ".kimi-code", "sessions"), P(uncHome, ".local", "bin", "kimi")],
        "commandcode" => [P(uncHome, ".commandcode", "auth.json"), P(uncHome, ".commandcode", "projects")],
        "mimo" => [P(uncHome, ".mimocode", "bin", "mimo"), P(uncHome, ".config", "mimocode")],
        "workbuddy" => [P(uncHome, ".workbuddy", "settings.json"), P(uncHome, ".workbuddy", "projects")],
        "workbuddy-ai" => [P(uncHome, ".workbuddy-ai", "settings.json"), P(uncHome, ".workbuddy-ai", "projects")],
        "trae" => [P(uncHome, ".trae", "hooks.json"), P(uncHome, ".trae", "argv.json")],
        "trae-cn" => [P(uncHome, ".trae-cn", "hooks.json"), P(uncHome, ".trae-cn", "argv.json")],
        "zcode" => [P(uncHome, ".zcode", "cli", "config.json")],
        _ => []
    };

    private static string P(params string[] parts) => Path.Combine(parts);

    public static bool Detected(AgentHarness harness, string uncHome, Func<string, bool> exists)
        => Evidence(harness, uncHome).Any(exists);

    public static List<WslAgentEntry> Discover(IEnumerable<string> distributions, Func<string, string>? rootOf = null, Func<string, bool>? exists = null)
    {
        rootOf ??= d => @"\\wsl.localhost\" + d;
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        var found = new List<WslAgentEntry>();
        foreach (var distro in distributions)
        {
            if (string.IsNullOrWhiteSpace(distro)) continue;
            foreach (var (linuxHome, uncHome) in Homes(rootOf(distro)))
            {
                foreach (var harness in AgentHarnesses.All)
                    if (Detected(harness, uncHome, exists)) found.Add(new WslAgentEntry(harness.Id, distro, linuxHome));
            }
        }
        return found;
    }

    public static string SettingsFile(WslAgentEntry entry, AgentHarness harness, string? wslRoot = null)
        => harness.SettingsFile(entry.Paths(wslRoot));

    public static string DisplayFile(WslAgentEntry entry, AgentHarness harness)
    {
        string uncHome = entry.UncHome();
        string full = harness.SettingsFile(entry.Paths());
        if (full.StartsWith(uncHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return entry.Distro + ": ~/" + full[(uncHome.Length + 1)..].Replace('\\', '/');
        return entry.Distro + ": " + full;
    }

    public static HookState State(WslAgentEntry entry, AgentHarness harness, string? wslRoot = null)
        => AgentHookFiles.State(harness, entry.Paths(wslRoot), entry.BrimPath);

    public static string? Install(WslAgentEntry entry, AgentHarness harness, string? wslRoot = null)
        => AgentHookFiles.Install(harness, entry.Paths(wslRoot), entry.BrimPath);

    public static string? Uninstall(WslAgentEntry entry, AgentHarness harness, string? wslRoot = null)
        => AgentHookFiles.Uninstall(harness, entry.Paths(wslRoot));
}
