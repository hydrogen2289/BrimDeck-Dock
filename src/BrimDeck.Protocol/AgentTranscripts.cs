using System.Text;
using System.Text.Json;

namespace BrimDeck.Protocol;

// What the transcript of a Claude Code session (and of the tools built on it: CodeAgent, Qoder) says that no hook does: the
// user refused a tool in the tool's own prompt, or stopped the turn. The file is one JSON record a line. The form is the
// tools' own and promised by nobody, so whatever cannot be read says nothing, and the session is then left to its hooks.
//
// - A call: {"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_1","name":"Bash","input":{...}}]}}
// - Its result: {"type":"user","message":{"content":[{"type":"tool_result","tool_use_id":"toolu_1",...}]}}; a refusal is a
//   result too (an error with the tool's words for it).
// - A stopped turn: {"type":"user","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}},
//   or "[Request interrupted by user]" when no tool ran.
public static class AgentTranscripts
{
    public const string InterruptMark = "[Request interrupted by user";

    // One line as a record; null when it is none.
    public static JsonDocument? Record(string line)
    {
        if (line.Length < 2 || line[0] != '{') return null;
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; }
    }

    // The parts of a record's message, when it is of the given type.
    private static IEnumerable<JsonElement> Parts(JsonElement record, string type)
    {
        if (record.ValueKind != JsonValueKind.Object || !record.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() != type) yield break;
        if (!record.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("content", out var content)) yield break;
        if (content.ValueKind == JsonValueKind.String) { yield return content; yield break; }
        if (content.ValueKind != JsonValueKind.Array) yield break;
        foreach (var part in content.EnumerateArray()) yield return part;
    }

    private static string? Word(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Whether the record says that the user stopped the turn.
    public static bool Interrupted(JsonElement record)
    {
        foreach (var part in Parts(record, "user"))
        {
            string? text = part.ValueKind == JsonValueKind.String ? part.GetString() : Word(part, "type") == "text" ? Word(part, "text") : null;
            if (text is not null && text.StartsWith(InterruptMark, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // Adds the ids of the record's calls of the tool with these arguments (call: AgentHook.Stamp).
    public static void Calls(JsonElement record, string tool, string call, ISet<string> ids)
    {
        foreach (var part in Parts(record, "assistant"))
            if (Word(part, "type") == "tool_use" && Word(part, "name") == tool && Word(part, "id") is { Length: > 0 } id
                && AgentHook.Stamp(tool, part.TryGetProperty("input", out var input) ? input : default) == call)
                ids.Add(id);
    }

    // Whether the record holds the result of one of the calls.
    public static bool Result(JsonElement record, ISet<string> ids)
    {
        if (ids.Count == 0) return false;
        foreach (var part in Parts(record, "user"))
            if (Word(part, "type") == "tool_result" && Word(part, "tool_use_id") is { } id && ids.Contains(id)) return true;
        return false;
    }

    // The file's length, or -1 when it is not there or cannot be read.
    public static long Length(string file)
    {
        try { var info = new FileInfo(file); return info.Exists ? info.Length : -1; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return -1; }
    }

    // The whole lines between two places of the file; a line cut by either end is left out or, at the start, read as it is
    // (it then fails as a record).
    public static List<string> Lines(string file, long from, long to)
    {
        var tail = new TranscriptTail(file, from);
        var lines = new List<string>();
        while (tail.Position < to)
        {
            long before = tail.Position;
            lines.AddRange(tail.Read((int)Math.Min(TranscriptTail.Chunk, to - before)));
            if (tail.Position == before) break;
        }
        return lines;
    }
}

// The Qoder IDE (international and CN) runs a subagent as a session of its own: its tool calls come with a session_id of their
// own and no agent_id, and nothing in them, in its transcript or in the parent's names the other (1.43.0 and CN 1.44.1,
// 2026-12-11). What tells them apart is the transcript, ~/.qoder[-cn]/projects/<folder>/transcript/<session>.jsonl:
// - A session's begins with {"type":"session_meta",...} or with the record of its SessionStart hook ({"type":"progress",
//   "data":{"hookEvent":"SessionStart",...}}); a subagent's begins with its first call ({"type":"assistant",...}) or with the
//   record of a hook on it (PreToolUse, PermissionRequest).
// - The parent wrote the call that started it, {"type":"assistant","message":{"content":[{"type":"tool_use","name":"Agent",
//   "id":"call_1",...}]}}, and writes its result ({"type":"user",...{"type":"tool_result","tool_use_id":"call_1"}}) when it
//   ended: while a subagent works, its parent is the session in the same folder with an Agent call and no result yet.
// A subagent's events are then told as its parent's, as Claude Code tells them (one session, its approvals in the parent's turn).
public static class QoderTranscripts
{
    // How far back a parent is looked for: transcripts written in the last day, the latest first, read from the end.
    private static readonly TimeSpan Recent = TimeSpan.FromDays(1);
    private const int Candidates = 16, Head = 64 << 10, Tail = 8 << 20;

    // The parent of the subagent whose transcript this is: its session id and transcript; null when the transcript is a
    // session's own, cannot be read, or no session in its folder has a subagent at work.
    public static (string Session, string Transcript)? Parent(string? transcript)
    {
        if (string.IsNullOrEmpty(transcript)) return null;
        try
        {
            if (!File.Exists(transcript) || Begins(transcript) != Start.Subagent) return null;
            var folder = new DirectoryInfo(Path.GetDirectoryName(transcript)!);
            DateTime since = DateTime.UtcNow - Recent;
            var files = folder.EnumerateFiles("*.jsonl")
                .Where(f => f.LastWriteTimeUtc >= since && !string.Equals(f.FullName, Path.GetFullPath(transcript), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(Candidates);
            foreach (var file in files)
                if (Begins(file.FullName) == Start.Session && Working(file.FullName)) return (Path.GetFileNameWithoutExtension(file.Name), file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        return null;
    }

    private enum Start { Unknown, Session, Subagent }

    // What the file's first record says it is.
    private static Start Begins(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[(int)Math.Min(Head, stream.Length)];
        stream.ReadExactly(bytes, 0, bytes.Length);
        int end = Array.IndexOf(bytes, (byte)'\n');
        if (end < 0) return Start.Unknown;
        try
        {
            using var record = JsonDocument.Parse(bytes.AsMemory(0, end));
            var root = record.RootElement;
            string? type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (type is "session_meta" or "user") return Start.Session;
            if (type == "assistant") return Start.Subagent;
            if (type == "progress" && root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("hookEvent", out var hook) && hook.ValueKind == JsonValueKind.String)
                return hook.GetString() is "SessionStart" or "UserPromptSubmit" ? Start.Session
                    : hook.GetString() is "PreToolUse" or "PostToolUse" or "PostToolUseFailure" or "PermissionRequest" ? Start.Subagent : Start.Unknown;
        }
        catch (JsonException) { }
        return Start.Unknown;
    }

    // True when the file's last Agent call has no result yet.
    private static bool Working(string file)
    {
        byte[] bytes;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            long from = Math.Max(0, stream.Length - Tail);
            stream.Seek(from, SeekOrigin.Begin);
            bytes = new byte[(int)(stream.Length - from)];
            stream.ReadExactly(bytes, 0, bytes.Length);
        }
        var open = new HashSet<string>();
        foreach (var line in Encoding.UTF8.GetString(bytes).Split('\n'))
        {
            if (!line.Contains("\"tool_use") && !line.Contains("\"tool_result")) continue;
            try
            {
                using var record = JsonDocument.Parse(line);
                if (!record.RootElement.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                    || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) continue;
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object || !part.TryGetProperty("type", out var kind)) continue;
                    if (kind.ValueEquals("tool_use") && part.TryGetProperty("name", out var name) && name.ValueEquals("Agent")
                        && part.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } called) open.Add(called);
                    else if (kind.ValueEquals("tool_result") && part.TryGetProperty("tool_use_id", out var of) && of.GetString() is { } done) open.Remove(done);
                }
            }
            // The first line read may be the end of a longer one.
            catch (JsonException) { }
        }
        return open.Count > 0;
    }
}

// What a Codex session's transcript (its rollout file) says that its hooks do not: who answers its approvals. Each turn begins
// with a record of the turn's settings, {"type":"turn_context","payload":{"approval_policy":"on-request","approvals_reviewer":
// "user",...}}. approvals_reviewer is "auto_review" (formerly "guardian_subagent") in the Codex app's "Approve for me" (Auto),
// where its automatic reviewer decides; a PermissionRequest hook's input says "default" for both (codex-rs/core/src/
// hook_runtime.rs, hook_permission_mode).
public static class CodexTranscripts
{
    private static readonly byte[] TurnMark = "\"type\":\"turn_context\""u8.ToArray();
    // Read at once, from the end; a line longer than LongestLine is none of the turn's settings (they take about 1 KB). A turn
    // of Codex wrote up to 16 MB (measured 2026-12-09); no record found within Furthest of the end says nothing.
    private const int Block = 1 << 20, LongestLine = 1 << 20;
    private const long Furthest = 64L << 20;

    public static bool AutoReviewed(string? file) => Reviewer(file) is "auto_review" or "guardian_subagent";

    // The reviewer of the latest turn's approvals, from the file's last turn_context record; null when there is none near its
    // end, it names none, or the file cannot be read.
    public static string? Reviewer(string? file)
    {
        if (string.IsNullOrEmpty(file)) return null;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long position = stream.Length, stop = Math.Max(0, position - Furthest);
            var block = new byte[Block];
            // The start of a line that went on past the block read last; skipping: a line too long was dropped, and the next
            // block's bytes after its last line break belong to it.
            byte[] rest = [];
            bool skipping = false;
            while (position > stop)
            {
                int size = (int)Math.Min(Block, position - stop);
                position -= size;
                stream.Seek(position, SeekOrigin.Begin);
                stream.ReadExactly(block, 0, size);
                ReadOnlySpan<byte> read = block.AsSpan(0, size);
                byte[] text;
                if (skipping)
                {
                    int end = read.LastIndexOf((byte)'\n');
                    if (end < 0) continue;
                    text = read[..(end + 1)].ToArray();
                    skipping = false;
                }
                else text = [.. read, .. rest];
                // Before the first line break: the end of a line that began further back.
                int first = position > 0 ? Array.IndexOf(text, (byte)'\n') : -1;
                if (first >= 0 || position == 0)
                {
                    ReadOnlySpan<byte> lines = text.AsSpan(first + 1);
                    while (lines.LastIndexOf(TurnMark) is >= 0 and var at)
                    {
                        int start = lines[..at].LastIndexOf((byte)'\n') + 1, length = lines[at..].IndexOf((byte)'\n');
                        var line = length < 0 ? lines[start..] : lines[start..(at + length)];
                        if (TurnReviewer(line, out string? reviewer)) return reviewer;
                        lines = lines[..start];
                    }
                }
                rest = first >= 0 ? text[..first] : text;
                if (rest.Length > LongestLine) { rest = []; skipping = true; }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
        return null;
    }

    // Whether the line is a turn_context record, and the reviewer it names.
    private static bool TurnReviewer(ReadOnlySpan<byte> line, out string? reviewer)
    {
        reviewer = null;
        try
        {
            using var record = JsonDocument.Parse(line.ToArray());
            var root = record.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "turn_context") return false;
            if (root.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object
                && payload.TryGetProperty("approvals_reviewer", out var value) && value.ValueKind == JsonValueKind.String)
                reviewer = value.GetString();
            return true;
        }
        catch (JsonException) { return false; }
    }
}

// Reads what is added to a transcript, from a place in it: the whole lines added since the last read. The tool keeps the file
// open and appends to it, so it is opened for a moment each time and shared with every other use.
public sealed class TranscriptTail(string file, long from)
{
    // Read at most at once. A record longer than this (a tool's long output) is passed over.
    public const int Chunk = 1 << 20;

    // Where the next read starts: after the last whole line read.
    public long Position { get; private set; } = Math.Max(0, from);
    // The rest of a line longer than a chunk is skipped up to its end.
    private bool _skipping;

    public List<string> Read(int limit = Chunk)
    {
        var lines = new List<string>();
        byte[] bytes;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            // A file that became shorter was written anew: start over from its end.
            if (stream.Length < Position) { Position = stream.Length; _skipping = false; return lines; }
            if (stream.Length == Position) return lines;
            stream.Seek(Position, SeekOrigin.Begin);
            bytes = new byte[(int)Math.Min(Math.Clamp(limit, 1, Chunk), stream.Length - Position)];
            int read = 0;
            while (read < bytes.Length && stream.Read(bytes, read, bytes.Length - read) is > 0 and var n) read += n;
            if (read < bytes.Length) Array.Resize(ref bytes, read);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return lines; }
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != (byte)'\n') continue;
            if (_skipping) _skipping = false;
            else lines.Add(Encoding.UTF8.GetString(bytes, start, i - start).TrimEnd('\r'));
            start = i + 1;
        }
        // No line ended in a full chunk: it is longer than one, and is passed over.
        if (start == 0 && bytes.Length >= Chunk) { _skipping = true; start = bytes.Length; }
        Position += start;
        return lines;
    }
}
