using System.Diagnostics;
using System.IO;
using BrimDeck.Core;

namespace BrimDeck;

// What the background weather reading did when something went other than planned: a pass that got nothing new, its recovery, a
// move of the current location, the network coming back. weather.log in the data folder, so a report that the collapsed weather
// went missing can be checked against it. Lines hold times and counts only, never a place's name, a position or a key. Each
// kind is written at most once in ten minutes; the file is cleared past 256 KB.
internal static class WeatherLog
{
    private const long Limit = 256 * 1024;
    private static readonly TimeSpan Quiet = TimeSpan.FromMinutes(10);
    private static readonly object Gate = new();
    private static readonly Dictionary<string, DateTimeOffset> Last = new(StringComparer.Ordinal);

    internal static void Note(string kind, string text)
    {
        var now = DateTimeOffset.Now;
        lock (Gate)
        {
            if (Last.TryGetValue(kind, out var last) && now - last < Quiet) return;
            Last[kind] = now;
        }
        string line = $"[{now:yyyy-MM-dd HH:mm:ss zzz}] {ApplicationVersion.Current} {kind}: {text}";
        Debug.WriteLine(line);
        string path = Path.Combine(WeatherFiles.Root, "weather.log");
        _ = Task.Run(() => Write(path, line));
    }

    private static void Write(string path, string line)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > Limit) File.Delete(path);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}
