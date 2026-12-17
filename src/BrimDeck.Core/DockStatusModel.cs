using System.Globalization;

namespace BrimDeck.Core;

// The pure rules of the dock's status buttons, following PixelPerch's dock (net.rs, buttons.rs, bar.rs):
// how a network speed is written, what one notch of the mouse wheel does to the volume, and which speaker glyph a
// level asks for. Kept platform-neutral so the rules can be tested without Windows.
public static class DockStatusModel
{
    // One notch of the wheel turns the volume by two percent, as on Windows' own speaker icon.
    public const float VolumePerNotch = 0.02f;

    public static float VolumeAfterWheel(float level, int wheelDelta) =>
        Math.Clamp(level + wheelDelta / 120f * VolumePerNotch, 0f, 1f);

    // Bytes per second from two readings of a counter `seconds` apart. A counter that went backwards (an adapter
    // that was reset) reads as nothing rather than as a huge negative rate.
    public static double PerSecond(long before, long now, double seconds) =>
        seconds <= 0 || now < before ? 0 : (now - before) / seconds;

    // A speed in bits, cut short for the dock: "850K", "12.4M", "200M".
    public static string ShortRate(double bytesPerSecond)
    {
        double kbps = Math.Max(0, bytesPerSecond) * 8.0 / 1000.0;
        if (kbps < 1000.0) return kbps.ToString("F0", CultureInfo.InvariantCulture) + "K";
        (double value, string unit) = kbps < 1_000_000.0 ? (kbps / 1000.0, "M") : (kbps / 1_000_000.0, "G");
        return value.ToString(value < 100.0 ? "F1" : "F0", CultureInfo.InvariantCulture) + unit;
    }

    // A speed in bits, as Windows shows network speeds: "12.4 Mbps".
    public static string Rate(double bytesPerSecond)
    {
        double kbps = Math.Max(0, bytesPerSecond) * 8.0 / 1000.0;
        return kbps < 1000.0 ? kbps.ToString("F0", CultureInfo.InvariantCulture) + " Kbps"
            : kbps < 1_000_000.0 ? (kbps / 1000.0).ToString("F1", CultureInfo.InvariantCulture) + " Mbps"
            : (kbps / 1_000_000.0).ToString("F1", CultureInfo.InvariantCulture) + " Gbps";
    }

    // The dock's two lines: down, then up.
    public static (string Down, string Up) SpeedLines(double downBytesPerSecond, double upBytesPerSecond) =>
        ("\u2193 " + ShortRate(downBytesPerSecond), "\u2191 " + ShortRate(upBytesPerSecond));

    // The tooltip's line: the full rates each way.
    public static string SpeedTip(double downBytesPerSecond, double upBytesPerSecond) =>
        "\u2193 " + Rate(downBytesPerSecond) + "   \u2191 " + Rate(upBytesPerSecond);

    // The speaker's waves: 0 (silent) to 3. Muted draws no waves at all.
    public static int Waves(float level, bool muted) => muted ? 0
        : level < 0.01f ? 0
        : level < 0.34f ? 1
        : level < 0.67f ? 2
        : 3;

    // The keyboard language's label, as Windows' taskbar shows it: the language's three letters over its region's
    // two ("ENG" over "US"), trimmed and upper-cased. Null when Windows gave no language.
    public static (string Language, string Region)? LanguageLabel(string? language, string? region)
    {
        string lang = (language ?? "").Trim().ToUpperInvariant();
        return lang.Length == 0 ? null : (lang, (region ?? "").Trim().ToUpperInvariant());
    }
}