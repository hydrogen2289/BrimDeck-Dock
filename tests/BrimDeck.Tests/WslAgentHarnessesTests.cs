using System.Text.Json.Nodes;
using BrimDeck.Core;
using BrimDeck.Core.Agents;

// WSL coding-agent discovery, POSIX hook commands, settings persistence, and install/uninstall round-trips (T1-W1/W2).
// Every filesystem check uses a unique temporary directory and never touches real user homes or \\wsl.localhost.
internal static class WslAgentHarnessesTests
{
    public static void Run(Action<string, bool> check)
    {
        OursDetection(check);
        PosixCommandLines(check);
        ScopeFiltering(check);
        DiscoveryAndRoundTrip(check);
        SettingsAndBackup(check);
    }

    private static void OursDetection(Action<string, bool> check)
    {
        check("WSL hooks: Ours recognizes POSIX brim command lines and Exec hooks",
            AgentHarnesses.Ours("/home/alice/.local/bin/brim hook claude")
            && AgentHarnesses.Ours("'/home/a b/.local/bin/brim' hook codex")
            && AgentHarnesses.Ours("\"/home/a b/.local/bin/brim\" hook codex")
            && AgentHarnesses.Ours("~/.local/bin/brim hook claude")
            && AgentHarnesses.Ours("brim hook claude")
            && AgentHarnesses.Ours("/mnt/d/BrimDeck/brim.exe hook claude")
            && AgentHarnesses.Ours(new JsonObject { ["command"] = "/home/alice/.local/bin/brim", ["args"] = new JsonArray("hook", "claude") }));

        check("WSL hooks: Ours rejects non-brim executables and non-hook subcommands",
            !AgentHarnesses.Ours("mybrim hook claude")
            && !AgentHarnesses.Ours("/usr/local/bin/brim-helper hook claude")
            && !AgentHarnesses.Ours("/home/alice/.local/bin/brim notify send hi")
            && !AgentHarnesses.Ours("echo brim hook claude")
            && !AgentHarnesses.Ours(new JsonObject { ["command"] = "/home/alice/.local/bin/other", ["args"] = new JsonArray("hook", "claude") }));
    }

    private static void PosixCommandLines(Action<string, bool> check)
    {
        var codex = AgentHarnesses.Find("codex")!;
        var cursor = AgentHarnesses.Find("cursor")!;
        var agy = AgentHarnesses.Find("antigravity")!;
        var kimi = AgentHarnesses.Find("kimi")!;
        var qoder = AgentHarnesses.Find("qoder")!;

        foreach (var harness in new[] { codex, cursor, agy, kimi, qoder })
        {
            string plain = AgentHarnesses.CommandLine(harness, "/home/alice/.local/bin/brim");
            string spaced = AgentHarnesses.CommandLine(harness, "/home/a b/.local/bin/brim");
            string quoted = AgentHarnesses.CommandLine(harness, "/home/o'neil/.local/bin/brim");

            check($"WSL hooks: {harness.Id} plain POSIX command has no PowerShell prefix or backslashes",
                plain.StartsWith("/home/alice/.local/bin/brim hook ", StringComparison.Ordinal)
                && !plain.Contains("& '", StringComparison.Ordinal) && !plain.Contains('\\'));

            check($"WSL hooks: {harness.Id} spaced POSIX command uses POSIX single quotes",
                spaced.StartsWith("'/home/a b/.local/bin/brim' hook ", StringComparison.Ordinal)
                && !spaced.Contains("& '", StringComparison.Ordinal));

            check($"WSL hooks: {harness.Id} apostrophe POSIX command escapes single quote",
                quoted.StartsWith("'/home/o'\\''neil/.local/bin/brim' hook ", StringComparison.Ordinal));
        }

        const string posixBrim = "/home/alice/.local/bin/brim";
        string codexJson = AgentHarnesses.Installed(codex, null, posixBrim)!;
        string kimiToml = AgentHarnesses.Installed(kimi, null, posixBrim)!;
        string openJs = AgentHarnesses.Installed(AgentHarnesses.Find("opencode")!, null, posixBrim)!;
        check("WSL hooks: Installed outputs LF-only text for JSON, TOML, and PluginFile with POSIX brim",
            !codexJson.Contains("\r\n", StringComparison.Ordinal)
            && !kimiToml.Contains("\r\n", StringComparison.Ordinal)
            && !openJs.Contains("\r\n", StringComparison.Ordinal));
    }

    private static void ScopeFiltering(Action<string, bool> check)
    {
        string[] installed = ["Ubuntu-26.04", "Debian", "Ubuntu-26.04", "Arch"];
        string[] enabled = ["debian", "Kali"];

        var filtered = WslAgentHarnesses.TargetDistributions(installed, enabled);
        check("WSL hooks: only installed distros in NoticeWslDistros are looked in, case-insensitively",
            filtered.SequenceEqual(["Debian"]));

        var emptyFiltered = WslAgentHarnesses.TargetDistributions(installed, []);
        check("WSL hooks: no enabled distros returns empty",
            emptyFiltered.Count == 0);

        var entries = new List<WslAgentEntry>
        {
            new("claude", "Ubuntu-26.04", "/home/alice"),
            new("codex", "Debian", "/home/bob"),
            new("claude", "Arch", "/home/carol")
        };
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "debian" };
        var probed = WslAgentHarnesses.RunningEntries(entries, running);
        check("WSL hooks: RunningEntries selects only currently running distros so stopped distros are never woken on page open",
            probed.Count == 1 && probed[0].Distro == "Debian");
    }

    private static void DiscoveryAndRoundTrip(Action<string, bool> check)
    {
        string temp = Path.Combine(Path.GetTempPath(), "bd-wsl-harnesses-" + Guid.NewGuid().ToString("N"));
        try
        {
            string distroRoot = Path.Combine(temp, "Ubuntu-26.04");
            string alice = Path.Combine(distroRoot, "home", "alice");
            string empty = Path.Combine(distroRoot, "home", "empty");
            string rootHome = Path.Combine(distroRoot, "root");

            Directory.CreateDirectory(Path.Combine(alice, ".local", "bin"));
            File.WriteAllText(Path.Combine(alice, ".local", "bin", "claude"), "");
            File.WriteAllText(Path.Combine(alice, ".local", "bin", "agy"), "");

            Directory.CreateDirectory(Path.Combine(alice, ".codex"));
            File.WriteAllText(Path.Combine(alice, ".codex", "config.toml"), "model = \"gpt-5\"\n");

            Directory.CreateDirectory(Path.Combine(alice, ".config", "opencode"));

            Directory.CreateDirectory(Path.Combine(alice, ".kimi-code"));
            File.WriteAllText(Path.Combine(alice, ".kimi-code", "config.toml"), "default_model = \"kimi\"\n");

            Directory.CreateDirectory(empty);

            Directory.CreateDirectory(Path.Combine(rootHome, ".claude"));
            File.WriteAllText(Path.Combine(rootHome, ".claude", "settings.json"), "{\"theme\":\"dark\"}\n");

            var found = WslAgentHarnesses.Discover(["Ubuntu-26.04"], d => Path.Combine(temp, d));
            check("WSL hooks: Discover finds expected 6 entries across /home/alice and /root, ignoring empty home",
                found.Count == 6
                && found.Any(e => e is { HarnessId: "claude", Distro: "Ubuntu-26.04", Home: "/home/alice" } && e.BrimPath == "/home/alice/.local/bin/brim")
                && found.Any(e => e is { HarnessId: "codex", Distro: "Ubuntu-26.04", Home: "/home/alice" })
                && found.Any(e => e is { HarnessId: "antigravity", Distro: "Ubuntu-26.04", Home: "/home/alice" })
                && found.Any(e => e is { HarnessId: "opencode", Distro: "Ubuntu-26.04", Home: "/home/alice" })
                && found.Any(e => e is { HarnessId: "kimi", Distro: "Ubuntu-26.04", Home: "/home/alice" })
                && found.Any(e => e is { HarnessId: "claude", Distro: "Ubuntu-26.04", Home: "/root" } && e.BrimPath == "/root/.local/bin/brim")
                && !found.Any(e => e.Home == "/home/empty"));

            // Verify Install / State / Outdated / Uninstall round-trip across Exec, Nested, Named, PluginFile, Toml.
            foreach (string id in new[] { "claude", "codex", "antigravity", "opencode", "kimi" })
            {
                var entry = found.First(e => e.HarnessId == id && e.Home == "/home/alice");
                var harness = AgentHarnesses.Find(id)!;
                string settingsFile = WslAgentHarnesses.SettingsFile(entry, harness, distroRoot);

                // Seed pre-existing user content for JSON/TOML files
                if (id == "claude")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
                    File.WriteAllText(settingsFile, "{\"env\":{\"FOO\":\"1\"}}\n");
                }
                else if (id == "antigravity")
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
                    File.WriteAllText(settingsFile, "{\"other\":{\"Stop\":[{\"type\":\"command\",\"command\":\"keep\"}]}}\n");
                }

                check($"WSL hooks: {id} initially Missing",
                    WslAgentHarnesses.State(entry, harness, distroRoot) == HookState.Missing);
                check($"WSL hooks: {id} Install succeeds and sets Installed",
                    WslAgentHarnesses.Install(entry, harness, distroRoot) is null
                    && WslAgentHarnesses.State(entry, harness, distroRoot) == HookState.Installed);

                if (harness.Shape != HookFileShape.PluginFile && (id is "claude" or "antigravity" or "kimi"))
                    check($"WSL hooks: {id} creates .brimdeck-backup on first modify",
                        File.Exists(settingsFile + AgentHookFiles.BackupSuffix));

                // Outdated check when user home/brim path changes
                var movedEntry = entry with { Home = "/home/bob" };
                check($"WSL hooks: {id} reports Outdated when brim path differs",
                    AgentHarnesses.State(harness, File.ReadAllText(settingsFile), movedEntry.BrimPath) == HookState.Outdated);

                check($"WSL hooks: {id} Uninstall succeeds and returns to Missing",
                    WslAgentHarnesses.Uninstall(entry, harness, distroRoot) is null
                    && WslAgentHarnesses.State(entry, harness, distroRoot) == HookState.Missing);

                if (id == "claude")
                    check("WSL hooks: claude Uninstall preserves existing user JSON settings",
                        File.ReadAllText(settingsFile).Contains("\"FOO\"", StringComparison.Ordinal));
                else if (id == "antigravity")
                    check("WSL hooks: antigravity Uninstall preserves other named hooks",
                        File.ReadAllText(settingsFile).Contains("\"other\"", StringComparison.Ordinal));
                else if (id == "opencode")
                    check("WSL hooks: opencode Uninstall deletes brimdeck.js",
                        !File.Exists(settingsFile));
                else if (id == "kimi")
                    check("WSL hooks: kimi Uninstall preserves existing config.toml",
                        File.ReadAllText(settingsFile).Contains("default_model", StringComparison.Ordinal));
            }
        }
        finally
        {
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private static void SettingsAndBackup(Action<string, bool> check)
    {
        var defaults = new DeckSettings();
        check("WSL hooks: AgentWslFound defaults to empty", defaults.AgentWslFound.Count == 0);

        defaults.AgentWslFound =
        [
            new("claude", "Ubuntu-26.04", "/home/alice"),
            new("claude", "Ubuntu-26.04", "/home/alice"), // duplicate
            new("", "Ubuntu-26.04", "/home/alice"),       // invalid
            new("codex", "Ubuntu-26.04", "relative")      // invalid non-POSIX home
        ];

        var copy = defaults.Copy();
        copy.Normalize();
        check("WSL hooks: Copy & Normalize deduplicate/validate AgentWslFound",
            copy.AgentWslFound.Count == 1 && copy.AgentWslFound[0].Key == "wsl:Ubuntu-26.04:/home/alice:claude");

        check("WSL hooks: AgentWslFound is a global (not per-profile) key",
            !Profiles.IsProfileKey(nameof(DeckSettings.AgentWslFound)));

        check("WSL hooks: Ours recognizes POSIX quoted/unquoted brim paths and rejects non-brim commands",
            AgentHarnesses.Ours("'/home/alice/.local/bin/brim' hook claude")
            && AgentHarnesses.Ours("/home/alice/.local/bin/brim hook claude")
            && !AgentHarnesses.Ours("'/home/alice/.local/bin/brim'hook claude")
            && !AgentHarnesses.Ours("\"/home/alice/.local/bin/brim\"hook claude")
            && !AgentHarnesses.Ours("/usr/local/bin/other-tool hook claude"));

        check("WSL hooks: SeenKey formats stable non-colliding distro+harness key",
            WslAgentHarnesses.SeenKey("Ubuntu-26.04", "claude") == "wsl:Ubuntu-26.04:claude"
            && WslAgentHarnesses.TryParseSeenKey("wsl:Ubuntu-26.04:claude", out var parsedDistro, out var parsedHarness)
            && parsedDistro == "Ubuntu-26.04" && parsedHarness == "claude"
            && !WslAgentHarnesses.TryParseSeenKey("wsl::claude", out _, out _)
            && !WslAgentHarnesses.TryParseSeenKey("claude", out _, out _));

        var seenCurrent = new DeckSettings();
        var seenCached = new DeckSettings();
        string wslSeenKey = WslAgentHarnesses.SeenKey("Ubuntu-26.04", "claude");
        check("WSL hooks: AgentHarnesses.MarkSeen accepts valid WSL seen keys and rejects unknown harnesses",
            AgentHarnesses.MarkSeen(wslSeenKey, seenCurrent, [seenCached])
            && !AgentHarnesses.MarkSeen(wslSeenKey, seenCurrent, [seenCached])
            && seenCurrent.AgentHarnessesSeen.Contains(wslSeenKey) && seenCached.AgentHarnessesSeen.Contains(wslSeenKey)
            && !AgentHarnesses.MarkSeen(WslAgentHarnesses.SeenKey("Ubuntu-26.04", "unknown-tool"), seenCurrent, [seenCached]));

        var current = new DeckSettings { AgentWslFound = [new("claude", "Ubuntu-26.04", "/home/alice")] };
        var imported = new DeckSettings { AgentWslFound = [new("codex", "Debian", "/home/bob")] };
        var pkg = new BackupPackage(new BackupManifest(), imported, new Dictionary<string, byte[]>(), [], new Dictionary<Guid, string>(), null);
        var prepared = ConfigBackup.Prepare(pkg, current, new Dictionary<string, BackupDisplay?>(), _ => false);
        check("WSL hooks: ConfigBackup.Prepare keeps current PC's AgentWslFound",
            prepared.AgentWslFound.Count == 1 && prepared.AgentWslFound[0].Distro == "Ubuntu-26.04");

        // Runtime check requires both brim wrapper and brimdeck-agent binary; default-user SeenKey must not mask /root MissingRuntime
        var aliceEntry = new WslAgentEntry("claude", "Ubuntu-26.04", "/home/alice");
        var rootEntry = new WslAgentEntry("claude", "Ubuntu-26.04", "/root");
        var fakeRoot = Path.Combine(Path.GetTempPath(), "bd-wsl-fake");
        var existingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(aliceEntry.UncHome(fakeRoot), ".local", "bin", "brim"),
            Path.Combine(aliceEntry.UncHome(fakeRoot), ".local", "share", "brimdeck", "brimdeck-agent"),
            Path.Combine(rootEntry.UncHome(fakeRoot), ".local", "bin", "brim"), // wrapper alone without brimdeck-agent
        };
        bool aliceHasRuntime = aliceEntry.HasBrimRuntime(fakeRoot, existingFiles.Contains);
        bool rootHasRuntime = rootEntry.HasBrimRuntime(fakeRoot, existingFiles.Contains);
        bool distroSeen = true; // default user already reported a session sharing SeenKey("Ubuntu-26.04", "claude")
        check("WSL hooks: HasBrimRuntime requires brim + brimdeck-agent and MissingRuntime is not masked by another user's SeenKey",
            aliceHasRuntime && !rootHasRuntime
            && WslAgentHarnesses.InstalledStatus(aliceHasRuntime, distroSeen) == WslInstalledState.Connected
            && WslAgentHarnesses.InstalledStatus(rootHasRuntime, distroSeen) == WslInstalledState.MissingRuntime
            && WslAgentHarnesses.InstalledStatus(aliceHasRuntime, seen: false) == WslInstalledState.Ready);
    }
}
