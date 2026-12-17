namespace BrimDeck.Core.Notices;

// The rebound ("回弹") of a notice on the island, in two parts (NoticeSpring): the island's width sets off for the new width at
// once and quickly, goes past it and slows to a stop at its farthest point (an ease-out); then it comes back to the width, as
// quickly (an ease in and out over LandSeconds). A change that comes while it moves carries its speed on. How far it goes past
// is a share of the distance, capped. Played by a damped spring held to such an overshoot, it crept for a long time towards
// its farthest point and came back as slowly: the rebound read as no rebound at all.
public static class NoticeRebound
{
    // Entering: to the notice's width and past it.
    public const double EnterSeconds = 0.26;
    // Leaving: back to the island's own width and past it.
    public const double ReturnSeconds = 0.26;
    // A notice updated in place: to its new width and past it.
    public const double GlideSeconds = 0.22;
    // From the farthest point back to the width.
    public const double LandSeconds = 0.13;
    // How far past its width it goes, as a share of the distance it moves (under the caps below).
    public const double OvershootShare = 0.08;

    // A notice that stays plays again now and then: the island's ends spring out and back a few times, less each time, while its
    // middle and its words stay where they are; PulseDip at most, over PulseSeconds. Moved sideways as a whole, the island and its
    // words shook, stiffly.
    public const double PulseSeconds = 0.55;
    public const double PulseDip = 8.0;
    private const double PulseHz = 4, PulseDamping = 0.22;
    private static readonly double PulsePeak = FindPulsePeak();

    // How far the ends are out at t seconds into the pulse, as a share of PulseDip (out is positive): a lightly damped spring set
    // off outwards, eased to rest at PulseSeconds.
    public static double PulseAt(double t)
    {
        if (!(t > 0) || t >= PulseSeconds) return 0;
        return RawPulse(t) / PulsePeak;
    }

    private static double RawPulse(double t)
    {
        double w = 2 * Math.PI * PulseHz, wd = w * Math.Sqrt(1 - PulseDamping * PulseDamping), u = t / PulseSeconds;
        return Math.Exp(-PulseDamping * w * t) * Math.Sin(wd * t) * (1 - u * u * u);
    }

    private static double FindPulsePeak()
    {
        double most = 0;
        for (double t = 0; t < PulseSeconds; t += 1 / 2000.0) most = Math.Max(most, RawPulse(t));
        return most;
    }

    public const double GlowDelay = 0.12;
    // The words fade in as the island sets off, in its middle, where they stay: the island's ends never come in as far as them
    // (the overshoot, half of it at each end, is within the room the content leaves at its ends). Held back until the island
    // had landed, they came late. An island narrower than the words holds them back until it is wide enough to show them whole.
    public const double ContentFadeInStart = 0.06;
    public const double ContentFadeInDuration = 0.17;
    public const double ExitFadeSeconds = 0.14;

    // The farthest past its width the island goes, in DIPs at a scale of 1, both ends together.
    public const double MaxEnterOvershootDip = 28.0;
    public const double MaxReturnOvershootDip = 22.0;
    public const double MaxUpdateOvershootDip = 16.0;
    // The widest the spring may reach over the notice's width, which the window leaves room for.
    public const double MaxPeakRoomFactor = 1.12;
    // The widest a notice grows, as a share of the monitor's width.
    public const double MostOfScreen = 0.75;

    public static double TargetWidth(double contentWidth, double minWidth, double maxWidth, double restWidth)
        => maxWidth < minWidth ? Math.Max(1, restWidth) : Math.Clamp(contentWidth, minWidth, maxWidth);

    // inward: the farthest it may go inside a narrower width (both ends together), so that its ends keep clear of the words.
    public static NoticeSpring Enter(double from, double to, double velocity, double scale, double inward = double.PositiveInfinity)
        => Spring(from, to, velocity, EnterSeconds, MaxEnterOvershootDip, scale, inward);

    public static NoticeSpring Return(double from, double to, double velocity, double scale)
        => Spring(from, to, velocity, ReturnSeconds, MaxReturnOvershootDip, scale, double.PositiveInfinity);

    public static NoticeSpring Glide(double from, double to, double velocity, double scale, double inward = double.PositiveInfinity)
        => Spring(from, to, velocity, GlideSeconds, MaxUpdateOvershootDip, scale, inward);

    public static NoticeSpring Spring(double from, double to, double velocity, double seconds, double maxOverDip, double scale, double inward)
    {
        double s = Math.Max(0.5, scale), over = Math.Min(maxOverDip * s, OvershootShare * Math.Abs(to - from));
        if (to < from) over = Math.Min(over, Math.Max(0, inward));
        over = Math.Max(0, over);
        // Set off faster than the ease would start (three times its mean speed), it gets there sooner, keeping the speed it has.
        double reach = Math.Abs(to - from) + over;
        if (reach > 0 && velocity * Math.Sign(to - from) > 3 * reach / seconds)
            seconds = Math.Max(.08, 3 * reach / Math.Abs(velocity));
        return new NoticeSpring(from, to, velocity, seconds, over);
    }
}

// The width carried from From to To: it reaches To plus Over (past it, the way it moves) after Out seconds, on a cubic that
// starts at the speed it had (Velocity, DIPs a second; at rest, the ease-out cubic's, three times its mean) and stands still at
// the end; then it comes back to To on a sine ease in and out over NoticeRebound.LandSeconds, landing on it at Lands. Its speed
// never jumps.
public readonly record struct NoticeSpring(double From, double To, double Velocity, double Out, double Over)
{
    private const double Step = 1 / 960.0;
    private double Direction => Math.Sign(To - From);
    private double Peak => To + Direction * Over;
    public double Turn => Direction == 0 && Velocity == 0 ? 0 : Out;
    public double Lands => Turn + (Over > 0 ? NoticeRebound.LandSeconds : 0);

    // The width and its speed t seconds in.
    public (double Width, double Speed) At(double t)
    {
        if (t <= 0) return (From, Velocity);
        if (t < Turn)
        {
            double p = t / Out, span = Peak - From;
            if (span == 0) return (From, 0);
            // The cubic from 0 to 1 that starts at the speed k and ends still: k = 3 is the ease-out; above 3 it would go past 1.
            double k = Math.Min(3, Velocity == 0 ? 3 : Velocity * Out / span), b = 3 - 2 * k, c = k - 2;
            double ease = p * (k + p * (b + p * c)), speed = k + p * (2 * b + 3 * c * p);
            return (From + span * ease, span * speed / Out);
        }
        double u = (t - Turn) / NoticeRebound.LandSeconds;
        if (Over <= 0 || u >= 1) return (To, 0);
        double back = Peak - To;
        return (To + back * (1 + Math.Cos(Math.PI * u)) / 2, -back * Math.PI / (2 * NoticeRebound.LandSeconds) * Math.Sin(Math.PI * u));
    }

    // How far it goes past To.
    public double Overshoot() => Over;

    // When it first reaches width on its way (0 if it starts there or past it).
    public double Reaches(double width)
    {
        double way = Math.Sign(Peak - From);
        if (way == 0 || way * (width - From) <= 0) return 0;
        if (way * (Peak - width) < 0) return Lands;
        double span = Peak - From;
        if (span == 0 || Turn <= 0) return 0;
        // On [0, Turn], At(t) is cubic ease(p) = p*(k + p*(b + p*c)), with derivative (p-1)*(3c*p - k).
        // If there is an interior extremum p* in (0, 1), the curve moves monotonically on [0, p*] and [p*, 1].
        double k = Math.Min(3, Velocity == 0 ? 3 : Velocity * Out / span), c = k - 2;
        double pStar = Math.Abs(c) > 1e-12 ? k / (3 * c) : -1;
        double lo = 0, hi = Turn;
        if (pStar > 0 && pStar < 1)
        {
            double tStar = pStar * Out;
            if (way * (At(tStar).Width - width) >= 0) hi = tStar;
            else lo = tStar;
        }
        for (int i = 0; i < 20; i++)
        {
            double mid = (lo + hi) * 0.5;
            if (way * (At(mid).Width - width) >= 0) hi = mid;
            else lo = mid;
        }
        return hi;
    }

    // The widest and the narrowest it goes (exact closed-form extrema of the two-part curve).
    public (double Least, double Most) Range()
    {
        double least = Math.Min(From, Math.Min(To, Peak)), most = Math.Max(From, Math.Max(To, Peak));
        double span = Peak - From;
        if (span != 0 && Turn > 0)
        {
            double k = Math.Min(3, Velocity == 0 ? 3 : Velocity * Out / span), c = k - 2;
            if (Math.Abs(c) > 1e-12)
            {
                double p = k / (3 * c);
                if (p > 0 && p < 1)
                {
                    double x = At(p * Out).Width;
                    if (x < least) least = x;
                    if (x > most) most = x;
                }
            }
        }
        return (least, most);
    }
}
