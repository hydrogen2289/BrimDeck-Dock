using System.Text.Json;
using BrimDeck.Protocol;

namespace BrimDeck.Core.Agents;

// A session's name as its tool shows it, read from the tool's own files. The forms are the tools' own and promised by nobody, so
// whatever cannot be read gives no name, and the notices page then names the session by its first prompt (AgentSession.Shown).
//
// - Claude Code (and the Claude desktop app, which runs it): the transcript holds {"type":"custom-title","customTitle":"…",
//   "sessionId":"…"}, written again as the session goes on; the last one is the current name (checked on this PC, 2026-11-29).
// - Codex: %CODEX_HOME% (else ~/.codex) holds session_index.jsonl, a line {"id":"…","thread_name":"…","updated_at":"…"} for
//   each name a thread was given; the id is the session's (its rollout file's session_meta names the same id).
public static class AgentTitles
{
    private const string ClaudeMark = "\"type\":\"custom-title\"";
    // How much of a transcript's end is looked through first, and the largest transcript read whole when its end has no name.
    private const long TailBytes = 256 * 1024, WholeLimit = 16L * 1024 * 1024;
    private static readonly object s_codexGate = new();
    private static string s_codexPath = "";
    private static long s_codexLength = -1, s_codexTicks;
    private static Dictionary<string, string> s_codexTitles = new(StringComparer.Ordinal);

    // The session's name, or null. Reads files: called off the interface's thread.
    public static string? Read(string harness, string session, string? transcript)
    {
        if (harness == "codex") return CodexTitleCached(session);
        return transcript is { Length: > 0 } && transcript.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ? ClaudeTitleOf(transcript) : null;
    }

    // The last name in Claude Code's transcript lines.
    public static string? ClaudeTitle(IEnumerable<string> lines)
    {
        string? title = null;
        foreach (var line in lines)
        {
            if (!line.Contains(ClaudeMark, StringComparison.Ordinal)) continue;
            using var record = AgentTranscripts.Record(line);
            if (record is not null && Word(record.RootElement, "type") == "custom-title" && Word(record.RootElement, "customTitle") is { Length: > 0 } name) title = name;
        }
        return title;
    }

    // The last name Codex's index gives the session.
    public static string? CodexTitle(IEnumerable<string> lines, string session)
    {
        string? title = null;
        foreach (var line in lines)
        {
            if (!line.Contains(session, StringComparison.Ordinal)) continue;
            using var record = AgentTranscripts.Record(line);
            if (record is not null && Word(record.RootElement, "id") == session && Word(record.RootElement, "thread_name") is { Length: > 0 } name) title = name;
        }
        return title;
    }

    // The last prompt the user typed, as Claude Code's transcript keeps it ({"type":"last-prompt","lastPrompt":"…"}, written after
    // each prompt; checked on this PC, 2026-11-29): the prompt of a turn that began before BrimDeck saw the session.
    public static string? LastPrompt(IEnumerable<string> lines)
    {
        string? prompt = null;
        foreach (var line in lines)
        {
            if (!line.Contains(PromptMark, StringComparison.Ordinal)) continue;
            using var record = AgentTranscripts.Record(line);
            if (record is not null && Word(record.RootElement, "type") == "last-prompt" && Word(record.RootElement, "lastPrompt") is { Length: > 0 } words) prompt = words;
        }
        return prompt;
    }

    private const string PromptMark = "\"type\":\"last-prompt\"";

    // The last prompt the transcript's end holds (LastPrompt), or null. Reads a file: called off the interface's thread.
    public static string? LastPromptOf(string? transcript)
    {
        if (transcript is not { Length: > 0 } file || !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) return null;
        long length = AgentTranscripts.Length(file);
        return length > 0 ? LastPrompt(AgentTranscripts.Lines(file, Math.Max(0, length - TailBytes), length)) : null;
    }

    private static string? ClaudeTitleOf(string file)
    {
        long length = AgentTranscripts.Length(file);
        if (length <= 0) return null;
        long from = Math.Max(0, length - TailBytes);
        if (ClaudeTitle(AgentTranscripts.Lines(file, from, length)) is { } title) return title;
        return from > 0 && length <= WholeLimit ? ClaudeTitle(AgentTranscripts.Lines(file, 0, from)) : null;
    }

    private static string? CodexTitleCached(string session)
    {
        string home = Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } set ? set
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        string file = Path.Combine(home, "session_index.jsonl");
        long length, ticks;
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length <= 0 || info.Length > WholeLimit)
            {
                lock (s_codexGate) { s_codexPath = ""; s_codexLength = -1; s_codexTicks = 0; s_codexTitles.Clear(); }
                return null;
            }
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }

        lock (s_codexGate)
            if (s_codexPath == file && s_codexLength == length && s_codexTicks == ticks)
                return s_codexTitles.TryGetValue(session, out var cached) ? cached : null;

        var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in AgentTranscripts.Lines(file, 0, length))
        {
            using var record = AgentTranscripts.Record(line);
            if (record is not null && Word(record.RootElement, "id") is { Length: > 0 } id && Word(record.RootElement, "thread_name") is { Length: > 0 } name)
                parsed[id] = name;
        }
        lock (s_codexGate)
        {
            s_codexPath = file; s_codexLength = length; s_codexTicks = ticks; s_codexTitles = parsed;
            return parsed.TryGetValue(session, out var title) ? title : null;
        }
    }

    private static string? Word(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
