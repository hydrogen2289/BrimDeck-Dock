using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;
using BrimDeck.Core.Notices;
using BrimDeck.Native;

namespace BrimDeck;

// The rebound (NoticeEffect.Rebound and ReboundGlow): the island springs directly to the notice's width (overshooting and
// settling back), and back to its own width when the notice ends.
//
// Performance design (software rendering under Direct3D9Block):
// - A single layout-free DrawingVisual host (_reboundBackdrop) paints shadow, shade, glow, body, and edge light directly
//   from pure-CPU 3-slice bitmaps (ReboundSlices + CompactShadowView). Changing width never triggers WPF Measure/Arrange,
//   never rebuilds IslandBorder Bezier outlines or Pen-widened strokes, and never runs WPF BlurEffect / RenderTargetBitmap.
// - The shade, glow and edge light fade by changing their individual bitmap brushes.
// - The notice's content slot (_reboundContentSlot) and return snapshot (_returnImage) sit directly on _stage at fixed
//   centred coordinates, so BrowserLabel never sees LayoutUpdated or re-rasterizes during width animation; simple rectangular
//   clips are applied only while the island is narrower than the content.
// - Width spring, persistent pulse, backlight glow curve, and content/button/return fades all run inside one unified frame
//   stepper (StepReboundFrame), with zero WPF Storyboard/DoubleAnimationUsingKeyFrames, zero per-frame list allocations,
//   whole-pixel + quantized-opacity deduplication, and a DispatcherTimer for long idle gaps before persistent glow replays.
internal sealed partial class IslandNotice
{
    private readonly ReboundBackdrop _reboundBackdrop = new();
    private readonly Canvas _reboundContentSlot = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Image _returnImage = new() { IsHitTestVisible = false, Opacity = 0, Stretch = Stretch.Fill, Visibility = Visibility.Collapsed, RenderTransformOrigin = new Point(.5, .5) };
    private readonly RectangleGeometry _contentClip = new();
    private readonly RectangleGeometry _returnClip = new();

    private enum ReboundPhase { None, Enter, Glide, Exit }
    private ReboundPhase _reboundPhase;
    private bool _reboundUsed;
    private Rect _restMonitor, _restIsland;
    private double _cx, _currentWidth, _targetWidth, _drawnWidth;
    private int _widthGen, _glowGen;
    private double _sliceDpi = 1;
    private ReboundSlices.Slice3? _shadowSlice;
    private double _shadowDepth;
    private bool _shadowOcclude;
    private double _reboundShadowOpacity = 1;

    private ReboundSlices.Slice3? _sliceShade, _sliceGlow, _sliceEdge;
    private ReboundSlices.BodySlice? _bodySlice;
    private Brush? _reboundPattern;
    private bool _reboundPixelTheme;
    private readonly TranslateTransform _grainShift = new();

    private (IslandForm Form, double H, double Sh, double Tr, double Br, double K, double Dpi, Color Light, Color EdgeColor)? _sliceGlowKey;

    private static readonly IEasingFunction CubicInOutEase = Freeze(new CubicEase { EasingMode = EasingMode.EaseInOut });
    private static readonly IEasingFunction CubicOutEase = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    // Unified frame driver state: spring width, persistent pulse, glow curve/fade, and element opacity fades.
    private NoticeSpring _spring;
    private double _springT, _springEnd;
    private Action? _springDone;
    private bool _springMoving;
    private double _heldSpeed, _heldAt = double.NegativeInfinity;

    private bool _pulsing;
    private double _pulseT;

    private bool _glowPlaying, _glowFadingOut;
    private double _glowDelayRemaining, _glowT;
    private double _shadePeak, _edgePeak;
    private double _shadeOp, _glowOp, _edgeOp;
    private double _fadeShade0, _fadeGlow0, _fadeEdge0, _glowFadeT;
    private DispatcherTimer? _glowDelayTimer;

    private struct Fader
    {
        public UIElement Element;
        public double From, To, Start, Seconds;
        public IEasingFunction Ease;
        public Action? Done;
    }
    private readonly List<Fader> _faders = new(4);
    private double _fadeClock;

    private double _reboundLoopLast = double.NaN;

    // Deduplication keys for _reboundBackdrop redraws (width/body vs per-layer opacity).
    private (int WidthPx, byte ShadowB, bool ShadeDrawn, bool GlowDrawn, bool EdgeDrawn, bool Ready) _lastBackdropGeom;
    private (byte ShadeB, byte GlowB, byte EdgeB) _lastBackdropOp;

    private void InitReboundVisuals()
    {
        _reboundBackdrop.IsHitTestVisible = false;
        _reboundBackdrop.Visibility = Visibility.Collapsed;
        RenderOptions.SetBitmapScalingMode(_reboundBackdrop, BitmapScalingMode.NearestNeighbor);
        // Liquid ripples and the moving edge can continue over the resting rebound surface.
        _stage.Children.Insert(_stage.Children.IndexOf(_parts.Element), _reboundBackdrop);
        _stage.Children.Add(_reboundContentSlot);
        _stage.Children.Add(_returnImage);
    }

    private void EnsureReboundLoop()
    {
        NoticeFrameClock.Start(_reboundBackdrop, StepReboundFrame);
    }

    private bool StepReboundFrame(double now)
    {
        double frame = 1.0 / Math.Clamp(Motion.FrameRate, 30, FrameLimit);
        // When the clock fires with (now + 1000) because the element became hidden, force immediate completion even on
        // the very first tick (_reboundLoopLast is NaN) so Finish() / SettleReboundWidth() is never stranded.
        bool forceComplete = !_reboundBackdrop.IsVisible || now - Eased.Now > 100;
        double dt = forceComplete ? 1000 : 0;
        if (!forceComplete && !double.IsNaN(_reboundLoopLast))
            dt = now - _reboundLoopLast > 5 ? 1000 : Math.Clamp(now - _reboundLoopLast, 0, 1.5 * frame);
        _reboundLoopLast = now;

        // 1) Width spring
        if (_springMoving)
        {
            int gen = _widthGen;
            _springT += dt > 500 ? _springEnd : dt;
            bool done = _springT >= _springEnd;
            SetReboundWidth(done ? _spring.To : _spring.At(_springT).Width, deferPaint: true);
            if (done && gen == _widthGen)
            {
                _springMoving = false;
                var finish = _springDone;
                _springDone = null;
                finish?.Invoke();
            }
        }
        // 2) Persistent pulse
        else if (_pulsing)
        {
            int gen = _widthGen;
            _pulseT += dt > 500 ? NoticeRebound.PulseSeconds : dt;
            bool done = _pulseT >= NoticeRebound.PulseSeconds;
            double reach = NoticeRebound.PulseDip * _shape.Scale;
            SetReboundWidth(done ? _targetWidth : _targetWidth + 2 * reach * NoticeRebound.PulseAt(_pulseT), deferPaint: true);
            if (done && gen == _widthGen)
            {
                _pulsing = false;
            }
        }

        // 3) Backlight glow curve or exit fade-out
        if (_glowPlaying)
        {
            if (_glowDelayRemaining > 0)
            {
                _glowDelayRemaining -= dt;
                if (_glowDelayRemaining < 0) { _glowT = -_glowDelayRemaining; _glowDelayRemaining = 0; }
            }
            else
            {
                _glowT += dt;
            }

            if (_glowDelayRemaining <= 0)
            {
                if (_glowT >= IslandLiquid.GlowLength)
                {
                    _glowPlaying = false;
                    _shadeOp = _glowOp = _edgeOp = 0;
                    UpdateDeclaredGround();
                }
                else
                {
                    double g = IslandLiquid.GlowAt(_glowT);
                    _glowOp = g;
                    _shadeOp = g * _shadePeak;
                    _edgeOp = g * _edgePeak;
                }
            }
        }
        else if (_glowFadingOut)
        {
            _glowFadeT += dt;
            double p = Math.Clamp(_glowFadeT / NoticeRebound.ExitFadeSeconds, 0, 1);
            double keep = 1.0 - CubicInOutEase.Ease(p);
            _glowOp = _fadeGlow0 * keep;
            _shadeOp = _fadeShade0 * keep;
            _edgeOp = _fadeEdge0 * keep;
            if (p >= 1)
            {
                _glowFadingOut = false;
                _shadeOp = _glowOp = _edgeOp = 0;
            }
        }

        // 4) Element fades (words, buttons, return snapshot) - zero allocation loop
        if (_faders.Count > 0)
        {
            _fadeClock += dt > 500 ? 1000 : dt;
            for (int i = _faders.Count - 1; i >= 0; i--)
            {
                var fader = _faders[i];
                double p = Math.Clamp((_fadeClock - fader.Start) / fader.Seconds, 0, 1);
                fader.Element.Opacity = fader.From + (fader.To - fader.From) * fader.Ease.Ease(p);
                if (p < 1) continue;
                _faders.RemoveAt(i);
                fader.Done?.Invoke();
                if (i > _faders.Count) i = _faders.Count;
            }
        }

        // 5) Paint backdrop once per frame (deduplicated on whole pixel width + quantized opacities)
        if (_reboundBackdrop.Visibility == Visibility.Visible)
            RedrawReboundBackdrop();

        bool keepRunning = _springMoving || _pulsing || _glowPlaying || _glowFadingOut || _faders.Count > 0;
        if (!keepRunning) _reboundLoopLast = double.NaN;
        return keepRunning;
    }

    private void RunSpring(NoticeSpring spring, Action done)
    {
        _widthGen++;
        _spring = spring;
        _springT = 0;
        _springDone = done;
        _springMoving = true;
        _pulsing = false;
        _springEnd = spring.Lands;
        SetReboundWidth(spring.From);
        EnsureReboundLoop();
    }

    private double ReboundSpeed => _springMoving ? _spring.At(_springT).Speed : Eased.Now - _heldAt < .25 ? _heldSpeed : 0;

    private double SnapReboundWidth(double width)
    {
        double px = _dpi > 0 ? _dpi : 1, at = Math.Max(1, width) * px;
        long even = (long)Math.Round(_restIsland.Width * px, MidpointRounding.AwayFromZero) % 2;
        double n = Math.Round(at);
        if ((long)n % 2 != even) n += at >= n ? 1 : -1;
        return Math.Max(1, n / px);
    }

    private void SetReboundWidth(double width, bool deferPaint = false)
    {
        double w = SnapReboundWidth(width);
        _drawnWidth = w;
        UpdateReboundClips(w);
        if (!deferPaint && _reboundBackdrop.Visibility == Visibility.Visible)
            RedrawReboundBackdrop();
    }

    private void UpdateReboundClips(double w)
    {
        // Only apply a cheap rectangular clip when the island is narrower than visible content or return snapshot.
        double safeInset = _shape is not null ? Math.Min(4 * _shape.Scale, _restIsland.Height * 0.15) : 0;
        if (_reboundContentSlot.Visibility == Visibility.Visible && _targetWidth > 0)
        {
            // Skip mutating Clip while words are invisible or while the island still covers the words' area.
            double wordsPad = _shape is not null ? Math.Max(0, _shape.Inset - 4 * _shape.Scale) : 0;
            bool needContentClip = _content.Opacity > 0.001 && w < _targetWidth - wordsPad;
            if (needContentClip)
            {
                double clipW = Math.Max(0, w - 2 * safeInset);
                double clipX = (_targetWidth - clipW) * 0.5;
                _contentClip.Rect = new Rect(clipX, 0, clipW, _restIsland.Height);
                if (!ReferenceEquals(_reboundContentSlot.Clip, _contentClip)) _reboundContentSlot.Clip = _contentClip;
            }
            else if (_reboundContentSlot.Clip is not null)
            {
                _reboundContentSlot.Clip = null;
            }
        }
        if (_returnImage.Visibility == Visibility.Visible && _restIsland.Width > 0)
        {
            // Width is stepped before opacity. Clip even the first frame that fades in.
            if (w < _restIsland.Width - 0.5)
            {
                double clipW = Math.Max(0, w - 2 * safeInset);
                double clipX = (_restIsland.Width - clipW) * 0.5;
                _returnClip.Rect = new Rect(clipX, 0, clipW, _restIsland.Height);
                if (!ReferenceEquals(_returnImage.Clip, _returnClip)) _returnImage.Clip = _returnClip;
            }
            else if (_returnImage.Clip is not null)
            {
                _returnImage.Clip = null;
            }
        }
    }

    private Action<DrawingContext, double, double, double, double>? _fallbackBody;
    private void RedrawReboundBackdrop(bool force = false)
    {
        if (_shape is null || !(_restIsland.Height > 0)) return;
        double w = _drawnWidth > 0 ? _drawnWidth : (_currentWidth > 0 ? _currentWidth : _restIsland.Width);
        double dpi = SliceDpi;
        int wPx = (int)Math.Round(w * dpi);
        byte shadeB = (byte)Math.Clamp(Math.Round(_shadeOp * 255), 0, 255);
        byte glowB = (byte)Math.Clamp(Math.Round(_glowOp * 255), 0, 255);
        byte edgeB = (byte)Math.Clamp(Math.Round(_edgeOp * 255), 0, 255);
        byte shadowB = _shadowSlice is not null ? (byte)Math.Clamp(Math.Round(_reboundShadowOpacity * 255), 0, 255) : (byte)0;

        bool needShade = shadeB > 0 && _sliceShade is not null;
        bool needGlow = glowB > 0 && _sliceGlow is not null;
        bool needEdge = edgeB > 0 && _sliceEdge is not null;
        var geomKey = (wPx, shadowB, needShade, needGlow, needEdge, true);
        var opKey = (shadeB, glowB, edgeB);

        if (!force && _lastBackdropGeom == geomKey && _lastBackdropOp == opKey) return;

        bool geomChanged = force || _lastBackdropGeom != geomKey;
        _lastBackdropGeom = geomKey;
        _lastBackdropOp = opKey;

        if (geomChanged)
        {
            double left = Math.Round((_cx - w * 0.5) * dpi) / dpi;
            double top = Math.Round(_restIsland.Y * dpi) / dpi;
            double wSnap = Math.Max(1 / dpi, Math.Round(w * dpi) / dpi);
            double hSnap = Math.Max(1 / dpi, Math.Round(_restIsland.Height * dpi) / dpi);
            bool opaque = !SeeThrough;

            if (_reboundPixelTheme && _reboundPattern is not null)
                _grainShift.X = _restIsland.Width > 0 ? _restIsland.X : 0;

            _reboundBackdrop.Update(
                left, top, wSnap, hSnap, dpi,
                _shadowSlice, _shadowDepth, _shadowOcclude, _reboundShadowOpacity,
                needShade ? _sliceShade : null,
                needGlow ? _sliceGlow : null,
                needEdge ? _sliceEdge : null,
                opaque,
                _bodySlice,
                _reboundPattern,
                _reboundPixelTheme,
                _fallbackBody ??= DrawFallbackBody);
        }

        _reboundBackdrop.SetOpacities(
            needShade ? _shadeOp : 0,
            needGlow ? _glowOp : 0,
            needEdge ? _edgeOp : 0);
    }

    private void DrawFallbackBody(DrawingContext dc, double left, double top, double w, double h)
    {
        var corners = new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius);
        var outline = IslandBorder.BuildOutline(w, h, _shape.Shoulder, corners);
        if (outline.IsEmpty()) return;
        dc.PushTransform(new TranslateTransform(left, top));
        if (_surfaceOpacity < 1) dc.PushOpacity(_surfaceOpacity);
        dc.DrawGeometry(Fill, null, outline);
        if (_look.Gradient is { } gradient) dc.DrawGeometry(gradient, null, outline);
        if (_reboundPattern is { } pattern) dc.DrawGeometry(pattern, null, outline);
        if (_surfaceOpacity < 1) dc.Pop();
        if (_look.RimWidth > 0 && _rimOpacity > 0)
        {
            dc.PushClip(outline);
            var rimGeom = Form == IslandForm.Notch && IslandBorder.IsTopDocked(_shape.Shoulder, corners)
                ? IslandBorder.BuildOutline(w, h, _shape.Shoulder, corners, openTop: true)
                : outline;
            dc.DrawGeometry(null, RimPen(), rimGeom);
            dc.Pop();
        }
        dc.Pop();
    }

    private void SetReboundShadowOpacity(double opacity)
    {
        if (Math.Abs(_reboundShadowOpacity - opacity) < 1e-4) return;
        _reboundShadowOpacity = opacity;
        if (_reboundBackdrop.Visibility == Visibility.Visible) RedrawReboundBackdrop();
    }

    private void ClearReturnSnapshot()
    {
        StopFades(_returnImage);
        _returnImage.Source = null;
        _returnImage.Opacity = 0;
        _returnImage.Clip = null;
        _returnImage.Visibility = Visibility.Collapsed;
    }

    private void ClearReboundSlices()
    {
        _shadowSlice = null;
        _sliceShade = null;
        _sliceGlow = null;
        _sliceEdge = null;
        _bodySlice = null;
        _sliceGlowKey = null;
        _lastBackdropGeom = default;
        _lastBackdropOp = default;
        _reboundBackdrop.ClearVisuals();
    }

    private void AttachContentHost(bool rebound)
    {
        Panel target = rebound ? _reboundContentSlot : _contentLayer;
        if (!ReferenceEquals(VisualTreeHelper.GetParent(_content), target))
        {
            if (VisualTreeHelper.GetParent(_content) is Panel current) current.Children.Remove(_content);
            target.Children.Add(_content);
        }
        if (rebound)
        {
            Canvas.SetLeft(_content, 0);
            Canvas.SetTop(_content, 0);
        }
    }

    internal double? CoveringWidth => IsVisible && _reboundUsed && _part is null && _deck.IslandCovered && (_item is not null || _leaving) ? LiveReboundWidth() : null;

    private void ShowIslandPicture(BitmapSource picture)
    {
        if (!(_restIsland.Width > 0 && _restIsland.Height > 0)) return;
        StopFades(_returnImage);
        _returnImage.Source = picture;
        _returnImage.Clip = null;
        Canvas.SetLeft(_returnImage, _cx - _restIsland.Width * 0.5);
        Canvas.SetTop(_returnImage, _restIsland.Y);
        _returnImage.Width = _restIsland.Width;
        _returnImage.Height = _restIsland.Height;
        _returnImage.RenderTransform = Mirrors(_frame) ? FlipY : Transform.Identity;
        _returnImage.Opacity = 1;
        _returnImage.Visibility = Visibility.Visible;
    }

    private double LiveReboundWidth()
        => _drawnWidth > 0 ? _drawnWidth : (_currentWidth > 0 ? _currentWidth : _restIsland.Width);

    private void ClearReboundMotion()
    {
        ClearReboundWidths();
        ClearReboundGlow();
        ClearReboundShake();
    }

    private void ClearReboundShake()
    {
        if (!_pulsing) return;
        _pulsing = false;
        _widthGen++;
        if (_reboundPhase == ReboundPhase.None && _targetWidth > 0) SetReboundWidth(_targetWidth);
    }

    private void ClearReboundGlow()
    {
        _glowGen++;
        _glowDelayTimer?.Stop();
        _glowPlaying = false;
        _glowFadingOut = false;
        _glowDelayRemaining = 0;
        _shadeOp = _glowOp = _edgeOp = 0;
    }

    private void ClearReboundFades() => StopFades(_content, _buttons, _returnImage);

    private bool UsesRebound(NoticeEffect effect, bool hasPart)
        => MotionAllowed && effect is NoticeEffect.Rebound or NoticeEffect.ReboundGlow
           && Form is IslandForm.Notch or IslandForm.Capsule && !hasPart && !_frame.Across;

    private Rect ReboundRect(double width)
    {
        double w = Math.Max(1, width);
        return new Rect(_cx - w / 2, _restIsland.Y, w, _restIsland.Height);
    }

    private const double InwardShare = .3;
    private double InwardRoom() => 2 * Math.Min(InwardShare * _shape.Inset, Math.Max(0, _shape.Inset - _restIsland.Height / 4));

    private double ReboundSidePad(bool withGlow = true)
    {
        double shadowPad = (_look.ShadowBlur + _look.ShadowDepth + 12) * Math.Max(1, _k);
        return withGlow ? Math.Max(36 * _k, shadowPad) : Math.Max(20 * _k, shadowPad);
    }

    private double MeasureTargetWidth(Rect restMonitor, double scale, DipRect monitor)
    {
        double dpi = scale > 0 ? scale : 1;
        double cxMon = restMonitor.X + restMonitor.Width / 2;
        bool withGlow = Played == NoticeEffect.ReboundGlow;
        double sidePad = ReboundSidePad(withGlow) + 4;
        double maxSymmetric = 2 * Math.Min(cxMon - sidePad, monitor.Width - sidePad - cxMon);
        double minWidth = Math.Max(72 * _shape.Scale, _shape.BottomRadius * 2 + 18 * _shape.Scale);
        double maxWidth = Math.Min(maxSymmetric / NoticeRebound.MaxPeakRoomFactor, monitor.Width * NoticeRebound.MostOfScreen);
        double desired = BuildContentCore(maxWidth, measureOnly: true, out bool withIcon, out double buttons);
        if (withIcon) minWidth = Math.Max(minWidth, 2 * _shape.Inset + Math.Round(20 * _shape.Scale) + Math.Round(8 * _shape.Scale) + 48 * _shape.Scale);
        double clamped = NoticeRebound.TargetWidth(desired, minWidth, maxWidth, restMonitor.Width);
        for (int i = 0; i < 4 && buttons > 0 && clamped < maxWidth; i++)
        {
            double shown = BuildButtons(_shape.Scale, _shape.Inset, Math.Max(0, clamped - 2 * _shape.Inset), measureOnly: true);
            if (shown >= buttons - .5) break;
            clamped = Math.Min(maxWidth, clamped + Math.Max(buttons - shown, 4 * _shape.Scale));
        }
        double restPx = Math.Round(restMonitor.Width * dpi, MidpointRounding.AwayFromZero);
        double targetPx = Math.Ceiling(clamped * dpi - 1e-6);
        if ((long)targetPx % 2 != (long)restPx % 2) targetPx += 1;
        if (targetPx / dpi > maxWidth && targetPx >= 2) targetPx -= 2;
        return Math.Max(1, targetPx / dpi);
    }

    private void DressReboundVisuals()
    {
        if (_shape is null || !(_restIsland.Height > 0)) return;
        var corners = new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius);
        var palette = PanelTheme.Current;
        bool pixel = !_look.HighContrast && palette.Effects.Pixel > 0;
        _reboundPixelTheme = pixel;
        double pixelDip = pixel ? palette.Effects.Pixel : 0;
        var bevelBrush = pixel ? PanelTheme.BevelBrush(palette) : null;
        double topRimOpacity = Form == IslandForm.Notch && IslandBorder.IsTopDocked(_shape.Shoulder, corners) ? 0 : 1;

        if (pixel && PanelTheme.Texture(palette, _dpi > 0 ? _dpi : 1) is { } grain)
        {
            var shifted = grain.Clone();
            shifted.Transform = _grainShift;
            _reboundPattern = shifted;
        }
        else
        {
            _reboundPattern = _look.Pattern;
        }

        _bodySlice = ReboundSlices.TryGetBody(
            Form, _restIsland.Height, _shape.Shoulder, corners, SliceDpi,
            pixelDip, _look.RimWidth, topRimOpacity,
            _look.Surface, _look.Gradient, Rim, bevelBrush, _surfaceOpacity, _rimOpacity);

        // Height and DPI stay fixed throughout a spring. Only the width of the
        // centre strip changes, so resolve the shadow once alongside the body.
        _shadowSlice = _deck.IslandShadow.Visibility == Visibility.Visible
            ? _deck.IslandShadow.TryGetReboundSlice(_restIsland.Height, SliceDpi, out _shadowDepth, out _shadowOcclude)
            : null;
        UpdateDeclaredGround();
        _lastBackdropGeom = default;
    }

    private void UpdateDeclaredGround()
    {
        bool plainOpaque = !SeeThrough && _look.Gradient is null && _reboundPattern is null && _edgeOp <= 0.001;
        TextSurface.SetDeclaredGround(_reboundContentSlot, plainOpaque ? _look.Surface : null);
    }

    private void FadeOnFrames(UIElement element, double from, double to, double seconds, double delay, IEasingFunction ease, Action? done = null)
    {
        StopFades(element);
        element.Opacity = from;
        _faders.Add(new Fader { Element = element, From = from, To = to, Start = _fadeClock + delay, Seconds = Math.Max(.001, seconds), Ease = ease, Done = done });
        EnsureReboundLoop();
    }

    private void StopFades(params ReadOnlySpan<UIElement> elements)
    {
        foreach (var element in elements)
        {
            element.BeginAnimation(OpacityProperty, null);
            for (int i = _faders.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_faders[i].Element, element)) _faders.RemoveAt(i);
        }
    }

    private void HideReboundGlow()
    {
        ClearReboundGlow();
        UpdateDeclaredGround();
        if (_reboundBackdrop.Visibility == Visibility.Visible) RedrawReboundBackdrop();
    }

    private void SettleReboundWidth()
    {
        _reboundPhase = ReboundPhase.None;
        _currentWidth = _targetWidth;
        _island = ReboundRect(_targetWidth);
        SetReboundWidth(_targetWidth);
        UpdateDeclaredGround();
    }

    private void FadeOutIslandPicture()
    {
        if (_returnImage.Source is not null && _returnImage.Opacity > .001)
            FadeOnFrames(_returnImage, _returnImage.Opacity, 0, NoticeRebound.ExitFadeSeconds, 0, CubicInOutEase, ClearReturnSnapshot);
        else ClearReturnSnapshot();
    }

    private void StartReboundEnter()
    {
        double fromW = LiveReboundWidth(), speed = ReboundSpeed;
        ClearReboundMotion();
        ClearReboundFades();
        FadeOutIslandPicture();

        _reboundBackdrop.Visibility = Visibility.Visible;
        _reboundContentSlot.Visibility = Visibility.Visible;
        AttachContentHost(true);
        _reboundPhase = ReboundPhase.Enter;

        var spring = NoticeRebound.Enter(fromW, _targetWidth, speed, _shape.Scale, InwardRoom());
        double clear = _targetWidth - InwardRoom();
        double wordsAt = Math.Max(NoticeRebound.ContentFadeInStart, fromW < clear ? spring.Reaches(clear) : 0);

        _content.Opacity = 0;
        _buttons.Opacity = 0;
        _buttons.IsHitTestVisible = false;

        if (_effect == NoticeEffect.ReboundGlow) StartReboundGlow(NoticeRebound.GlowDelay);
        else HideReboundGlow();

        RunSpring(spring, SettleReboundWidth);
        FadeOnFrames(_content, 0, 1, NoticeRebound.ContentFadeInDuration, wordsAt, CubicOutEase);
        FadeOnFrames(_buttons, 0, 1, NoticeRebound.ContentFadeInDuration, wordsAt, CubicOutEase, () => _buttons.IsHitTestVisible = true);
    }

    private void StartReboundGlow(double delay)
    {
        ClearReboundGlow();
        int glows = _glowGen;
        EnsureReboundGlowSlices();
        _shadePeak = ShadeMost * new ThemeColor(255, _light.R, _light.G, _light.B).Luminance;
        _edgePeak = EdgeLight().Strength;
        _shadeOp = _glowOp = _edgeOp = 0;

        // Long delay (e.g. persistent replay's 1.5s gap): wait on a DispatcherTimer so Motion runs at 0 FPS while idle.
        if (delay > 0.25)
        {
            _glowDelayTimer ??= new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
            _glowDelayTimer.Stop();
            EventHandler? tick = null;
            tick = (_, _) =>
            {
                _glowDelayTimer.Stop();
                _glowDelayTimer.Tick -= tick;
                if (glows != _glowGen || !_reboundUsed || !IsVisible) return;
                BeginGlowCurveNow();
            };
            _glowDelayTimer.Tick += tick;
            _glowDelayTimer.Interval = TimeSpan.FromSeconds(delay);
            _glowDelayTimer.Start();
            return;
        }

        _glowDelayRemaining = Math.Max(0, delay);
        _glowT = 0;
        _glowPlaying = true;
        _glowFadingOut = false;
        UpdateDeclaredGround();
        EnsureReboundLoop();
    }

    private void BeginGlowCurveNow()
    {
        _glowDelayRemaining = 0;
        _glowT = 0;
        _glowPlaying = true;
        _glowFadingOut = false;
        UpdateDeclaredGround();
        EnsureReboundLoop();
    }

    private void ReplayRebound()
    {
        PulseReboundIsland();
        double lit = 0;
        if (_effect == NoticeEffect.ReboundGlow)
        {
            var light = Light();
            if (light != _light) { _light = light; Relight(); }
            double between = AttentionCoordinator.PersistentReplay.TotalSeconds / 2;
            StartReboundGlow(between);
            lit = between + IslandLiquid.GlowLength;
        }
        _replay.Interval = AttentionCoordinator.PersistentReplay; _replay.Start();
        if (_item is { IsNotice: true }) Center.Playing(_deck, TimeSpan.FromSeconds(Math.Max(NoticeRebound.PulseSeconds, lit) / Pace + Rest));
    }

    private void PulseReboundIsland()
    {
        if (_reboundPhase != ReboundPhase.None || !(_targetWidth > 0)) return;
        _widthGen++;
        _pulsing = true;
        _pulseT = 0;
        EnsureReboundLoop();
    }

    private void StartReboundGlide()
    {
        double fromW = LiveReboundWidth(), speed = ReboundSpeed;
        bool entering = _reboundPhase == ReboundPhase.Enter;
        ClearReboundWidths();
        _reboundPhase = ReboundPhase.Glide;
        if (!entering)
        {
            ClearReboundFades();
            _content.Opacity = 1;
            _buttons.Opacity = 1;
            _buttons.IsHitTestVisible = true;
        }

        RunSpring(NoticeRebound.Glide(fromW, _targetWidth, speed, _shape.Scale, InwardRoom()), SettleReboundWidth);
    }

    private void ClearReboundWidths()
    {
        if (_springMoving) { _heldSpeed = _spring.At(_springT).Speed; _heldAt = Eased.Now; }
        _widthGen++;
        _springMoving = false;
        _springDone = null;
    }

    private void UpdateReboundLayout()
    {
        if (!UsesRebound(Played, PartOf(_item) is not null))
        {
            // A refresh during SpringBackForNext is already reflected in _item. Its callback
            // builds the latest content, so do not restart the return for each update.
            if (_reboundPhase != ReboundPhase.Exit) Present(_item!);
            return;
        }
        var (_, _, scale) = WindowsHost.MonitorScreen(_deck.HotkeyMonitor) ?? WindowsHost.PrimaryScreen();
        var monitor = _deck.MonitorBoundsDip;
        double before = _targetWidth;
        double nextTarget = MeasureTargetWidth(_restMonitor, scale, monitor);
        double liveW = LiveReboundWidth();
        double exitPeak = NoticeRebound.Return(nextTarget, _restIsland.Width, 0, _shape.Scale).Range().Most;
        double glidePeak = NoticeRebound.Glide(liveW, nextTarget, ReboundSpeed, _shape.Scale).Range().Most;
        bool withGlow = Played == NoticeEffect.ReboundGlow;
        double neededHalf = Math.Max(Math.Max(glidePeak, exitPeak), Math.Max(nextTarget, liveW)) / 2 + ReboundSidePad(withGlow);
        if (_cx - neededHalf < 0 || _cx + neededHalf > _stageRect.Width)
        {
            _currentWidth = liveW;
            Layout(preserveWidth: true);
            Dress();
            NoticeNative.BringToTop(new WindowInteropHelper(this).Handle);
        }
        else
        {
            _targetWidth = nextTarget;
            double tx = _cx - _targetWidth / 2;
            Canvas.SetLeft(_hit, tx); _hit.Width = _targetWidth;
            _buttons.Width = _targetWidth;
            _content.Width = _targetWidth;
            Canvas.SetLeft(_reboundContentSlot, tx);
            _reboundContentSlot.Width = _targetWidth;
        }
        BuildContent();
        if (_awaitingStart) return;
        bool changed = _reboundPhase == ReboundPhase.Enter ? Math.Abs(_targetWidth - before) > .5 : Math.Abs(_targetWidth - liveW) > 1;
        if (changed) StartReboundGlide();
        else if (_reboundPhase == ReboundPhase.None)
        {
            _content.Opacity = 1;
            _buttons.Opacity = 1;
            SettleReboundWidth();
        }
    }

    private void StartExitRebound(int generation)
    {
        _liquid = null;
        double liveW = LiveReboundWidth(), speed = ReboundSpeed;
        double glow0 = _glowOp, shade0 = _shadeOp, edge0 = _edgeOp;
        double content0 = _content.Opacity;
        double buttons0 = _buttons.Opacity;
        ClearReboundMotion();
        ClearReboundFades();

        _buttons.IsHitTestVisible = false;
        _deck.HoldIslandContent();

        _reboundPhase = ReboundPhase.Exit;
        // Keep the outgoing words clipped in their own coordinates. Only the backdrop changes width.
        var spring = NoticeRebound.Return(liveW, _restIsland.Width, speed, _shape.Scale);
        // Mirror the entrance: fade the fixed-size row in while the notice fades out. If interrupted
        // on the way in, continue from the opacity already on screen.
        double back = _returnImage.Opacity;
        // A queued replacement takes this window in the same dispatch, without revealing the row.
        var picture = Center.Attention.Current(_deck.NoticeLane) is null ? _deck.CaptureCompactSnapshot(_dpi) : null;
        if (picture is not null)
        {
            ShowIslandPicture(picture);
            FadeOnFrames(_returnImage, back, 1, NoticeRebound.ContentFadeInDuration,
                back > 0 ? 0 : NoticeRebound.ContentFadeInStart, CubicOutEase);
        }
        else ClearReturnSnapshot();

        if (glow0 > 0.001 || shade0 > 0.001 || edge0 > 0.001)
        {
            _fadeGlow0 = _glowOp = glow0;
            _fadeShade0 = _shadeOp = shade0;
            _fadeEdge0 = _edgeOp = edge0;
            _glowFadeT = 0;
            _glowFadingOut = true;
        }

        RunSpring(spring, () =>
        {
            if (generation == _generation && _item is null) Finish(reveal: true, instantReveal: picture is not null, keepIsland: true);
            else StopMotion(resetRebound: true, keepReturn: true);
        });
        FadeOnFrames(_content, content0, 0, NoticeRebound.ExitFadeSeconds, 0, CubicInOutEase);
        FadeOnFrames(_buttons, buttons0, 0, Math.Min(0.09, NoticeRebound.ExitFadeSeconds), 0, CubicInOutEase);
    }

    private void SpringBackForNext(int generation)
    {
        double liveW = LiveReboundWidth(), speed = ReboundSpeed;
        double glow0 = _glowOp, shade0 = _shadeOp, edge0 = _edgeOp;
        double content0 = _content.Opacity, buttons0 = _buttons.Opacity;
        ClearReboundMotion();
        _buttons.IsHitTestVisible = false;
        _reboundPhase = ReboundPhase.Exit;
        FadeOutIslandPicture();
        if (glow0 > 0.001 || shade0 > 0.001 || edge0 > 0.001)
        {
            _fadeGlow0 = _glowOp = glow0;
            _fadeShade0 = _shadeOp = shade0;
            _fadeEdge0 = _edgeOp = edge0;
            _glowFadeT = 0;
            _glowFadingOut = true;
        }
        // Keep the outgoing words visible until the replacement is ready.
        double handoffOpacity = Math.Min(content0, .35);
        FadeOnFrames(_content, content0, handoffOpacity, NoticeRebound.ExitFadeSeconds, 0, CubicInOutEase);
        FadeOnFrames(_buttons, buttons0, 0, Math.Min(0.09, NoticeRebound.ExitFadeSeconds), 0, CubicInOutEase);
        // The next effect needs the resting outline. Reach it as the words fade, without
        // waiting on an empty island for the overshoot and second leg of a normal return.
        // If the old spring is still shrinking, do not keep travelling away from the new target.
        if (speed * (_restIsland.Width - liveW) < 0) speed = 0;
        RunSpring(new NoticeSpring(liveW, _restIsland.Width, speed, NoticeRebound.ExitFadeSeconds, 0), () =>
        {
            if (generation != _generation || _item is null) return;
            _currentWidth = _restIsland.Width;
            Begin(true, generation, handoffOpacity);
        });
    }

    private double SliceDpi => _sliceDpi > 0 ? _sliceDpi : (_dpi > 0 ? _dpi : 1);

    private void EnsureReboundGlowSlices()
    {
        if (Form == IslandForm.Line || _shape is null || !(_restIsland.Height > 0)) return;
        double dpi = SliceDpi;
        var edgeColor = EdgeLight().Color;
        var key = (Form, _restIsland.Height, _shape.Shoulder, _shape.TopRadius, _shape.BottomRadius, _k, dpi, _light, edgeColor);
        if (_sliceGlowKey == key && _sliceShade is not null && _sliceGlow is not null && (_keepBackdrop || _sliceEdge is not null)) return;
        _sliceGlowKey = key;
        var corners = new CornerRadius(_shape.TopRadius, _shape.TopRadius, _shape.BottomRadius, _shape.BottomRadius);
        _sliceShade = ReboundSlices.GetShade(Form, _restIsland.Height, _shape.Shoulder, corners, _k, dpi);
        _sliceGlow = ReboundSlices.GetGlow(Form, _restIsland.Height, _shape.Shoulder, corners, _k, dpi, _light);
        _sliceEdge = _keepBackdrop ? null : ReboundSlices.GetEdge(Form, _restIsland.Height, _shape.Shoulder, corners, _k, dpi, edgeColor);
        _lastBackdropGeom = default;
    }

    // Used by offscreen snapshot verification to deterministically set glow intensity.
    internal void SetGlowForSnapshot(double glowOpacity)
    {
        EnsureReboundGlowSlices();
        _glowPlaying = false;
        _glowFadingOut = false;
        _glowOp = glowOpacity;
        _shadeOp = glowOpacity * ShadeMost * new ThemeColor(255, _light.R, _light.G, _light.B).Luminance;
        _edgeOp = glowOpacity * EdgeLight().Strength;
        UpdateDeclaredGround();
        RedrawReboundBackdrop(force: true);
    }

    // Layout-free retained visual host with 5 stacked DrawingVisuals (shadow, shade, glow, body, edge).
    // Frozen bitmap sources are shared. Each window retains its own brushes to fade the
    // disjoint slices directly, avoiding a window-sized opacity group on every frame.
    // Layout-free, zero-RenderOpen-per-frame retained visual host for shadow, shade, glow, body, and edge light.
    // Each 3-slice layer records its Left, 1-DIP Mid, and Right DrawingVisuals ONCE when the slice changes, and
    // per-frame width updates ONLY mutate Visual.Offset and ScaleTransform.ScaleX (zero RenderOpen, zero RenderData
    // allocation, zero layout passes, at full native display refresh rate).
    private sealed class ReboundBackdrop : FrameworkElement
    {
        private readonly SliceVisualLayer _shadowLayer = new();
        private readonly SliceVisualLayer _shadeLayer = new();
        private readonly SliceVisualLayer _glowLayer = new();
        private readonly BodyVisualLayer _bodyLayer = new();
        private readonly SliceVisualLayer _edgeLayer = new();

        public ReboundBackdrop()
        {
            IsHitTestVisible = false;
            AddVisualChild(_shadowLayer.Root);
            AddVisualChild(_shadeLayer.Root);
            AddVisualChild(_glowLayer.Root);
            AddVisualChild(_bodyLayer.Root);
            AddVisualChild(_edgeLayer.Root);
            _shadeLayer.Hide();
            _glowLayer.Hide();
            _edgeLayer.Hide();
        }

        protected override int VisualChildrenCount => 5;
        protected override Visual GetVisualChild(int index) => index switch
        {
            0 => _shadowLayer.Root,
            1 => _shadeLayer.Root,
            2 => _glowLayer.Root,
            3 => _bodyLayer.Root,
            4 => _edgeLayer.Root,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };

        public void ClearVisuals()
        {
            _shadowLayer.Clear();
            _shadeLayer.Clear();
            _glowLayer.Clear();
            _bodyLayer.Clear();
            _edgeLayer.Clear();
        }

        public void SetOpacities(double shadeOp, double glowOp, double edgeOp)
        {
            _shadeLayer.SetOpacity(shadeOp);
            _glowLayer.SetOpacity(glowOp);
            _edgeLayer.SetOpacity(edgeOp);
        }

        public void Update(
            double left, double top, double w, double h, double dpi,
            ReboundSlices.Slice3? shadowSlice, double shadowDepth, bool shadowOcclude, double shadowOpacity,
            ReboundSlices.Slice3? shade,
            ReboundSlices.Slice3? glow,
            ReboundSlices.Slice3? edge,
            bool opaqueBody,
            ReboundSlices.BodySlice? body,
            Brush? pattern,
            bool pixelTheme,
            Action<DrawingContext, double, double, double, double> fallbackBody)
        {
            if (!(w > 1) || !(h > 1)) { ClearVisuals(); return; }

            // 1) Shadow
            if (shadowSlice is not null && shadowOpacity > 0.001)
            {
                _shadowLayer.SetOpacity(shadowOpacity);
                _shadowLayer.Place(shadowSlice, left, top + shadowDepth, w, dpi, shadowOcclude);
            }
            else _shadowLayer.Hide();

            // 2) Shade
            if (shade is not null) _shadeLayer.Place(shade, left, top, w, dpi, opaqueBody);
            else _shadeLayer.Hide();

            // 3) Backlight glow
            if (glow is not null) _glowLayer.Place(glow, left, top, w, dpi, opaqueBody);
            else _glowLayer.Hide();

            // 4) Island body
            _bodyLayer.Place(body, left, top, w, h, dpi, pattern, pixelTheme, fallbackBody);

            // 5) Edge light
            if (edge is not null) _edgeLayer.Place(edge, left, top, w, dpi, occludeCenter: true);
            else _edgeLayer.Hide();
        }

        private sealed class SliceVisualLayer
        {
            public readonly ContainerVisual Root = new();
            private readonly DrawingVisual _left = new();
            private readonly DrawingVisual _mid = new();
            private readonly DrawingVisual _right = new();
            private readonly ScaleTransform _leftScale = new(1, 1);
            private readonly ScaleTransform _midScale = new(1, 1);
            private readonly ScaleTransform _rightScale = new(1, 1);
            private ReboundSlices.Slice3? _recorded;
            private bool _recordedOcclude;
            private bool _hasContent;

            public SliceVisualLayer()
            {
                foreach (var v in new[] { _left, _mid, _right })
                {
                    RenderOptions.SetEdgeMode(v, EdgeMode.Aliased);
                    RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.NearestNeighbor);
                    Root.Children.Add(v);
                }
                _left.Transform = _leftScale;
                _mid.Transform = _midScale;
                _right.Transform = _rightScale;
            }

            // The slices have disjoint, pixel-aligned bounds. Fade each one directly so
            // WPF does not blend a full-width intermediate surface across the empty middle.
            private readonly List<ImageBrush> _inks = new(4);
            private double _alpha = 1;
            private void Draw(DrawingContext dc, BitmapSource image, Rect box)
            {
                var ink = new ImageBrush(image) { Opacity = _alpha };
                _inks.Add(ink);
                dc.DrawRectangle(ink, null, box);
            }

            public void SetOpacity(double value)
            {
                if (_alpha == value) return;
                if ((_alpha == 0) != (value == 0)) Root.Opacity = value == 0 ? 0 : 1;
                _alpha = value;
                foreach (var brush in _inks) brush.Opacity = value;
            }

            public void Clear()
            {
                if (_hasContent)
                {
                    using (_left.RenderOpen()) { }
                    using (_mid.RenderOpen()) { }
                    using (_right.RenderOpen()) { }
                    _hasContent = false;
                }
                _recorded = null;
                _inks.Clear();
                Hide();
            }

            public void Hide() => SetOpacity(0);

            public void Place(ReboundSlices.Slice3 slice, double islandLeft, double islandTop, double islandW, double dpi, bool occludeCenter)
            {
                // Record bitmaps ONCE per (slice, occludeCenter); per-frame width updates never call RenderOpen().
                if (!_hasContent || !ReferenceEquals(_recorded, slice) || _recordedOcclude != occludeCenter)
                {
                    _recorded = slice;
                    _recordedOcclude = occludeCenter;
                    _hasContent = true;
                    _inks.Clear();

                    using (var dc = _left.RenderOpen())
                        Draw(dc, slice.Left, new Rect(0, 0, slice.LeftDip, slice.TotalHDip));
                    using (var dc = _right.RenderOpen())
                        Draw(dc, slice.Right, new Rect(0, 0, slice.RightDip, slice.TotalHDip));
                    using (var dc = _mid.RenderOpen())
                    {
                        if (occludeCenter && (slice.MidTop is not null || slice.MidBottom is not null))
                        {
                            if (slice.MidTop is not null)
                                Draw(dc, slice.MidTop, new Rect(0, 0, 1.0, slice.MidTopHDip));
                            if (slice.MidBottom is not null)
                                Draw(dc, slice.MidBottom, new Rect(0, slice.MidBottomYDip, 1.0, slice.MidBottomHDip));
                        }
                        else
                        {
                            Draw(dc, slice.Mid, new Rect(0, 0, 1.0, slice.TotalHDip));
                        }
                    }
                }

                double x0 = Math.Round((islandLeft - slice.PadDip) * dpi) / dpi;
                double y0 = Math.Round((islandTop - slice.TopPadDip) * dpi) / dpi;
                double totalW = Math.Round((islandW + 2 * slice.PadDip) * dpi) / dpi;
                double leftW = slice.LeftDip, rightW = slice.RightDip;

                if (leftW + rightW >= totalW)
                {
                    double half = Math.Round(totalW * 0.5 * dpi) / dpi;
                    _leftScale.ScaleX = leftW > 0 ? half / leftW : 0;
                    _left.Offset = new Vector(x0, y0);
                    _midScale.ScaleX = 0;
                    _mid.Offset = new Vector(x0 + half, y0);
                    _rightScale.ScaleX = rightW > 0 ? (totalW - half) / rightW : 0;
                    _right.Offset = new Vector(x0 + half, y0);
                    return;
                }

                double midX = x0 + leftW;
                double midSpan = totalW - leftW - rightW;
                if (_leftScale.ScaleX != 1) _leftScale.ScaleX = 1;
                if (_rightScale.ScaleX != 1) _rightScale.ScaleX = 1;
                _left.Offset = new Vector(x0, y0);
                _midScale.ScaleX = midSpan;
                _mid.Offset = new Vector(midX, y0);
                _right.Offset = new Vector(midX + midSpan, y0);
            }
        }

        private sealed class BodyVisualLayer
        {
            public readonly ContainerVisual Root = new();
            private readonly DrawingVisual _left = new();
            private readonly DrawingVisual _mid = new();
            private readonly DrawingVisual _right = new();
            private readonly DrawingVisual _overlay = new();
            private readonly ScaleTransform _leftScale = new(1, 1);
            private readonly ScaleTransform _midScale = new(1, 1);
            private readonly ScaleTransform _rightScale = new(1, 1);
            private ReboundSlices.BodySlice? _recorded;
            private double _recordedH;
            private bool _has3Slice, _hasOverlay;

            public BodyVisualLayer()
            {
                foreach (var v in new[] { _left, _mid, _right })
                {
                    RenderOptions.SetEdgeMode(v, EdgeMode.Aliased);
                    RenderOptions.SetBitmapScalingMode(v, BitmapScalingMode.NearestNeighbor);
                    Root.Children.Add(v);
                }
                Root.Children.Add(_overlay);
                _left.Transform = _leftScale;
                _mid.Transform = _midScale;
                _right.Transform = _rightScale;
            }

            public void Clear()
            {
                if (_has3Slice)
                {
                    using (_left.RenderOpen()) { }
                    using (_mid.RenderOpen()) { }
                    using (_right.RenderOpen()) { }
                    _has3Slice = false;
                }
                if (_hasOverlay)
                {
                    using (_overlay.RenderOpen()) { }
                    _hasOverlay = false;
                }
                _recorded = null;
            }

            public void Place(
                ReboundSlices.BodySlice? body,
                double left, double top, double w, double h, double dpi,
                Brush? pattern, bool pixelTheme,
                Action<DrawingContext, double, double, double, double> fallbackBody)
            {
                if (body is null)
                {
                    if (_has3Slice)
                    {
                        using (_left.RenderOpen()) { }
                        using (_mid.RenderOpen()) { }
                        using (_right.RenderOpen()) { }
                        _has3Slice = false;
                        _recorded = null;
                    }
                    RenderOptions.SetEdgeMode(_overlay, EdgeMode.Unspecified);
                    using var dc = _overlay.RenderOpen();
                    fallbackBody(dc, left, top, w, h);
                    _hasOverlay = true;
                    return;
                }

                // Record Left cap, 1-DIP Mid strip (fill + top/bottom rim), and Right cap ONCE per theme/shape.
                if (!_has3Slice || !ReferenceEquals(_recorded, body) || Math.Abs(_recordedH - h) > 1e-4)
                {
                    _recorded = body;
                    _recordedH = h;
                    _has3Slice = true;

                    using (var dc = _left.RenderOpen())
                        dc.DrawImage(body.Left, new Rect(0, 0, body.CapDip, h));
                    using (var dc = _right.RenderOpen())
                        dc.DrawImage(body.Right, new Rect(0, 0, body.CapDip, h));
                    using (var dc = _mid.RenderOpen())
                    {
                        if (body.MidFill is not null)
                            dc.DrawRectangle(body.MidFill, null, new Rect(0, 0, 1.0, h));
                        // For themes without a pattern, draw top/bottom rim right here so overlay stays completely empty.
                        if (pattern is null)
                        {
                            if (body.TopRimBrush is not null && body.MidTopRimDip > 0)
                                dc.DrawRectangle(body.TopRimBrush, null, new Rect(0, 0, 1.0, body.MidTopRimDip));
                            if (body.BottomRimBrush is not null && body.MidBottomRimDip > 0)
                                dc.DrawRectangle(body.BottomRimBrush, null, new Rect(0, h - body.MidBottomRimDip, 1.0, body.MidBottomRimDip));
                        }
                    }
                }

                double cap = body.CapDip;
                if (2 * cap >= w)
                {
                    double half = Math.Round(w * 0.5 * dpi) / dpi;
                    _leftScale.ScaleX = cap > 0 ? half / cap : 0;
                    _left.Offset = new Vector(left, top);
                    _midScale.ScaleX = 0;
                    _mid.Offset = new Vector(left + half, top);
                    _rightScale.ScaleX = cap > 0 ? (w - half) / cap : 0;
                    _right.Offset = new Vector(left + half, top);
                    if (_hasOverlay) { using (_overlay.RenderOpen()) { } _hasOverlay = false; }
                    return;
                }

                double midX = left + cap;
                double rightX = left + w - cap;
                double midW = rightX - midX;
                if (_leftScale.ScaleX != 1) _leftScale.ScaleX = 1;
                if (_rightScale.ScaleX != 1) _rightScale.ScaleX = 1;
                _left.Offset = new Vector(left, top);
                _midScale.ScaleX = midW;
                _mid.Offset = new Vector(midX, top);
                _right.Offset = new Vector(rightX, top);

                // Pattern overlay (pixel grain or scanlines only): kept unstretched in screen coordinates.
                if (pattern is not null && midW > 0)
                {
                    RenderOptions.SetEdgeMode(_overlay, EdgeMode.Aliased);
                    using var dc = _overlay.RenderOpen();
                    dc.DrawRectangle(pattern, null, new Rect(midX, top, midW, h));
                    if (pixelTheme && body.LeftClip is not null && body.RightClip is not null)
                    {
                        dc.PushTransform(new TranslateTransform(left, top));
                        dc.PushClip(body.LeftClip);
                        dc.DrawRectangle(pattern, null, new Rect(0, 0, cap, h));
                        dc.Pop();
                        dc.Pop();

                        dc.PushTransform(new TranslateTransform(rightX, top));
                        dc.PushClip(body.RightClip);
                        dc.DrawRectangle(pattern, null, new Rect(0, 0, cap, h));
                        dc.Pop();
                        dc.Pop();
                    }
                    if (body.TopRimBrush is not null && body.MidTopRimDip > 0)
                        dc.DrawRectangle(body.TopRimBrush, null, new Rect(midX, top, midW, body.MidTopRimDip));
                    if (body.BottomRimBrush is not null && body.MidBottomRimDip > 0)
                        dc.DrawRectangle(body.BottomRimBrush, null, new Rect(midX, top + h - body.MidBottomRimDip, midW, body.MidBottomRimDip));
                    _hasOverlay = true;
                }
                else if (_hasOverlay)
                {
                    using (_overlay.RenderOpen()) { }
                    _hasOverlay = false;
                }
            }
        }
    }
}
