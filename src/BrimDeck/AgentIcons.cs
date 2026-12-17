using System.IO;
using BrimDeck.Core.Agents;

namespace BrimDeck;

// A coding tool's own icon, wherever it shows: the collapsed row's sessions, an approval on the island, and the tool's notices
// on the notices page. One reference, "agent:<harness>", stands for the tool; NoticeIcons reads it from the first of the tool's
// sources that gives an icon: the Start menu entry of its desktop application ("aumid:<id>", as the Start menu shows it), of its
// IDE (the ids in AgentApps), its installed program ("exe:<path>"), and last the icon built into BrimDeck ("brand:agent-<id>",
// Assets\Agents). CodeAgent's program was checked 2026-11-28.
//
// A tool that may be installed as a command line alone has its icon built in, since its program carries none of its own (the
// Codex and Antigravity CLIs carry none, OpenCode's and MiMo Code's carry the Bun runtime's, checked 2026-11-28). The Qoder CLIs
// and CodeAgent carry their own and need none. Where the built-in icons come from (2026-11-28): Claude, Antigravity and Cursor,
// their installed applications (Cursor's resources\app\resources\win32\code.ico, the rounded dark square its program shows; the
// dark icon of its site draws the cube smaller); Codex, the icon of openai.com (the mark on its white plate: the Codex app's own
// is a white mark alone, which a light theme's plate would hide, so Codex shows the built-in icon even with its app installed); OpenCode and Command Code, the icons of their official sites; Kimi Code, the
// logo in its official repository (MoonshotAI/kimi-code); DeepSeek Harness, its desktop application's resources\icon.png (0.2.2-rc.5,
// 2026-12-11, scaled to 128 pixels). MiMo Code publishes no square icon, only the wide "Xiaomi MiMo"
// wordmark, which is not cut down into one: without its desktop application it shows its letter.
internal static class AgentIcons
{
    private const string Prefix = "agent:", BrandPrefix = "agent-";

    // The Start menu entries of the tool's desktop applications come first (AgentApps), then what is listed here.
    private static readonly Dictionary<string, Func<string[]>> s_sources = new(StringComparer.Ordinal)
    {
        ["claude"] = () => [.. Aumids("claude"), Brand("claude")],
        // Not the desktop application's Start menu entry: Windows gives its white mark on a transparent square, which the light
        // plates hide (checked 2026-11-29).
        ["codex"] = () => [Brand("codex")],
        ["cursor"] = () => [.. Aumids("cursor"), Brand("cursor")],
        ["antigravity"] = () => [.. Aumids("antigravity"), Brand("antigravity")],
        // CodeAgent has no desktop application; its Start menu entry runs cmd with the program's icon, under an id Windows makes
        // up from the entry's path, so the program itself is read.
        ["codeagent"] = () => [Exe(Environment.SpecialFolder.ProgramFiles, "CodeAgentCLI", "bin", "codeagentcli.exe")],
        // The CLIs carry the Qoder icon themselves.
        ["qoder"] = () => [.. Aumids("qoder"), Home("QODER_CONFIG_DIR", ".qoder", "bin", "qodercli", "qodercli.exe")],
        ["qoder-cn"] = () => [.. Aumids("qoder-cn"), Home("QODERCN_CONFIG_DIR", ".qoder-cn", "bin", "qoderclicn", "qoderclicn.exe")],
        ["kimi"] = () => [.. Aumids("kimi"), Brand("kimi")],
        ["trae"] = () => [.. Aumids("trae")],
        ["trae-cn"] = () => [.. Aumids("trae-cn")],
        ["opencode"] = () => [.. Aumids("opencode"), Brand("opencode")],
        ["workbuddy"] = () => [.. Aumids("workbuddy")],
        ["workbuddy-ai"] = () => [.. Aumids("workbuddy-ai")],
        ["zcode"] = () => [.. Aumids("zcode")],
        ["mimo"] = () => [.. Aumids("mimo")],
        ["commandcode"] = () => [.. Aumids("commandcode"), Brand("commandcode")],
        // Its CLI is run by Node, which carries no icon of its own.
        ["dsh"] = () => [.. Aumids("dsh"), Brand("dsh")],
    };

    // The tools whose icon is built in (Assets\Agents\<id>.png).
    private static readonly HashSet<string> s_brands = new(StringComparer.Ordinal) { "claude", "codex", "cursor", "antigravity", "kimi", "opencode", "commandcode", "dsh" };

    private static IEnumerable<string> Aumids(string harness) => AgentApps.Ids(harness).Select(id => "aumid:" + id);

    private static string Exe(Environment.SpecialFolder folder, params string[] parts) => "exe:" + Path.Combine([Environment.GetFolderPath(folder), .. parts]);

    // A program in the tool's folder in the user's home, or in the folder its variable names (AgentPaths.Under).
    private static string Home(string variable, params string[] parts) => "exe:" + AgentPaths.Current().Under(variable, parts);

    private static string Brand(string id) => "brand:" + BrandPrefix + id;

    // Whether "brand:<name>" names a built-in tool icon (AppBrandIcons.Read).
    public static bool IsBrand(string name) => name.StartsWith(BrandPrefix, StringComparison.Ordinal) && s_brands.Contains(name[BrandPrefix.Length..]);

    // The tool's icon reference; null for a tool without a known icon.
    public static string? Ref(string harness) => s_sources.ContainsKey(harness) ? Prefix + harness : null;

    // The icon of a notice an agent's hook sent (AgentKeys.Harness), null for any other notice.
    public static string? ForNotice(string? replaceKey) => AgentKeys.Harness(replaceKey) is { } harness ? Ref(harness) : null;

    // Where an "agent:" reference is read from, in order; null for any other reference.
    public static string[]? Sources(string iconRef)
        => iconRef.StartsWith(Prefix, StringComparison.Ordinal) && s_sources.TryGetValue(iconRef[Prefix.Length..], out var sources) ? sources() : null;
}
