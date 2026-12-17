using BrimDeck.Core;
using BrimDeck.Core.Agents;

internal static class ProfileDirectoryTests
{
    public static async Task Run(string root, Action<string, bool> check)
    {
        string At(params string[] parts) => Path.Combine([root, "custom profiles", .. parts]);
        var variables = new Dictionary<string, string>
        {
            ["VSCODE_APPDATA"] = At("editors"), ["XDG_DATA_HOME"] = At("data"), ["XDG_CONFIG_HOME"] = At("config"),
            ["OPENCODE_CONFIG_DIR"] = At("open config"), ["MIMOCODE_CONFIG_DIR"] = At("extra"),
            ["MIMOCODE_HOME"] = At("mimo"), ["MIMOCODE_DB"] = "other.db", ["OPENCODE_DB"] = At("db", "custom.db"),
            ["SAND_USER_DATA_DIR"] = At("sand"), ["DSH_HOME"] = At("dsh"), ["KIMI_CODE_HOME"] = At("kimi"),
            ["CODEX_HOME"] = At("codex"), ["CLAUDE_CONFIG_DIR"] = At("claude")
        };
        string? Env(string name) => variables.GetValueOrDefault(name);
        var buddy = At("buddy profile");
        variables["WORKBUDDY_CONFIG_DIR"] = $"\"{buddy}\"";
        variables["CODEBUDDY_CONFIG_DIR"] = At("other");
        var snapshots = Directory.CreateDirectory(Path.Combine(buddy, "product-snapshots")).FullName;
        File.WriteAllText(Path.Combine(snapshots, "acc-product-config-v3-test.json"), """{"dataFolderName":".workbuddy-ai"}""");
        var paths = new AgentPaths(At("home"), At("roaming"), At("local"), Env);
        var locations = DataLocations.Resolve(paths.Home, paths.Roaming, paths.Local, null, null).WithOverrides(paths.Home, Env);
        check("WorkBuddy applies a shared override only to its identified edition",
            locations.WorkBuddyAiHome == buddy && locations.WorkBuddyHome == At("home", ".workbuddy"));
        check("MiMo home takes precedence over XDG and a DB override leaves the account under data",
            locations.MiMoDatabase == At("mimo", "data", "other.db") && locations.MiMoData == At("mimo", "data")
            && MiMoUsage.DatabasePath(locations.MiMoData, At("separate.db")) == At("separate.db")
            && MiMoUsage.DatabasePath(locations.MiMoData, ":memory:") == "");
        check("OpenCode custom database and editor profiles are evidence of installation",
            AgentHarnesses.Detected(AgentHarnesses.Find("opencode")!, paths, p => p == At("db", "custom.db"))
            && AgentHarnesses.Detected(AgentHarnesses.Find("trae-cn")!, paths, p => p == At("editors", "Trae CN"))
            && AgentHarnesses.Detected(AgentHarnesses.Find("cursor")!, paths, _ => false, app => app == "Cursor" ? At("custom") : null));

        var expected = new Dictionary<string, string>
        {
            ["trae"] = At("home", ".trae", "hooks.json"), ["trae-cn"] = At("home", ".trae-cn", "hooks.json"),
            ["cursor"] = At("home", ".cursor", "hooks.json"), ["mimo"] = At("mimo", "config", "plugins", "brimdeck.js"),
            ["opencode"] = At("open config", "plugins", "brimdeck.js"), ["kimi"] = At("kimi", "config.toml"),
            ["claude"] = At("claude", "settings.json"), ["codex"] = At("codex", "hooks.json"), ["dsh"] = At("dsh", "brimdeck.mjs"),
            ["zcode"] = At("home", ".zcode", "cli", "config.json"),
            ["antigravity"] = At("home", ".gemini", "config", "hooks.json"),
            ["workbuddy"] = At("home", ".workbuddy", "settings.json"),
            ["workbuddy-ai"] = Path.Combine(buddy, "settings.json"),
            ["commandcode"] = At("home", ".commandcode", "mods", CommandCodeMod.FileName)
        };
        const string brim = @"D:\test\brim.exe";
        foreach (var (id, file) in expected)
        {
            var h = AgentHarnesses.Find(id)!;
            check($"{id} installs, checks and removes hooks in its own config directory",
                h.SettingsFile(paths) == file && AgentHookFiles.Install(h, paths, brim) is null && File.Exists(file)
                && AgentHookFiles.State(h, paths, brim) == HookState.Installed && AgentHookFiles.Uninstall(h, paths) is null
                && AgentHookFiles.State(h, paths, brim) == HookState.Missing);
        }
        variables.Remove("MIMOCODE_HOME");
        variables.Remove("OPENCODE_CONFIG_DIR");
        check("XDG global plugins apply without an OpenCode override or MiMo home; an extra MiMo config does not replace them",
            paths.MiMoConfig == At("config", "mimocode") && paths.OpenCodeConfig == At("config", "opencode"));
        File.WriteAllText(Path.Combine(snapshots, "acc-product-config-v3-other.json"), """{"dataFolderName":".workbuddy"}""");
        check("WorkBuddy editions never share a hook target when snapshots conflict",
            paths.WorkBuddyConfig(".workbuddy") != buddy && paths.WorkBuddyConfig(".workbuddy-ai") != buddy);
        File.WriteAllText(expected["zcode"], """{"storage":{"sessionDbPath":"~/sessions/z.db"}}""");
        check("ZCode session database settings leave the hook path unchanged",
            ZCodeUsage.SessionDatabase(locations.ZCodeHome, null) == At("home", "sessions", "z.db")
            && ZCodeUsage.SessionDatabase(locations.ZCodeHome, At("manual.db")) == At("manual.db"));

        var desktop = new Desktop();
        using var service = new UsageService(desktop, locations);
        var settings = new DeckSettings { Apps = [new AppEntry { QuotaSource = ProviderId.Cursor }, new AppEntry { QuotaSource = ProviderId.QwenWorkCn }] };
        settings.Normalize();
        await service.RefreshAsync(settings);
        check("Cursor and TRAE resolve VSCODE_APPDATA when closed; Grok Bot has an independent data directory",
            desktop.Cursor == At("editors", "Cursor", "User", "globalStorage", "state.vscdb")
            && TraeUsage.DataFolders(locations, desktop, TraeUsage.China).SequenceEqual([At("editors", "Trae CN"), At("editors", "TRAE SOLO CN")])
            && locations.GrokBotDirectory == At("sand"));
        desktop.Running = At("running");
        await service.RefreshAsync(settings);
        check("Cursor and QwenWork CN pick up the running profile on the next refresh",
            desktop.Cursor == At("running", "Cursor", "User", "globalStorage", "state.vscdb") && desktop.Qwen == At("running", "QwenWorkCN"));
    }

    private sealed class Desktop : IDesktopSources
    {
        public string? Running, Cursor, Qwen;
        public string? UserDataDirectory(string app) => Running is null ? null : Path.Combine(Running, app);
        public string? ReadCursorToken(string database) { Cursor = database; return null; }
        public string? ReadQwenWorkSignIn(string folder) { Qwen = folder; return null; }
        public Task<IReadOnlyList<LocalEndpoint>> FindAntigravityAsync(CancellationToken cancellation) => throw new NotSupportedException();
    }
}
