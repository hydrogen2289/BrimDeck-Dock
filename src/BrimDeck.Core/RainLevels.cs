namespace BrimDeck.Core;

// The grades of rain for the bars of the next two hours, each from the millimetres that fall in one bar's span (5 or 15 minutes).
// No standard grades spans this short, so the nearest one is scaled to the span, as if the rain kept its rate:
//   - In China, T/CMSA 0013—2019 (China Meteorological Service Association, short-duration rainfall grades), its 10-minute column:
//     light under 0.5 mm, moderate 0.5 to 0.9, heavy 1.0 to 1.9, rainstorm 2.0 to 4.9, heavy rainstorm 5.0 to 15.0, severe
//     rainstorm over 15.0. A five-minute bar takes half of each.
//   - Elsewhere, the American Meteorological Society's rates: light up to 2.5 mm an hour, moderate 2.6 to 7.6, heavy over 7.6.
//     A fifteen-minute bar takes a quarter of each.
// Snow has no such grades.
public static class RainLevels
{
    public sealed record Level(string Name, double From, bool Above);

    private static readonly (string Zh, string En, double Per10)[] China =
        [("小雨", "Light", 0), ("中雨", "Moderate", .5), ("大雨", "Heavy", 1), ("暴雨", "Rainstorm", 2), ("大暴雨", "Heavy rainstorm", 5), ("特大暴雨", "Severe rainstorm", 15)];
    private static readonly (string Zh, string En, double PerHour)[] Elsewhere =
        [("小雨", "Light", 0), ("中雨", "Moderate", 2.5), ("大雨", "Heavy", 7.6)];

    // The grades in order, each from the amount in one span: the highest Chinese grade and the grades elsewhere start above their boundary.
    public static Level[] For(bool china, int spanMinutes) => china
        ? [.. China.Select((level, i) => new Level(Loc.T(level.Zh, level.En), level.Per10 * spanMinutes / 10, i == China.Length - 1))]
        : [.. Elsewhere.Select(level => new Level(Loc.T(level.Zh, level.En), level.PerHour * spanMinutes / 60, true))];

    // The grade an amount above 0 is in.
    public static int Of(Level[] levels, double amount)
    {
        int found = 0;
        for (int i = 1; i < levels.Length; i++)
            if (levels[i].Above ? amount > levels[i].From + 1e-9 : amount >= levels[i].From - 1e-9) found = i;
        return found;
    }
}
