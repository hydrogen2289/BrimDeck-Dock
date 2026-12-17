using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

public enum WeatherIconKind { Sunny, Moon, PartlyCloudyDay, PartlyCloudyNight, Cloudy, RainLight, Rain, RainHeavy, Thunderstorm, Sleet, SnowLight, Snow, SnowHeavy, Hail, Fog, Haze, Dust, Wind }

// The parts of a weather icon that take a color of their own.
public enum WeatherInk { Cloud, Sun, Moon, Rain, Snow, Mist, Dust }

// The colors of the weather icons' parts, from the panel's theme: the cloud in the primary text color, the sun and lightning in the
// caution color, the moon in an indigo night blue (#9B9DF4, moved just far enough to read on the theme's surface), rain drops in the accent, snow and hail half way between the accent and the
// primary text, fog and haze in the secondary text, dust half way between the caution color and the secondary text. Under high
// contrast every part is the primary text.
internal sealed class WeatherInks
{
    private static readonly ConditionalWeakTable<PanelLook, Cached> Cache = new();
    private sealed class Cached { public int Generation; public bool HighContrast; public WeatherInks? Value; }

    internal static WeatherInks For(PanelLook look)
    {
        var entry = Cache.GetOrCreateValue(look);
        if (entry.Value is not null && entry.Generation == look.Generation && entry.HighContrast == look.HighContrast)
            return entry.Value;
        entry.Generation = look.Generation;
        entry.HighContrast = look.HighContrast;
        return entry.Value = new WeatherInks(look);
    }

    private readonly Brush[] _brushes;
    private readonly string[] _colors;
    internal PanelLook Look { get; }
    public WeatherInks(PanelLook look)
    {
        Look = look;
        string primary = look.Primary, sun = look.Hex("caution"), accent = look.Accent, secondary = look.Secondary;
        // A see-through theme color (the dark theme's secondary text is #9EEBEBF5) as it shows on the surface: mixing it as it is
        // would drop its transparency and take the bright color under it.
        string Solid(string color) => Flat(look, color);
        string[] colors = look.HighContrast ? [primary, primary, primary, primary, primary, primary, primary]
            : [primary, sun, look.Readable(Moon), accent, AgendaDraw.Mix(accent, primary, .5), Solid(secondary), AgendaDraw.Mix(sun, Solid(secondary), .5)];
        _colors = colors;
        _brushes = [.. colors.Select(color => (Brush)UI.Brush(color))];
    }
    public Brush this[WeatherInk ink] => _brushes[(int)ink];
    // A theme color as it shows on the theme's surface, without transparency.
    internal static string Flat(PanelLook look, string color)
    {
        var c = (Color)ColorConverter.ConvertFromString(color);
        var s = (Color)ColorConverter.ConvertFromString(look.Hex("surface"));
        double a = c.A / 255.0;
        byte Part(byte over, byte under) => (byte)Math.Round(under + (over - under) * a);
        return Color.FromRgb(Part(c.R, s.R), Part(c.G, s.G), Part(c.B, s.B)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
    public string Hex(WeatherInk ink) => _colors[(int)ink];
    // The moon's own color: neither a theme color nor yellow, a night blue clearly apart from the rain's accent.
    private const string Moon = "#9B9DF4";
}

// The weather icons: Material Symbols Rounded, filled (Google, Apache License 2.0; see ThirdPartyNotices.txt). Each icon is the
// library's own shapes, each shape colored by its part (WeatherInks), some icons only a few of a symbol's shapes (rain and snow
// by their amount). Drawn in a square box at the box's middle, whatever the icon's own bounds.
internal static class WeatherIcons
{
    internal readonly record struct Part(WeatherInk Ink, string Data, double X = 0, double Y = 0);

    private static readonly Dictionary<WeatherIconKind, Part[]> Data = new()
    {
        [WeatherIconKind.Sunny] =
        [
            new(WeatherInk.Sun, "F1 M479.82 -770q-12.82 0 -21.32 -8.63q-8.5 -8.62 -8.5 -21.37v-90q0 -12.75 8.68 -21.38q8.67 -8.62 21.5 -8.62q12.82 0 21.32 8.62q8.5 8.63 8.5 21.38v90q0 12.75 -8.68 21.37q-8.67 8.63 -21.5 8.63Z"),
            new(WeatherInk.Sun, "F1 M685 -685q-9 -9 -9 -21.1q0 -12.1 9 -20.9l63 -64q9.07 -9 21.53 -9q12.47 0 21.47 9q9 9 9 21t-9 21l-64 64q-9 9 -21 9t-21 -9Z"),
            new(WeatherInk.Sun, "F1 M800 -450q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h90q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-90Z"),
            new(WeatherInk.Sun, "F1 M479.82 -40Q467 -40 458.5 -48.63Q450 -57.25 450 -70v-90q0 -12.75 8.68 -21.38q8.67 -8.62 21.5 -8.62q12.82 0 21.32 8.62q8.5 8.63 8.5 21.38v90q0 12.75 -8.68 21.37q-8.67 8.63 -21.5 8.63Z"),
            new(WeatherInk.Sun, "F1 M233 -685l-64 -63q-9 -8.87 -9 -21.43q0 -12.57 9.39 -21.57q8.61 -9 20.61 -9t21 9l64 64q9 9 9 21t-9 21q-9.27 8 -21.64 8q-12.36 0 -20.36 -8Z"),
            new(WeatherInk.Sun, "F1 M749 -169l-64 -64q-9 -8.8 -9 -20.9q0 -12.1 9 -21.1q8.25 -8 20.63 -8q12.37 0 21.37 8l65 63q9 9 8.63 21.6q-0.37 12.61 -8.53 21.5q-8.89 8.9 -21.5 8.9q-12.6 0 -21.6 -9Z"),
            new(WeatherInk.Sun, "F1 M70 -450q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32Q57.25 -510 70 -510h90q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H70Z"),
            new(WeatherInk.Sun, "F1 M169 -169.39q-9 -8.61 -9 -20.61t9 -21l64 -64q8.25 -8 20.63 -8q12.37 0 21.37 8.25q9 9 9 21.37q0 12.38 -9 21.38l-63 63q-8.87 9 -21.43 9q-12.57 0 -21.57 -9.39Z"),
            new(WeatherInk.Sun, "F1 M480 -240q-100 0 -170 -70t-70 -170q0 -100 70 -170t170 -70q100 0 170 70t70 170q0 100 -70 170t-170 70Z")
        ],
        [WeatherIconKind.Moon] =
        [
            new(WeatherInk.Moon, "F1 M484 -80q-84 0 -157.5 -32t-128 -86.5Q144 -253 112 -326.5T80 -484q0 -132 77.5 -238T361 -868q17 -5 31 5t12 27q-7 88 23.5 169.5T521 -522q63 63 145 94t170 24q17 -2 26.5 13t4.5 32q-40 125 -145.5 202T484 -80Z")
        ],
        [WeatherIconKind.PartlyCloudyDay] =
        [
            new(WeatherInk.Sun, "F1 M749 -169l-63 -63q-9 -9.07 -9 -21.53q0 -12.47 9 -21.47q9 -9 21.47 -9q12.46 0 21.53 9l63 63q9 9.07 9 21.53q0 12.47 -9.05 21.47q-9.06 9 -21.5 9q-12.45 0 -21.45 -9Z"),
            new(WeatherInk.Sun, "F1 M558 -253q0 -61 -41 -104.5T416 -401q-20 -56 -68 -89t-108 -30q14 -88 82.5 -144T480 -720q100 0 170 70t70 170q0 78 -44.5 140T558 -253Z"),
            new(WeatherInk.Sun, "F1 M800 -450q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h90q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-90Z"),
            new(WeatherInk.Sun, "F1 M233 -685l-64 -64q-9 -9 -9 -21t9 -21q8.8 -9 20.9 -9q12.1 0 21.1 9l64 64q9 8.8 9 20.9q0 12.1 -9 21.1q-9 9 -21 9t-21 -9Z"),
            new(WeatherInk.Sun, "F1 M685 -685q-9 -9 -9 -21.47q0 -12.46 9 -21.53l63 -63q9.07 -9 21.53 -9q12.47 0 21.47 9q9 9 9 21t-9 21l-64 64q-9 9 -21 9t-21 -9Z"),
            new(WeatherInk.Sun, "F1 M479.82 -770q-12.82 0 -21.32 -8.63q-8.5 -8.62 -8.5 -21.37v-90q0 -12.75 8.68 -21.38q8.67 -8.62 21.5 -8.62q12.82 0 21.32 8.62q8.5 8.63 8.5 21.38v90q0 12.75 -8.68 21.37q-8.67 8.63 -21.5 8.63Z"),
            new(WeatherInk.Cloud, "F1 M240 -180q-57.75 0 -98.87 -41.18q-41.13 -41.17 -41.13 -99Q100 -378 141.13 -419q41.12 -41 98.87 -41q38.86 0 71.64 20.91Q344.43 -418.19 359 -382l18.24 41H421q33 0 56 24t23 57q0 33 -23.5 56.5T420 -180H240Z")
        ],
        [WeatherIconKind.PartlyCloudyNight] =
        [
            new(WeatherInk.Moon, "F1 M561 -482q66 66 145.5 93.5T877 -367q8 -1 14 2.5t11 8.5q5 5 6.5 12t-0.5 15q-38 130 -142.5 209.5T524 -40h-8q35 -24 54.5 -61t19.5 -79q0 -66 -42 -113t-105 -55q-30 -56 -84 -89t-119 -33q-32 0 -62.5 8.5T120 -436v-8q0 -142 79 -240.5T408 -826q8 -2 15.5 -1t12.5 6q5 5 9 11t3 14q-5 91 21 169.5T561 -482Z"),
            new(WeatherInk.Cloud, "F1 M240 -410q51 0 93.5 27.5T396 -307l7 17h19q45 0 76.5 32t31.5 78q0 46 -32.5 78T420 -70H240q-70 0 -120 -50T70 -240q0 -71 50 -120.5T240 -410Z")
        ],
        [WeatherIconKind.Cloudy] =
        [
            new(WeatherInk.Cloud, "F1 M251 -160q-88 0 -149.5 -61.5T40 -371q0 -78 50 -137t127 -71q20 -97 94 -158.5T482 -799q112 0 189 81.5T748 -522v24q72 -2 122 46.5T920 -329q0 69 -50 119t-119 50H251Z")
        ],
        [WeatherIconKind.RainLight] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Rain, "F1 M558 -83q-11 5 -23.5 1T517 -97l-69 -138q-5 -11 -1.5 -23.5T461 -276q11 -5 23.5 -1t17.5 15l69 138q5 11 1.5 23.5T558 -83Z")
        ],
        [WeatherIconKind.Rain] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Rain, "F1 M318 -84q-11 5 -23.5 1.5T277 -97l-69 -138q-5 -11 -1 -23.5t15 -17.5q11 -5 23.5 -1.5T263 -263l69 139q5 11 1 23t-15 17Z"),
            new(WeatherInk.Rain, "F1 M798 -84q-11 5 -23.5 1T757 -98l-69 -138q-5 -11 -1.5 -23.5T701 -277q11 -5 23.5 -1t17.5 15l69 138q5 11 1.5 23.5T798 -84Z")
        ],
        [WeatherIconKind.RainHeavy] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Rain, "F1 M558 -83q-11 5 -23.5 1T517 -97l-69 -138q-5 -11 -1.5 -23.5T461 -276q11 -5 23.5 -1t17.5 15l69 138q5 11 1.5 23.5T558 -83Z"),
            new(WeatherInk.Rain, "F1 M798 -84q-11 5 -23.5 1T757 -98l-69 -138q-5 -11 -1.5 -23.5T701 -277q11 -5 23.5 -1t17.5 15l69 138q5 11 1.5 23.5T798 -84Z"),
            new(WeatherInk.Rain, "F1 M318 -84q-11 5 -23.5 1.5T277 -97l-69 -138q-5 -11 -1 -23.5t15 -17.5q11 -5 23.5 -1.5T263 -263l69 139q5 11 1 23t-15 17Z")
        ],
        [WeatherIconKind.Thunderstorm] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Sun, "F1 M327 -40q-10 0 -15.5 -8T309 -65l27 -75h-65q-4 0 -6.5 -3t-0.5 -7l41 -115q2 -7 7.5 -11t13.5 -4h61q8 0 12.5 6.5T401 -259l-34 79h68q5 0 6.5 4t-1.5 8L346 -47q-3 4 -7 5.5T327 -40Z"),
            new(WeatherInk.Sun, "F1 M597 -80q-10 0 -15.5 -8t-2.5 -17l19 -55h-67q-4 0 -6.5 -3t-0.5 -7l33 -95q2 -7 8 -11t14 -4h61q8 0 12.5 6.5T654 -259l-26 59h66q5 0 7 4t-1 8L616 -87q-1 1 -19 7Z")
        ],
        [WeatherIconKind.Sleet] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Rain, "F1 M318 -84q-11 5 -23.5 1.5T277 -97l-69 -138q-5 -11 -1 -23.5t15 -17.5q11 -5 23.5 -1.5T263 -263l69 139q5 11 1 23t-15 17Z"),
            new(WeatherInk.Rain, "F1 M798 -84q-11 5 -23.5 1T757 -98l-69 -138q-5 -11 -1.5 -23.5T701 -277q11 -5 23.5 -1t17.5 15l69 138q5 11 1.5 23.5T798 -84Z"),
            new(WeatherInk.Snow, "F1 M499.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z", 0, 40)
        ],
        [WeatherIconKind.SnowLight] =
        [
            new(WeatherInk.Cloud, "F1 M290 -380q-86.86 0 -148.43 -61.52Q80 -503.04 80 -589.83Q80 -669 136.5 -731Q193 -793 277 -799q32 -56 84.5 -88.5T480.42 -920q90.58 0 152.08 57.5Q694 -805 708 -720q79 4 125.5 53.5T880 -550.38Q880 -480 830.42 -430Q780.83 -380 710 -380H290Z"),
            new(WeatherInk.Snow, "F1 M499.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z")
        ],
        [WeatherIconKind.Snow] =
        [
            new(WeatherInk.Cloud, "F1 M290 -380q-86.86 0 -148.43 -61.52Q80 -503.04 80 -589.83Q80 -669 136.5 -731Q193 -793 277 -799q32 -56 84.5 -88.5T480.42 -920q90.58 0 152.08 57.5Q694 -805 708 -720q79 4 125.5 53.5T880 -550.38Q880 -480 830.42 -430Q780.83 -380 710 -380H290Z"),
            new(WeatherInk.Snow, "F1 M259.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z"),
            new(WeatherInk.Snow, "F1 M499.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z"),
            new(WeatherInk.Snow, "F1 M739.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z")
        ],
        [WeatherIconKind.SnowHeavy] =
        [
            new(WeatherInk.Cloud, "F1 M290 -380q-86.86 0 -148.43 -61.52Q80 -503.04 80 -589.83Q80 -669 136.5 -731Q193 -793 277 -799q32 -56 84.5 -88.5T480.42 -920q90.58 0 152.08 57.5Q694 -805 708 -720q79 4 125.5 53.5T880 -550.38Q880 -480 830.42 -430Q780.83 -380 710 -380H290Z"),
            new(WeatherInk.Snow, "F1 M259.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z"),
            new(WeatherInk.Snow, "F1 M379.86 -80Q363 -80 351.5 -91.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36T379.86 -80Z"),
            new(WeatherInk.Snow, "F1 M499.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z"),
            new(WeatherInk.Snow, "F1 M739.86 -210q-16.86 0 -28.36 -11.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36t-28.5 11.5Z"),
            new(WeatherInk.Snow, "F1 M619.86 -80Q603 -80 591.5 -91.64t-11.5 -28.5q0 -16.86 11.64 -28.36t28.5 -11.5q16.86 0 28.36 11.64t11.5 28.5q0 16.86 -11.64 28.36T619.86 -80Z")
        ],
        [WeatherIconKind.Hail] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Snow, "F1 M542 -84l-31 31q-5 5 -11 5t-11 -5l-31 -31q-5 -5 -5 -11t5 -11l31 -31q5 -5 11 -5t11 5l31 31q5 5 5 11t-5 11Z"),
            new(WeatherInk.Snow, "F1 M345 -120q-8 -8 -8 -17.5t8 -17.5l76 -76q8 -8 17.5 -8t17.5 8q8 8 8 17.5t-8 17.5l-77 77q-8 8 -17 7.5t-17 -8.5Z"),
            new(WeatherInk.Snow, "F1 M662 -204l-31 31q-5 5 -11 5t-11 -5l-31 -31q-5 -5 -5 -11t5 -11l31 -31q5 -5 11 -5t11 5l31 31q5 5 5 11t-5 11Z"),
            new(WeatherInk.Snow, "F1 M302 -204l-31 31q-5 5 -11 5t-11 -5l-31 -31q-5 -5 -5 -11t5 -11l31 -31q5 -5 11 -5t11 5l31 31q5 5 5 11t-5 11Z")
        ],
        [WeatherIconKind.Fog] =
        [
            new(WeatherInk.Cloud, "F1 M290 -340q-87 0 -148.5 -61.5T80 -550q0 -79 56.5 -141T277 -759q32 -56 84.5 -88.5T480 -880q91 0 152.5 57.5T708 -680q79 4 125.5 53.5T880 -510q0 70 -49.5 120T710 -340H290Z"),
            new(WeatherInk.Mist, "F1 M720 -205q-14 0 -24.5 -10.5T685 -240q0 -14 10.5 -24.5T720 -275q14 0 24.5 10.5T755 -240q0 14 -10.5 24.5T720 -205Z"),
            new(WeatherInk.Mist, "F1 M280 -80q-14 0 -24.5 -10.5T245 -115q0 -14 10.5 -24.5T280 -150q14 0 24.5 10.5T315 -115q0 14 -10.5 24.5T280 -80Z"),
            new(WeatherInk.Mist, "F1 M240 -205q-14 0 -24.5 -10.5T205 -240q0 -14 10.5 -24.5T240 -275h360q14 0 24.5 10.5T635 -240q0 14 -10.5 24.5T600 -205H240Z"),
            new(WeatherInk.Mist, "F1 M400 -80q-14 0 -24.5 -10.5T365 -115q0 -14 10.5 -24.5T400 -150h280q14 0 24.5 10.5T715 -115q0 14 -10.5 24.5T680 -80H400Z")
        ],
        [WeatherIconKind.Haze] =
        [
            new(WeatherInk.Mist, "F1 M160 -210q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h400q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Mist, "F1 M720 -210q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h80q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-80Z"),
            new(WeatherInk.Mist, "F1 M160 -370q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h80q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-80Z"),
            new(WeatherInk.Mist, "F1 M400 -370q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h400q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H400Z"),
            new(WeatherInk.Mist, "F1 M160 -530q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h440q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Mist, "F1 M760 -530q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h40q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-40Z"),
            new(WeatherInk.Mist, "F1 M160 -690q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h200q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Mist, "F1 M520 -690q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h280q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H520Z")
        ],
        [WeatherIconKind.Dust] =
        [
            new(WeatherInk.Dust, "F1 M160 -210q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h400q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Dust, "F1 M720 -210q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h80q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-80Z"),
            new(WeatherInk.Dust, "F1 M160 -370q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h80q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-80Z"),
            new(WeatherInk.Dust, "F1 M400 -370q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h400q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H400Z"),
            new(WeatherInk.Dust, "F1 M160 -530q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h440q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Dust, "F1 M760 -530q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h40q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5h-40Z"),
            new(WeatherInk.Dust, "F1 M160 -690q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h200q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H160Z"),
            new(WeatherInk.Dust, "F1 M520 -690q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32q8.62 -8.5 21.37 -8.5h280q12.75 0 21.38 8.68q8.62 8.67 8.62 21.5q0 12.82 -8.62 21.32q-8.63 8.5 -21.38 8.5H520Z")
        ],
        [WeatherIconKind.Wind] =
        [
            new(WeatherInk.Cloud, "F1 M461 -160q-38 0 -69 -22t-41 -59q-3 -13 6.5 -23t23.5 -10q10.64 0 18.82 7.5T413 -248q6 14 19.73 21t28.27 7q22.95 0 38.48 -15.54Q515 -251.07 515 -274.04q0 -22.96 -15.52 -38.46Q483.95 -328 461 -328H110q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32Q97.25 -388 110 -388h351q47.5 0 80.75 33.25T575 -274q0 47.5 -33.25 80.75T461 -160Z"),
            new(WeatherInk.Cloud, "F1 M110 -568q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32Q97.25 -628 110 -628h513q31.67 0 53.83 -22.24q22.17 -22.23 22.17 -54Q699 -736 676.83 -758q-22.16 -22 -53.83 -22q-23 0 -42 12t-26 33q-4 11 -12.5 19t-19.5 8q-13.78 0 -22.39 -9.5Q492 -727 495 -740q11 -45 46.5 -72.5T623 -840q57 0 96.5 39.5T759 -704q0 57 -39.5 96.5T623 -568H110Z"),
            new(WeatherInk.Cloud, "F1 M780 -247q-13 2 -22.5 -6.5T748 -276q0 -11 8 -19.5t19 -12.5q22 -7 33.5 -26t11.5 -42q0 -30 -21 -51t-51 -21H110q-12.75 0 -21.37 -8.68q-8.63 -8.67 -8.63 -21.5q0 -12.82 8.63 -21.32Q97.25 -508 110 -508h638q54.69 0 93.34 38.66Q880 -430.69 880 -376q0 47 -27.5 83T780 -247Z")
        ],
    };

    // The symbols are drawn on a 960 unit grid from y = -960 to 0. Each icon is moved so that the middle of all its shapes lies at
    // the middle of the grid: an icon whose shapes sit high (a cloud with rain under it) still meets the middle line of its row.
    private static readonly ConcurrentDictionary<WeatherIconKind, (WeatherInk Ink, Geometry Shape)[]> Shapes = new();

    private static (WeatherInk Ink, Geometry Shape)[] Build(WeatherIconKind kind)
    {
        var parsed = Data[kind].Select(part => (part.Ink, Shape: Geometry.Parse(part.Data), part.X, Y: part.Y + 960)).ToArray();
        var bounds = Rect.Empty;
        foreach (var (_, shape, x, y) in parsed) { var b = shape.Bounds; b.Offset(x, y); bounds.Union(b); }
        double dx = 480 - (bounds.Left + bounds.Right) / 2, dy = 480 - (bounds.Top + bounds.Bottom) / 2;
        return parsed.Select(part =>
        {
            var geometry = part.Shape.Clone();
            var translate = new TranslateTransform(part.X + dx, part.Y + dy);
            translate.Freeze();
            geometry.Transform = translate;
            geometry.Freeze();
            return (part.Ink, (Geometry)geometry);
        }).ToArray();
    }

    public static IReadOnlyList<(WeatherInk Ink, Geometry Shape)> Parts(WeatherIconKind kind) => Shapes.GetOrAdd(kind, Build);

    // The icon for a WMO code (WeatherCodes) by day or night. Rain and snow show their amount in one, two or three drops (one,
    // three or five flakes); at night they keep the same icon.
    public static WeatherIconKind For(int? code, bool day) => code switch
    {
        0 => day ? WeatherIconKind.Sunny : WeatherIconKind.Moon,
        1 or 2 => day ? WeatherIconKind.PartlyCloudyDay : WeatherIconKind.PartlyCloudyNight,
        3 or null => WeatherIconKind.Cloudy,
        5 => WeatherIconKind.Haze,
        6 or 7 or 9 or 34 => WeatherIconKind.Dust,
        18 => WeatherIconKind.Wind,
        10 or 45 or 47 or 48 => WeatherIconKind.Fog,
        51 or 53 or 55 or 56 or 57 or 61 or 66 or 80 => WeatherIconKind.RainLight,
        63 or 67 or 81 => WeatherIconKind.Rain,
        65 or 82 => WeatherIconKind.RainHeavy,
        68 or 69 => WeatherIconKind.Sleet,
        71 or 77 or 85 => WeatherIconKind.SnowLight,
        73 => WeatherIconKind.Snow,
        38 or 75 or 86 => WeatherIconKind.SnowHeavy,
        95 or 97 => WeatherIconKind.Thunderstorm,
        96 or 99 => WeatherIconKind.Hail,
        _ => WeatherIconKind.Cloudy
    };

    // 24x24 stroked hazard icons (Lucide-style geometry) for weather warning chips, rows, and reader headers.
    internal static string WarningGlyph(WarningIconFamily family) => family switch
    {
        WarningIconFamily.Wind => "M17.7 7.7a2.5 2.5 0 1 1 1.8 4.3H2 M9.6 4.6A2 2 0 1 1 11 8H2 M12.6 19.4A2 2 0 1 0 14 16H2",
        WarningIconFamily.Rain => "M4 14.9A7 7 0 1 1 15.7 8h1.8a4.5 4.5 0 0 1 2.5 8.2 M8 19v2 M12 17v4 M16 19v2",
        WarningIconFamily.Thunder => "M13 2 3 14h9l-1 8 10-12h-9l1-8z",
        WarningIconFamily.Cold => "M12 2v20 M2 12h20 M4.9 4.9l14.2 14.2 M19.1 4.9 4.9 19.1",
        WarningIconFamily.Heat => "M14 14.8V5a2 2 0 0 0-4 0v9.8a4 4 0 1 0 4 0z",
        WarningIconFamily.FogDust => "M3 8h14 M5 12h16 M3 16h12 M19 8h2 M17 16h4",
        _ => "m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3M12 9v4M12 17h.01"
    };
}

// One weather icon, its parts in their colors, its shapes' middle at the middle of its box: the 960 unit drawing scaled to the box's
// smaller side.
internal sealed class WeatherIcon : FrameworkElement
{
    private readonly IReadOnlyList<(WeatherInk Ink, Geometry Shape)> _parts;
    private readonly WeatherInks _inks;
    private double _lastW, _lastH;
    private MatrixTransform? _transform;

    public WeatherIcon(WeatherIconKind kind, WeatherInks inks, double size)
    {
        _parts = WeatherIcons.Parts(kind);
        _inks = inks;
        Width = Height = size;
        IsHitTestVisible = false;
        // Drawn at its exact place, not moved to a whole pixel: its middle meets the middle of the text beside it.
        UseLayoutRounding = false;
        SnapsToDevicePixels = false;
    }

    protected override void OnRender(DrawingContext context)
    {
        double side = Math.Min(ActualWidth, ActualHeight);
        if (side <= 0) return;
        if (_transform is null || _lastW != ActualWidth || _lastH != ActualHeight)
        {
            _lastW = ActualWidth;
            _lastH = ActualHeight;
            double scale = side / 960;
            _transform = new MatrixTransform(new Matrix(scale, 0, 0, scale, (ActualWidth - side) / 2, (ActualHeight - side) / 2));
            _transform.Freeze();
        }
        context.PushTransform(_transform);
        foreach (var (ink, shape) in _parts) context.DrawGeometry(_inks[ink], null, shape);
        context.Pop();
    }
}
