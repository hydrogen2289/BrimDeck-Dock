using BrimDeck.Core;

internal static class HorizontalSwipeTests
{
    public static void Run(Action<string, bool> check)
    {
        var start = DateTimeOffset.UtcNow;
        DateTimeOffset At(int ms) => start.AddMilliseconds(ms);

        var swipe = new HorizontalSwipe();
        var tilt = new HorizontalSwipe();
        check("HorizontalSwipe accumulates parts into one swipe, ignores coasting/held tilt, and acts again after quiet",
            swipe.Feed(40, At(0)) == 0 && swipe.Feed(40, At(10)) == 0 && swipe.Feed(40, At(20)) == 1
            && swipe.Feed(200, At(30)) == 0 && swipe.Feed(120, At(300)) == 0
            && swipe.Feed(-120, At(600)) == -1
            && tilt.Feed(120, At(0)) == 1 && tilt.Feed(120, At(100)) == 0 && tilt.Feed(120, At(200)) == 0);

        swipe = new HorizontalSwipe();
        var turnBack = new HorizontalSwipe();
        check("HorizontalSwipe reverses cleanly during coasting and resets count on partial turn-back",
            swipe.Feed(120, At(0)) == 1 && swipe.Feed(60, At(20)) == 0 && swipe.Feed(-30, At(40)) == 0 && swipe.Feed(40, At(60)) == 0
            && swipe.Feed(-60, At(80)) == 0 && swipe.Feed(-60, At(100)) == -1 && swipe.Feed(-80, At(120)) == 0
            && swipe.Feed(70, At(140)) == 0 && swipe.Feed(50, At(160)) == 1
            && turnBack.Feed(100, At(0)) == 0 && turnBack.Feed(-100, At(10)) == 0 && turnBack.Feed(-20, At(20)) == -1);

        swipe = new HorizontalSwipe();
        swipe.Vertical(At(0));
        var mixed = new HorizontalSwipe();
        mixed.Vertical(At(0));
        check("HorizontalSwipe suppresses horizontal motion during vertical scroll and recovers after quiet",
            swipe.Feed(200, At(50)) == 0 && swipe.Feed(200, At(100)) == 0 && swipe.Feed(120, At(400)) == 1
            && mixed.Feed(200, At(50)) == 0 && mixed.Feed(-200, At(100)) == 0 && mixed.Feed(200, At(150)) == 0);

        // Precision touchpad pace: ~7 ms while moving, 15-25 ms while coasting.
        swipe = new HorizontalSwipe();
        int[] fingers = [0, 7, 14, 21, 28, 35], coast = [50, 70, 85, 105, 120, 140];
        check("Precision touchpad suppresses coasting and allows a consecutive same-way swipe during coast",
            fingers.Select(t => swipe.Feed(-150, At(t))).Count(s => s != 0) == 1
            && coast.All(t => swipe.Feed(-60, At(t)) == 0)
            && new[] { 147, 154, 161, 168, 175 }.Select(t => swipe.Feed(-300, At(t))).Where(s => s != 0).SequenceEqual([-1]));

        var spike = new HorizontalSwipe();
        check("Irregular start pace and a single opposite spike mid-swipe do not trigger",
            swipe.Feed(-150, At(187)) == 0 && new[] { 194, 201, 208 }.All(t => swipe.Feed(-150, At(t)) == 0)
            && spike.Feed(-300, At(0)) == -1 && spike.Feed(-150, At(7)) == 0 && spike.Feed(320, At(20)) == 0
            && spike.Feed(-100, At(27)) == 0 && spike.Feed(-300, At(50)) == 0);

        // Straight drag path helper (~4 DIP steps, optional cross-axis wobble).
        static List<(double X, double Y)> Line(double dx, double dy, double wobble = 0)
        {
            int steps = (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy)) / 4);
            return [.. Enumerable.Range(0, steps + 1).Select(i => (dx * i / steps + (dy != 0 && dx == 0 ? wobble * (i % 2) : 0), dy * i / steps + (dx != 0 ? wobble * (i % 2) : 0)))];
        }
        check("MusicGestures recognizes straight and slightly slanted drags and ignores short drags",
            MusicGestures.Direction(Line(30, 0)) == GestureDirection.None
            && MusicGestures.Direction(Line(-60, 0)) == GestureDirection.Left
            && MusicGestures.Direction(Line(80, 0, 1.5)) == GestureDirection.Right
            && MusicGestures.Direction(Line(0, -50)) == GestureDirection.Up
            && MusicGestures.Direction(Line(0, 70, 1.5)) == GestureDirection.Down
            && MusicGestures.Direction(Line(90, 25)) == GestureDirection.Right);

        var scribble = Enumerable.Range(0, 200).Select(i => i / 199.0 * 4 * Math.PI).Select(t => (t * 12 + 35 * Math.Sin(t), 30 * Math.Cos(t) - 30)).ToList();
        var bulge = Enumerable.Range(0, 41).Select(i => (i * 3.0, 40 * Math.Sin(i / 40.0 * Math.PI))).ToList();
        check("MusicGestures rejects diagonal, turn-back, looping scribble, and wide-bulge drags",
            MusicGestures.Direction(Line(60, 50)) == GestureDirection.None
            && MusicGestures.Direction([.. Line(-80, 0), .. Line(80, 0).Select(p => (p.X - 80, p.Y))]) == GestureDirection.None
            && MusicGestures.Direction([.. Line(120, 0), .. Line(-70, 0).Select(p => (p.X + 120, p.Y))]) == GestureDirection.None
            && MusicGestures.Direction(scribble) == GestureDirection.None
            && MusicGestures.Direction(bulge) == GestureDirection.None);

        var settings = new DeckSettings { MusicDragUp = MusicGestureAction.PlayPause };
        check("MusicGestures maps drag actions, detects disabled drags, and sanitizes unknown actions",
            MusicGestures.Drag(settings, GestureDirection.Left) == MusicGestureAction.PreviousTrack
            && MusicGestures.Drag(settings, GestureDirection.Right) == MusicGestureAction.NextTrack
            && MusicGestures.Drag(settings, GestureDirection.Up) == MusicGestureAction.PlayPause
            && MusicGestures.Drag(settings, GestureDirection.Down) == MusicGestureAction.PlayerVolumeDown
            && MusicGestures.AnyDrag(settings)
            && !MusicGestures.AnyDrag(new DeckSettings { MusicDragLeft = MusicGestureAction.None, MusicDragRight = MusicGestureAction.None,
                MusicDragUp = MusicGestureAction.None, MusicDragDown = MusicGestureAction.None })
            && new DeckSettings { MusicSwipeLeft = (MusicGestureAction)99 }.MusicSwipeLeft == MusicGestureAction.None);

        check("MusicGestures finger direction respects standard and reversed scroll",
            MusicGestures.Fingers(1, reversed: false) == GestureDirection.Left && MusicGestures.Fingers(1, reversed: true) == GestureDirection.Right
            && MusicGestures.Fingers(-1, reversed: false) == GestureDirection.Right && MusicGestures.Fingers(-1, reversed: true) == GestureDirection.Left);

        check("MusicGestures volume drag computes sign and clamps level for system and player volume",
            MusicGestures.VolumeSign(GestureDirection.Up, MusicGestureAction.VolumeUp) == -1
            && MusicGestures.VolumeSign(GestureDirection.Right, MusicGestureAction.VolumeDown) == -1
            && MusicGestures.VolumeSign(GestureDirection.Left, MusicGestureAction.NextTrack) == 0
            && MusicGestures.VolumeSign(GestureDirection.Up, MusicGestureAction.PlayerVolumeUp) == -1
            && MusicGestures.VolumeSign(GestureDirection.Right, MusicGestureAction.PlayerVolumeDown) == -1
            && Math.Abs(MusicGestures.VolumeLevel(.5, -1, -40) - .7) < 1e-9 && Math.Abs(MusicGestures.VolumeLevel(.5, -1, 20) - .4) < 1e-9
            && MusicGestures.VolumeLevel(.9, 1, 100) == 1 && MusicGestures.VolumeLevel(.1, -1, 100) == 0);

        check("Player volume actions are distinct from system volume and step in clamped tenths",
            MusicGestures.IsPlayerVolume(MusicGestureAction.PlayerVolumeUp)
            && !MusicGestures.IsSystemVolume(MusicGestureAction.PlayerVolumeDown) && !MusicGestures.IsPlayerVolume(MusicGestureAction.VolumeUp)
            && MusicGestures.IsVolume(MusicGestureAction.PlayerVolumeDown) && MusicGestures.IsVolume(MusicGestureAction.VolumeDown)
            && !MusicGestures.IsVolume(MusicGestureAction.PlayPause)
            && MusicGestures.PlayerVolumeStepped(.5, MusicGestureAction.PlayerVolumeUp) == .6
            && MusicGestures.PlayerVolumeStepped(.5, MusicGestureAction.PlayerVolumeDown) == .4
            && MusicGestures.PlayerVolumeStepped(.95, MusicGestureAction.PlayerVolumeUp) == 1
            && MusicGestures.PlayerVolumeStepped(.04, MusicGestureAction.PlayerVolumeDown) == 0);
    }
}
