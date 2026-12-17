using System.Windows;
using BrimDeck.Core;

namespace BrimDeck.Native;

// Cloudy's UI tree contains hearts for playlist entries and comments as well as the one for the
// current track. Identify the transport by its neighbouring controls, never by a label alone.
internal sealed record CloudyNode(string Label, string Parent, Rect Bounds, Action Invoke)
{
    public bool DirectlyBefore(CloudyNode next, double maxGap)
    {
        double gap = next.Bounds.Left - Bounds.Right;
        return Parent == next.Parent && gap >= -1 && gap <= maxGap &&
            Math.Abs(Bounds.Y + Bounds.Height / 2 - next.Bounds.Y - next.Bounds.Height / 2) <= 3;
    }
}

internal sealed record CloudyControls(CloudyNode? Heart, CloudyNode? Mode)
{
    public bool Liked => Heart?.Label == "取消喜欢";
    public MusicPlaybackMode? PlaybackMode => ModeOf(Mode?.Label);
    private static MusicPlaybackMode? ModeOf(string? label) => label switch
    {
        "顺序播放" => MusicPlaybackMode.Order, "列表循环" => MusicPlaybackMode.List,
        "单曲循环" => MusicPlaybackMode.Track, "随机播放" => MusicPlaybackMode.Shuffle, _ => null
    };

    public static CloudyControls Read(IReadOnlyList<CloudyNode> buttons, bool nowPlaying, bool mini = false)
    {
        var hearts = buttons.Where(n => n.Label is "喜欢" or "取消喜欢").ToArray();
        if (mini) return new(hearts.Length == 1 ? hearts[0] : null, null);
        var previous = buttons.Where(n => n.Label == "上一首").ToArray();
        var modes = buttons.Where(n => ModeOf(n.Label) != null && previous.Any(p => n.DirectlyBefore(p, 24))).ToArray();
        // While Now Playing opens both transports may exist. The overlay is drawn last.
        var mode = modes.LastOrDefault();
        var bar = buttons.Where(n => n.Label == "打开正在播放").ToArray();
        var barHearts = hearts.Where(n => bar.Any(b => b.DirectlyBefore(n, 12))).ToArray();
        var heart = barHearts.Length == 1 ? barHearts[0] : null;
        if (nowPlaying && mode != null)
        {
            var comments = buttons.Where(n => n.Label == "评论").ToArray();
            var overlay = hearts.Where(n => n != heart && n.Parent == mode.Parent &&
                comments.Any(c => n.DirectlyBefore(c, 40))).ToArray();
            if (overlay.Length == 1) heart = overlay[0];
        }
        return new(heart, mode);
    }
}
