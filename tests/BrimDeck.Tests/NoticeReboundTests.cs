using BrimDeck.Core.Notices;

// The rebound's widths (NoticeRebound): heads straight for its width, goes past it within a cap, comes back and lands on it at
// a set time, and carries a speed on when it is interrupted.
internal static class NoticeReboundTests
{
    public static void Run(Action<string, bool> check)
    {
        check("Rebound: TargetWidth clamps inside bounds and falls back when max < min",
            Math.Abs(NoticeRebound.TargetWidth(50, 90, 400, 140) - 90) < 1e-6
            && Math.Abs(NoticeRebound.TargetWidth(600, 90, 400, 140) - 400) < 1e-6
            && Math.Abs(NoticeRebound.TargetWidth(250, 90, 400, 140) - 250) < 1e-6
            && Math.Abs(NoticeRebound.TargetWidth(250, 200, 150, 140) - 140) < 1e-6);

        var grow = NoticeRebound.Enter(300, 600, 0, 1);
        var shrink = NoticeRebound.Enter(600, 300, 0, 1);
        check("Rebound: it heads straight for its width, never the other way first",
            grow.Range().Least >= 300 - 1e-6 && grow.At(1 / 60.0).Width > 300
            && shrink.Range().Most <= 600 + 1e-6 && shrink.At(1 / 60.0).Width < 600);

        check("Rebound: it goes past its width either way and comes back, the same distance growing as narrowing",
            grow.Overshoot() > 5 && Math.Abs(grow.Overshoot() - shrink.Overshoot()) < 1e-6
            && grow.Range().Most > 600 && shrink.Range().Least < 300);

        static bool Lands(NoticeSpring s) => s.At(s.Lands + 1e-9) == (s.To, 0) && s.Lands < .6
            && Math.Abs(s.At(s.Lands - 1 / 165.0).Width - s.To) < .5;
        check("Rebound: every spring lands on its width at a set time, easing into it rather than creeping a pixel at a time",
            Lands(grow) && Lands(shrink) && Lands(NoticeRebound.Return(700, 300, 0, 1.25)) && Lands(NoticeRebound.Glide(300, 420, 0, 1)));

        var wide = NoticeRebound.Enter(300, 1300, 0, 1);
        var back = NoticeRebound.Return(1300, 300, 0, 1);
        check("Rebound: the overshoot stays within its cap",
            wide.Overshoot() <= NoticeRebound.MaxEnterOvershootDip + .5 && back.Overshoot() <= NoticeRebound.MaxReturnOvershootDip + .5
            && wide.Range().Most <= 1300 + NoticeRebound.MaxEnterOvershootDip + .5);

        var kept = NoticeRebound.Enter(600, 300, 0, 1, inward: 10);
        check("Rebound: narrowing, its ends keep clear of the words",
            kept.Overshoot() <= 10 + 1e-9 && kept.Range().Least >= 290 - 1e-6 && NoticeRebound.Enter(300, 600, 0, 1, inward: 10).Overshoot() > 10);

        bool smooth = true;
        for (double t = 1 / 960.0; t < grow.Lands; t += 1 / 960.0)
            if (Math.Abs(grow.At(t).Width - grow.At(t - 1 / 960.0).Width) > 6) smooth = false;
        check("Rebound: it moves on without jumps, and stands still at its farthest point",
            smooth && Math.Abs(grow.At(grow.Turn - 1e-6).Speed) < 1 && Math.Abs(grow.At(grow.Turn + 1e-6).Speed) < 1);

        double reached = grow.Reaches(580);
        check("Rebound: it tells when it first reaches a width on its way",
            reached > 0 && reached < grow.Turn && grow.At(reached).Width >= 580 && grow.At(reached - 1 / 480.0).Width < 580
            && grow.Reaches(250) == 0 && shrink.Reaches(320) > 0);

        var carried = NoticeRebound.Enter(500, 300, -800, 1);
        check("Rebound: a spring that interrupts a moving one carries its speed on",
            carried.Velocity == -800 && carried.Range().Most <= 500 + 1e-6 && Lands(carried));

        var pulse = Enumerable.Range(0, 701).Select(i => NoticeRebound.PulseAt(i / 1000.0)).ToArray();
        check("Rebound: a staying notice's pulse starts and ends at the width, goes out first, reaches its reach and swings back less",
            pulse[0] == 0 && pulse[^1] == 0 && pulse[20] > 0 && Math.Abs(pulse.Max() - 1) < 1e-3
            && pulse.Min() < 0 && pulse.Min() > -.7 && Math.Abs(pulse[^2]) < .05);
    }
}
