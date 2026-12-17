using BrimDeck.Core;

internal static class PanelMotionTests
{
    public static void Run(Action<string, bool> check)
    {
        var turn = new MoveTurn();
        turn.Started(1000, 360, opening: true, 480, 300);
        check("Closing during an opening reverses only the remaining distance; after finishing it uses a full transition",
            turn.Turns(1150, false) && Math.Abs(turn.Share(1150, false, 340, 168, 200, 36) - .5) < 1e-9
            && !turn.Turns(1400, false) && turn.Share(1400, false, 480, 300, 200, 36) == 1);
        turn.Started(2000, 360, opening: false, 200, 36);
        bool carried = turn.Carried(2100, false, 360) is > 0 and < 360 && turn.Carried(2400, false, 360) == 0;
        turn.Started(3000, 0, opening: true, 480, 300);
        check("Relayout during a close carries on, and disabled animation leaves nothing to reverse", carried && !turn.Turns(3000, false));

        var popup = new PopupPicture();
        bool takeBeforeEntrance = popup.Changed();
        bool takeAfterEntrance = popup.Enter();
        check("A popup refresh requested during entrance is delivered once it opens",
            !takeBeforeEntrance && takeAfterEntrance && !popup.Enter() && popup.Changed());

        var hover = new Eased(0, Eased.Hover);
        hover.Set(1, true, 100, Eased.Hover);
        double halfway = 100 + Eased.Hover / 2;
        double current = hover.At(halfway);
        hover.Set(0, true, halfway, Eased.HoverOut);
        check("A hover reversed mid-transition continues from the visible value and settles",
            current is > 0 and < 1 && Math.Abs(hover.At(halfway) - current) < 1e-9 && hover.At(halfway + 1) == 0);

        check("The startup dot settles at rest and the shutdown dot sinks below its start",
            DotMotion.Boot(0).Opacity == 0 && DotMotion.Boot(DotMotion.BootLength) == DotPose.Rest
            && DotMotion.MergeAt(1).Depth > DotMotion.MergeAt(0).Depth);

        // Regression (2b6c542a): off-center 175% opening used to jitter horizontally on fractional DPI.
        const double scale = 1.75, fromWidth = 238.4, page = 777.7;
        double from = 500 - fromWidth / 2, to = 500 - 41.2 - page / 2;
        double? previous = null;
        int direction = 0, reversals = 0;
        for (int frame = 0; frame <= 60; frame++)
        {
            double progress = Curves.Bounce(frame / 60d);
            double left = SurfaceSnap.Left(from, to, fromWidth, page, progress, scale, page);
            double width = SurfaceSnap.Width(fromWidth, page, progress, scale, page);
            double position = Math.Round(left * scale) + Math.Round((Math.Round(width * scale) - Math.Round(page * scale)) / 2);
            if (previous is double last && position != last)
            {
                int next = Math.Sign(position - last);
                if (direction != 0 && next != direction) reversals++;
                direction = next;
            }
            previous = position;
        }
        check("An off-center opening on a fractional display does not shake the page back and forth", reversals <= 1);

        // Regression (7578b243): a lyric width change used to leave the collapsed row half a pixel off center.
        const double oldPixels = 303, newPixels = 312, rowPixels = newPixels - 58;
        bool centered = true;
        for (int frame = 5; frame <= 18; frame++)
        {
            double progress = Curves.Bezier(.45, 0, .25, 1, frame / 18d);
            double width = SurfaceSnap.Width(oldPixels / scale, newPixels / scale, progress, scale, rowPixels / scale);
            double pixels = Math.Round(width * scale);
            centered &= Math.Round((pixels - rowPixels) / 2) * 2 + rowPixels == pixels;
        }
        check("A lyric line stays centered while resizing, and unusable scale preserves starting geometry",
            centered && SurfaceSnap.Width(100, 200, .5, 0, 200) == 100 && SurfaceSnap.Left(10, 20, 100, 200, .5, double.NaN, 200) == 10);

        // Touch press, motion conditions (app/high-contrast), glyph growth recency and NaN stretch guard.
        check("A touch press shows feedback without leaving a mouse hover",
            !PressFeedback.Hovers(true, true) && PressFeedback.FillShown(0, true) == 1 && PressFeedback.Hovers(true, false));
        check("Motion and scrolling follow the app's setting and high contrast, not Windows' animation effects",
            MotionConditions.Allowed(true, false) && !MotionConditions.Allowed(false, false) && !MotionConditions.Allowed(true, true)
            && MotionConditions.Scrolls(true) && !MotionConditions.Scrolls(false));
        const long now = 1_000_000;
        check("Only a recent click animates a changed glyph, and a missing width cannot start a stretch",
            GlyphGrowth.Grows(now - 1, now) && !GlyphGrowth.Grows(null, now) && !GlyphGrowth.Grows(now + 5, now)
            && StretchGlide.From(double.NaN, 40) is null);
    }
}
