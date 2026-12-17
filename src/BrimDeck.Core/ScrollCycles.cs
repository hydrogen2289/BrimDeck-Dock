namespace BrimDeck.Core;

// The cycles of the collapsed row's scrolling regions as plain functions of the time within them (seconds from the cycle's
// start). The window waits out their rests on a timer and steps the moves on the shared row clock (RowFrames): a cycle that
// repeated forever on one animation clock kept WPF composing at the display's refresh rate through every rest too, for as long
// as a song played or the rings overflowed, and so did its discrete keyframes with animations off.

// A stretch of a cycle: whether its values move in it, and when it starts and ends.
public readonly record struct CycleStretch(bool Moving, double Start, double End);

// The quota rings and the system readings (GlideCarousel): rest at the start for StartHold, glide by Travel on the (.4, 0, .6, 1)
// spline at Speed DIP a second, rest at the end for EndHold, then fade out over Fade, jump back to the start and fade in over
// Fade. Without animations (Discrete) the strip jumps through stops covering the whole travel (by Step when given, else start
// and end) and back, with no fade.
public readonly record struct GlideCycle(double Travel, bool Discrete = false, double Step = 0)
{
    public const double StartHold = 2.5, EndHold = 2, Speed = 12, Fade = .25;
    public const double CurveX1 = .4, CurveY1 = 0, CurveX2 = .6, CurveY2 = 1;

    private bool MultiStop => Discrete && Step > 0 && Travel > Step;
    public int DiscreteStops => MultiStop ? (int)Math.Ceiling(Travel / Step) + 1 : 2;

    public double GlideEnd => StartHold + Travel / Speed;
    public double ResetStart => GlideEnd + EndHold;
    public double Period => MultiStop ? StartHold + (DiscreteStops - 1) * EndHold : ResetStart + (Discrete ? 0 : 2 * Fade);

    // A time in seconds from any start, within one cycle.
    public double Wrap(double seconds) => Period > 0 && double.IsFinite(seconds) ? (seconds % Period + Period) % Period : 0;

    // The strip's shift (0 at the start, -Travel at the end) and its opacity at a time within the cycle.
    public double Shift(double at)
    {
        if (MultiStop)
        {
            if (at < StartHold) return 0;
            int stops = DiscreteStops;
            int index = Math.Min(stops - 1, 1 + (int)((at - StartHold) / EndHold));
            return index >= stops - 1 ? -Travel : -index * Step;
        }
        return at < StartHold ? 0
            : at < GlideEnd ? Discrete ? 0 : -Travel * Curves.Bezier(CurveX1, CurveY1, CurveX2, CurveY2, (at - StartHold) / (GlideEnd - StartHold))
            : at < ResetStart + (Discrete ? 0 : Fade) ? -Travel : 0;
    }
    public double Opacity(double at) => Discrete || at < ResetStart ? 1
        : at < ResetStart + Fade ? 1 - (at - ResetStart) / Fade : Math.Min(1, (at - ResetStart - Fade) / Fade);

    public CycleStretch StretchAt(double at)
    {
        if (MultiStop)
        {
            if (at < StartHold) return new(false, 0, StartHold);
            int stops = DiscreteStops;
            int index = Math.Min(stops - 1, 1 + (int)((at - StartHold) / EndHold));
            double start = StartHold + (index - 1) * EndHold;
            double end = index >= stops - 1 ? Period : start + EndHold;
            return new(false, start, end);
        }
        if (Discrete) return at < GlideEnd ? new(false, 0, GlideEnd) : new(false, GlideEnd, Period);
        return at < StartHold ? new(false, 0, StartHold) : at < GlideEnd ? new(true, StartHold, GlideEnd)
            : at < ResetStart ? new(false, GlideEnd, ResetStart) : new(true, ResetStart, Period);
    }
}

// The scrolling title or lyric (MusicMarquee): rest for Rest, glide by Overflow at Speed DIP a second, rest again, then start
// over at once. Each edge fade grows or shrinks over the first or last EdgeWidth of travel (to EdgeStop, the fade's share of the
// region), so it follows how much of the text is hidden on that side.
// The collapsed row's title scrolls a number of whole cycles (laps, MemoryPlan.ScrollLaps) and then rests at its start (Done,
// Played): a song plays for minutes, and the glide's frames were most of what the row cost while it played. A new title, or the
// pointer coming over the island, lets it scroll again.
public readonly record struct MarqueeCycle(double Overflow, double Speed, double EdgeWidth, double EdgeStop)
{
    public const double Rest = 1.5;

    // Whether the cycle has run its laps after played seconds in all (not wrapped), and where it then stands within one cycle:
    // at the start of its first rest once the laps are done.
    public bool Done(double played, int laps) => Period > 0 && double.IsFinite(played) && played >= Math.Max(1, laps) * Period - 1e-9;
    public double Played(double played, int laps) => Done(played, laps) ? 0 : Wrap(played);

    public double Travel => Overflow / Speed;
    public double Ramp => Math.Min(Travel, EdgeWidth / Speed);
    public double GlideEnd => Rest + Travel;
    public double Period => 2 * Rest + Travel;

    public double Wrap(double seconds) => Period > 0 && double.IsFinite(seconds) ? (seconds % Period + Period) % Period : 0;

    // The text's shift, the left and right fade stops and the fade brush's counter-shift at a time within the cycle.
    public double Shift(double at) => at < Rest ? 0 : at < GlideEnd ? -Overflow * ((at - Rest) / Travel) : -Overflow;
    public double Unshift(double at) => at < Rest ? 0 : at < GlideEnd ? Overflow * ((at - Rest) / Travel) : Overflow;
    public double Left(double at) => at < Rest ? 0 : at < Rest + Ramp ? EdgeStop * ((at - Rest) / Ramp) : EdgeStop;
    public double Right(double at) => at < GlideEnd - Ramp ? 1 - EdgeStop : at < GlideEnd ? 1 - EdgeStop + EdgeStop * ((at - (GlideEnd - Ramp)) / Ramp) : 1;

    public CycleStretch StretchAt(double at) => at < Rest ? new(false, 0, Rest) : at < GlideEnd ? new(true, Rest, GlideEnd) : new(false, GlideEnd, Period);
}
