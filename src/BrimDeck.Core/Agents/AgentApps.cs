namespace BrimDeck.Core.Agents;

// The application ids (AUMIDs) the coding tools' own desktop applications and IDEs register with Windows, by AgentHarnesses id.
// Each was checked on a machine with the application installed (2026-11-25; Qoder, Qoder CN, the Antigravity IDE 2026-11-28).
// The tools' icons are read from these Start menu entries (AgentIcons). Tools without a desktop application (CodeAgent, the
// CLIs) have none.
public static class AgentApps
{
    private static readonly Dictionary<string, string[]> s_ids = new(StringComparer.Ordinal)
    {
        ["claude"] = ["Claude_pzs8sxrjxfjjc!Claude"],
        ["codex"] = ["OpenAI.Codex_2p2nqsd0c76g0!App"],
        ["cursor"] = ["Anysphere.Cursor"],
        ["antigravity"] = ["electron.app.Antigravity", "Google.AntigravityIDE"],
        // The Qoder IDE reads the Qoder app's settings and reports as the same tool.
        ["qoder"] = ["com.qoder.app", "AlibabaCloud.Qoder"],
        ["qoder-cn"] = ["com.qodercn.app", "AlibabaCloud.QoderCN"],
        ["kimi"] = ["com.kimi.code.desktop"],
        ["trae"] = ["ByteDance.Trae"],
        ["trae-cn"] = ["ByteDance.TraeCN"],
        ["opencode"] = ["ai.opencode.desktop"],
        ["workbuddy"] = ["WorkBuddy.WorkBuddy"],
        ["workbuddy-ai"] = ["WorkBuddy.WorkBuddyAI"],
        ["zcode"] = ["dev.zcode.app"],
        ["mimo"] = ["com.xiaomi.mimo.desktop"],
        ["commandcode"] = ["ai.commandcode.desktop", "electron.app.Command Code"],
        // Checked 2026-12-11 (0.2.2-rc.5).
        ["dsh"] = ["com.deepseek.dsh"],
    };

    private static readonly Dictionary<string, string> s_harnessOf = s_ids.SelectMany(pair => pair.Value.Select(id => (Id: id, Harness: pair.Key)))
        .ToDictionary(entry => entry.Id, entry => entry.Harness, StringComparer.OrdinalIgnoreCase);

    // The tool's application ids, in the order its icon is looked for; empty for a tool without one.
    public static IReadOnlyList<string> Ids(string harness) => s_ids.TryGetValue(harness, out var ids) ? ids : [];

    // The tool whose application registered this id; null for any other application.
    public static string? Harness(string? appId) => appId is { Length: > 0 } && s_harnessOf.TryGetValue(appId, out var harness) ? harness : null;
}
