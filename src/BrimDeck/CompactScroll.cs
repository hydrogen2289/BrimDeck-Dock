using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BrimDeck.Core;

namespace BrimDeck;

// A fixed part of the collapsed row shown in less room than it takes (the notices' part, the devices' batteries), on a surface
// with a width of its own: the part keeps its whole width and glides through the window the row gives it, as the collapsed
// title does (MarqueeCycle): it rests at its start, glides to its end at MusicMarquee.Speed, rests there and starts again, for
// the memory mode's laps (MemoryPlan.ScrollLaps), and then rests at its start until the row builds it anew with other content. The edge it passes under
// fades (MusicMarquee.Edge, scaled with the row) while there is more of the part beyond it. Without animations, or once the laps
// are done, it rests at its start, its end cut at the window's right edge under the fade.
// The rests are waited out on a timer, and the part moves only while it glides, on the shared row clock (RowFrames, at the
// mode's MemoryPlan.GlideFrames), so a resting part draws no frames. A WPF animation clock for the glide made the layered windows compose at the display's
// refresh rate (2026-12-08).
internal sealed class CompactScroll : Canvas, IRowLayerMask
{
    private readonly FrameworkElement _part;
    private readonly TranslateTransform _shift = new();
    private readonly GradientStop _left = new(Colors.White, 0), _right = new(Colors.White, 1);
    private readonly MarqueeCycle _cycle;
    private readonly bool _animates;
    private PromptTimer? _rest;
    private int _laps;
    private bool _gliding, _atEnd, _done;
    // When the glide under way started (Eased.Now).
    private double _glideFrom;

    // Raised once the laps are done, so that a row built again with the same content rests at once (rested).
    public event Action? Finished;

    // part: laid out at width (its whole width) and height; window: the room the row gives it. edge: the fade's width.
    public CompactScroll(FrameworkElement part, double width, double height, double window, double edge, bool animates, bool rested)
    {
        _part = part;
        Width = Math.Max(0, window); Height = height;
        ClipToBounds = true;
        part.Width = width; part.Height = height;
        part.HorizontalAlignment = HorizontalAlignment.Left; part.VerticalAlignment = VerticalAlignment.Top;
        part.RenderTransform = _shift;
        Children.Add(part);
        double overflow = Math.Max(0, width - Width), fade = Math.Min(edge, Width / 3);
        _cycle = new MarqueeCycle(overflow, MusicMarquee.Speed, fade, Width > 0 ? fade / Width : 0);
        _animates = animates;
        _done = rested || !animates || overflow <= 0;
        if (overflow > 0)
        {
            // The fade's stops in the window's own width, so they stay at its edges while the part glides under them.
            OpacityMask = new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop(Colors.Transparent, 0), _left, _right, new GradientStop(Colors.Transparent, 1)
            }, new Point(0, 0), new Point(Width, 0)) { MappingMode = BrushMappingMode.Absolute };
            // The masked content is composited from a layer the size of what is drawn, whose resampled edge rows would smear the
            // top and bottom of a ring standing at the layer's edge; a transparent background extends the layer to the whole box
            // (as QuotaCarousel's does).
            Background = Brushes.Transparent;
            Rest(atEnd: false);
        }
        Loaded += (_, _) => Run();
        Unloaded += (_, _) => Halt();
        IsVisibleChanged += (_, _) => { if (IsVisible) Run(); else Halt(); };
    }

    // The fade at the start of a rest: none at the left edge before the part moves, none at the right once its end is in view.
    private void Rest(bool atEnd)
    {
        _atEnd = atEnd;
        _shift.X = atEnd ? -_cycle.Overflow : 0;
        _left.Offset = atEnd ? _cycle.EdgeStop : 0;
        _right.Offset = atEnd ? 1 : 1 - _cycle.EdgeStop;
    }

    private void Run()
    {
        if (_done || _gliding || !IsLoaded || !IsVisible) return;
        _rest ??= new PromptTimer(Dispatcher, Turn) { Interval = TimeSpan.FromSeconds(MarqueeCycle.Rest) };
        if (!_rest.IsEnabled) _rest.Start();
    }

    private void Halt()
    {
        _rest?.Stop();
        if (_gliding) { _gliding = false; RowFrames.Stop(this); Rest(atEnd: false); }
        else if (_atEnd) Rest(atEnd: false);
    }

    // A rest is over: from the start the part glides to its end; from the end it goes back to its start for the next lap, or,
    // with the laps done, stays there.
    private void Turn()
    {
        _rest?.Stop();
        if (!IsVisible) return;
        if (_atEnd)
        {
            Rest(atEnd: false);
            if (++_laps >= RowFrames.Plan.ScrollLaps) { _done = true; Finished?.Invoke(); return; }
            _rest!.Start();
            return;
        }
        _gliding = true; _glideFrom = Eased.Now;
        RowFrames.Start(this, Glide, static plan => plan.GlideFrames);
    }

    // A frame of the glide, which ends in the rest at the end.
    private bool Glide(double now)
    {
        if (!_gliding) return false;
        double at = MarqueeCycle.Rest + now - _glideFrom;
        if (at >= _cycle.GlideEnd)
        {
            _gliding = false;
            Rest(atEnd: true);
            _rest?.Start();
            return false;
        }
        _shift.X = _cycle.Shift(at);
        _left.Offset = _cycle.Left(at);
        _right.Offset = _cycle.Right(at);
        return true;
    }

    // The fade leaves what lies between its two inner stops as it is, while the part rests (RowLayer).
    bool IRowLayerMask.Clear(Rect box) => !_gliding && box.Left >= _left.Offset * Width - .01 && box.Right <= _right.Offset * Width + .01;

    // Whether the part needs more room than the window has, and so glides (or is cut) at all.
    public bool Overflows => _cycle.Overflow > 0;
    public bool Animates => _animates;
}
