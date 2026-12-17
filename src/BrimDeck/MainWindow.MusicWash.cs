using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BrimDeck.Core;
using MediaState = BrimDeck.Core.MediaState;

namespace BrimDeck;

public partial class MainWindow
{
    // Music backdrop for expanded page or collapsed notch (MusicWashMode). Two cover layers crossfade on track change.
    // _musicWashInner holds the clip so that _musicWash.CacheMode caches the ALREADY-clipped bitmap, avoiding per-frame
    // Bezier StreamGeometry clipping on the compositor thread.
    private Grid? _musicWash, _musicWashInner;
    private (FrameworkElement Layer, Image Image) _musicWashA, _musicWashB;
    private Image? _musicWashFront;
    private System.Windows.Shapes.Rectangle? _musicWashGlow;
    private System.Windows.Shapes.Rectangle? _musicWashScrim;
    private BitmapSource? _musicWashCover;
    private bool _musicWashCoverReady;
    private Color? _musicWashColor;
    private Color? _musicWashScrimColor;
    private bool _musicWashCompact;
    private bool _musicWashDark;
    private int _musicWashGeneration;
    // The song the staged cover and glow came from. A cover reloaded for the same song keeps them meanwhile; another song
    // without a cover drops them.
    private MediaTrack? _musicWashTrack;
    private void DropStaleMusicWash()
    {
        if (_mediaCover is { } cover && _mediaTrack is { } playing)
        {
            _musicWashTrack = playing;
            if (!ReferenceEquals(cover, _musicWashCover)) { _musicWashCover = cover; _musicWashCoverReady = false; }
            return;
        }
        if (_mediaCover is not null || _mediaTrack is not { } track || _musicWashTrack is not { } staged) return;
        if (staged.Id == track.Id && SameMediaSong(staged, track)) return;
        _musicWashTrack = null; _musicWashCover = null; _musicWashCoverReady = false; _musicWashColor = null; _musicWashFront = null;
        ClearMusicWashLayer(_musicWashA);
        ClearMusicWashLayer(_musicWashB);
        if (_musicWashGlow is not null) _musicWashGlow.Fill = null;
    }
    private static void ClearMusicWashLayer((FrameworkElement Layer, Image Image) slot)
    {
        if (slot.Layer is not null) Soft.Glide(slot.Layer, UIElement.OpacityProperty, 0, false);
        if (slot.Image is not null) slot.Image.Source = null;
    }

    // Mounted on IslandContent so the backdrop stays in place while the expanded page is hidden. Sized to Island (not
    // IslandContent): ExpandedContent stays Hidden when collapsed and would otherwise stretch the wash to the open page.
    private void EnsureMusicWash()
    {
        if (_musicWash is not null) return;
        _musicWash = new Grid
        {
            IsHitTestVisible = false,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        _musicWashInner = new Grid
        {
            IsHitTestVisible = false,
            ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _musicWash.Children.Add(_musicWashInner);
        IslandContent.Children.Insert(0, _musicWash);
        Island.SizeChanged += OnMusicWashSizeChanged;
        _musicWashA = CreateMusicWashCoverLayer();
        _musicWashB = CreateMusicWashCoverLayer();
        _musicWashInner.Children.Add(_musicWashA.Layer);
        _musicWashInner.Children.Add(_musicWashB.Layer);
        _musicWashScrim = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
        _musicWashInner.Children.Add(_musicWashScrim);
        _musicWashGlow = new System.Windows.Shapes.Rectangle { IsHitTestVisible = false };
        _musicWashInner.Children.Add(_musicWashGlow);
    }
    private void OnMusicWashSizeChanged(object sender, SizeChangedEventArgs e) => FitMusicWash();
    private void FitMusicWash()
    {
        if (_musicWash is not { Visibility: Visibility.Visible }) return;
        double w = Island.ActualWidth, h = Island.ActualHeight;
        if (w <= 0 || h <= 0) return;
        // Size to the island and clip to its drawn outline. After collapse SettledClip switches the island's layout clip to a
        // rectangle so scrolling text stays cheap; without this the wash would spill into the corners a moment later.
        var clip = Island.SurfaceClip();
        // The island is measured and drawn in the edge's frame, and the wash lies in the content, which is turned back upright
        // (MainWindow.Edge.cs): on another edge than the top the island's size and outline are turned the same way. Left as they
        // were, the wash kept the shape of a notch hanging from the top: on the bottom edge it filled the corners the island
        // leaves clear, and on a side edge it lay across the column's top end.
        var turn = IslandContent.LayoutTransform.Value;
        if (!turn.IsIdentity)
        {
            turn.Invert();
            var box = Rect.Transform(new Rect(0, 0, w, h), turn);
            turn.Translate(-box.X, -box.Y);
            (w, h) = (box.Width, box.Height);
            clip = TurnedMusicWashClip(clip, turn);
        }
        if (_musicWash.Width != w) _musicWash.Width = w;
        if (_musicWash.Height != h) _musicWash.Height = h;
        var target = _musicWashInner ?? _musicWash;
        if (!ReferenceEquals(target.Clip, clip)) target.Clip = clip.IsEmpty() ? null : clip;
        // The outline lies within the wash, which is the island's size. Clipped to its bounds as well, WPF intersected the two in a
        // CombinedGeometry that it combined afresh on every frame in which the wash changed.
        target.ClipToBounds = target.Clip is null;
        UpdateMusicWashCache();
    }

    private BitmapCache? _musicWashCache;
    private void UpdateMusicWashCache()
    {
        if (_musicWash is null) return;
        bool cache = !_expanded && Island.SettledClip && _musicWash.Visibility == Visibility.Visible && _musicWash.Width > 0 && _musicWash.Height > 0;
        if (!cache)
        {
            if (_musicWash.CacheMode is not null) _musicWash.CacheMode = null;
            return;
        }
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double render = dpi > 0 ? dpi / SystemScale : 1;
        _musicWashCache ??= new BitmapCache { EnableClearType = false, SnapsToDevicePixels = true };
        if (_musicWashCache.RenderAtScale != render) _musicWashCache.RenderAtScale = render;
        RenderOptions.SetBitmapScalingMode(_musicWash, BitmapScalingMode.NearestNeighbor);
        if (!ReferenceEquals(_musicWash.CacheMode, _musicWashCache)) _musicWash.CacheMode = _musicWashCache;
    }
    // The island's outline in the upright content's coordinates; kept for as long as the outline and the edge stay the same.
    private (Geometry Outline, Matrix Turn, Geometry Clip)? _musicWashClip;
    private Geometry TurnedMusicWashClip(Geometry outline, Matrix turn)
    {
        if (_musicWashClip is { } made && ReferenceEquals(made.Outline, outline) && made.Turn == turn) return made.Clip;
        if (outline.IsEmpty()) return outline;
        var clip = outline.Clone();
        clip.Transform = new MatrixTransform(outline.Transform is { } own ? own.Value * turn : turn);
        clip.Freeze();
        _musicWashClip = (outline, turn, clip);
        return clip;
    }
    // The cover's colour field (MusicVisuals.CoverField) scaled from its centre to fill the panel. The field is already blurred,
    // so the layer has no effect and no bitmap cache.
    private static (FrameworkElement Layer, Image Image) CreateMusicWashCoverLayer()
    {
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);
        var layer = new Grid
        {
            Opacity = 0,
            IsHitTestVisible = false,
            ClipToBounds = true,
        };
        layer.Children.Add(image);
        return (layer, image);
    }
    private void DressMusicWashScrim()
    {
        if (_musicWashScrim is null) return;
        var surface = Look.ColorOf("surface");
        surface.A = (byte)(Look.Current.IsDark ? 150 : 170);
        if (_musicWashScrimColor == surface) return;
        _musicWashScrimColor = surface;
        var brush = new SolidColorBrush(surface); brush.Freeze();
        _musicWashScrim.Fill = brush;
    }
    // A scrolling line fades at its ends by painting them over in the surface's color (MusicMarquee.Backdrop). Over the blurred
    // cover or the cover's glow that paint showed as a dark block at each end, so wherever a backdrop may show the text fades
    // itself instead (InkFade), as over a gradient surface. It follows the setting rather than whether the backdrop shows at
    // the moment, so a line does not change how it fades as the backdrop comes and goes.
    private bool MarqueeInkFade(bool compact) => Look.InkFade
        || !Look.HighContrast && (compact ? Settings.MusicCompactBackdrop : Settings.MusicBackdrop) != MusicBackdrop.None;
    private Color? MarqueeBackdrop(bool compact) => MarqueeInkFade(compact) ? null : Look.MarqueeBackdrop;
    // Expanded music page uses MusicBackdrop; collapsed notch/capsule uses MusicCompactBackdrop (suppressed on the slim Line bar).
    private MusicBackdrop MusicWashMode => MusicBackdropRules.ActiveMode(
        _preview, Look.HighContrast, _expanded, IsMusicPage, EffectiveStyle, Settings.MusicBackdrop, Settings.MusicCompactBackdrop);
    // Modulate the wash with the surface transparency so a translucent panel stays transparent on music too.
    private double MusicWashTargetOpacity(MusicBackdrop mode) => MusicBackdropRules.TargetOpacity(mode, Settings.SurfaceTransparencyOf(_expanded));
    private bool MusicWashWanted
    {
        get
        {
            var mode = MusicWashMode;
            if (mode == MusicBackdrop.None) return false;
            if (_mediaTrack is not { State: not MediaState.Stopped }) return false;
            return mode == MusicBackdrop.Cover
                ? _mediaCover is not null || _musicWashCover is not null
                : _coverGlow is not null || _musicWashColor is not null;
        }
    }
    private bool UsesBackdrop(MusicBackdrop backdrop) =>
        Settings.MusicPage && Settings.MusicBackdrop == backdrop || Settings.MusicCompactBackdrop == backdrop && Settings.MediaWanted;

    // Keep an enabled backdrop ready to show when the panel opens. The default (neither backdrop enabled) needs no visual tree.
    private bool PrepareMusicWash()
    {
        if (_preview || Look.HighContrast || !(UsesBackdrop(MusicBackdrop.Cover) || UsesBackdrop(MusicBackdrop.Glow))
            || _musicWash is null && _mediaCover is null)
        {
            if (_musicWash is { Visibility: Visibility.Visible } wash)
            {
                wash.CacheMode = null;
                wash.Visibility = Visibility.Collapsed;
                Soft.Glide(wash, UIElement.OpacityProperty, 0, false);
            }
            return false;
        }
        EnsureMusicWash();
        DropStaleMusicWash();
        return true;
    }
    private void WarmMusicWash()
    {
        if (PrepareMusicWash()) StageMusicWash();
    }
    // Stages cover/glow and layer visibility. crossfadeCover: image-to-image when a cover is already up.
    private void StageMusicWash(bool crossfadeCover = false)
    {
        if (!_musicWashCoverReady && _musicWashCover is { } cover && UsesBackdrop(MusicBackdrop.Cover))
            ShowMusicWashCover(cover, crossfadeCover);
        bool compact = !_expanded, dark = Look.Current.IsDark;
        if (_coverGlow is { } glow && (_musicWashColor != glow || _musicWashCompact != compact || _musicWashDark != dark))
        {
            _musicWashGlow!.Fill = MusicVisuals.CoverGlow(glow, dark, compact);
            _musicWashColor = glow;
            _musicWashCompact = compact;
            _musicWashDark = dark;
        }
        DressMusicWashScrim();
        var mode = MusicWashMode;
        bool show = MusicWashTargetOpacity(mode) > 0;
        bool showCover = show && mode == MusicBackdrop.Cover && _musicWashCover is not null;
        bool showGlow = show && mode == MusicBackdrop.Glow && _musicWashColor is not null;
        var coverVis = showCover ? Visibility.Visible : Visibility.Collapsed;
        _musicWashA.Layer.Visibility = coverVis;
        _musicWashB.Layer.Visibility = coverVis;
        _musicWashScrim!.Visibility = coverVis;
        _musicWashGlow!.Visibility = showGlow ? Visibility.Visible : Visibility.Collapsed;
        _musicWash!.Visibility = showCover || showGlow ? Visibility.Visible : Visibility.Collapsed;
        FitMusicWash();
    }
    private void ShowMusicWashCover(BitmapSource cover, bool crossfade)
    {
        var front = _musicWashFront is not null && ReferenceEquals(_musicWashFront, _musicWashA.Image) ? _musicWashA : _musicWashB;
        var back = ReferenceEquals(front.Image, _musicWashA.Image) ? _musicWashB : _musicWashA;
        bool hasFront = _musicWashFront is not null && front.Layer.Opacity > .05;
        back.Image.Source = MusicVisuals.CoverField(cover);
        _musicWashCoverReady = true;
        if (!(crossfade && hasFront && Animates))
        {
            Soft.Glide(front.Layer, UIElement.OpacityProperty, 0, false);
            front.Image.Source = null;
            Soft.Glide(back.Layer, UIElement.OpacityProperty, 1, false);
            _musicWashFront = back.Image;
            return;
        }
        Soft.Glide(back.Layer, UIElement.OpacityProperty, 1, true, Soft.Short, .02);
        var fadeOut = Soft.Fade(front.Layer.Opacity, 0, Soft.Short, Soft.Follow);
        fadeOut.FillBehavior = FillBehavior.Stop;
        var retiring = front.Image;
        fadeOut.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_musicWashFront, retiring))
            {
                Soft.Glide(front.Layer, UIElement.OpacityProperty, 0, false);
                retiring.Source = null;
            }
        };
        front.Layer.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        _musicWashFront = back.Image;
    }
    private void SyncMusicWash(bool instant = false)
    {
        // Flush deferred Music page rebuild when expanding onto the Music page (RenderMusic calls SyncMusicWash itself).
        if (_expanded && IsMusicPage && _musicStale) { RenderMusic(); return; }
        int gen = ++_musicWashGeneration;
        if (!PrepareMusicWash()) return;
        var mode = MusicWashMode;
        double target = !_expanded && (_compactFaded || _islandCovered || _compactSnapshotFading) ? 0 : MusicWashTargetOpacity(mode);
        bool animate = !instant && Animates;
        bool pendingCover = mode == MusicBackdrop.Cover && _musicWashCover is not null && !_musicWashCoverReady;
        bool pendingGlow = mode == MusicBackdrop.Glow && _coverGlow is { } glow && (_musicWashColor != glow || _musicWashDark != Look.Current.IsDark);
        if (!MusicWashWanted || target <= 0)
        {
            StageMusicWash();
            Soft.Glide(_musicWash!, UIElement.OpacityProperty, 0, animate ? Animates : false, Soft.Short, .02);
            return;
        }
        if (pendingCover)
        {
            StageMusicWash(crossfadeCover: animate && _musicWash!.Opacity > .05);
            Soft.Glide(_musicWash!, UIElement.OpacityProperty, target, animate, Soft.Short, .02);
            return;
        }
        if (pendingGlow && _musicWash!.Opacity > .05 && animate)
        {
            var fadeOut = Soft.Fade(_musicWash.Opacity, 0, Soft.Quick, Soft.Follow);
            fadeOut.FillBehavior = FillBehavior.Stop;
            fadeOut.Completed += (_, _) =>
            {
                // A later sync has set the opacity already. The fade stops into the opacity it started from, so a backdrop
                // no longer wanted is set to 0 here rather than left to come back with the old glow.
                if (gen != _musicWashGeneration) return;
                double nextTarget = MusicWashWanted ? MusicWashTargetOpacity(MusicWashMode) : 0;
                Soft.Glide(_musicWash, UIElement.OpacityProperty, 0, false);
                StageMusicWash();
                if (nextTarget > 0) Soft.Glide(_musicWash, UIElement.OpacityProperty, nextTarget, Animates, Soft.Short, .02);
            };
            _musicWash.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            return;
        }
        StageMusicWash();
        Soft.Glide(_musicWash!, UIElement.OpacityProperty, target, animate, Soft.Short, .02);
    }

    // Called after the settings' ReleaseAfter, so trying a backdrop switch can reuse the pictures.
    private bool ReleaseUnusedMusicWash()
    {
        if (_musicWash is null || UsesBackdrop(MusicBackdrop.Cover)) return false;
        if (UsesBackdrop(MusicBackdrop.Glow))
        {
            if (_musicWashFront is null) return false;
            _musicWashA.Image.Source = _musicWashB.Image.Source = null;
            _musicWashFront = null; _musicWashCoverReady = false;
            return true;
        }
        ++_musicWashGeneration;
        Island.SizeChanged -= OnMusicWashSizeChanged;
        IslandContent.Children.Remove(_musicWash);
        _musicWash = null; _musicWashA = _musicWashB = default; _musicWashFront = null;
        _musicWashScrim = _musicWashGlow = null; _musicWashClip = null;
        _musicWashTrack = null; _musicWashCover = null; _musicWashCoverReady = false; _musicWashColor = null; _musicWashScrimColor = null;
        return true;
    }
}
