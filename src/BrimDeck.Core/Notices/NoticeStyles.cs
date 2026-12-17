namespace BrimDeck.Core.Notices;

// The island's shape motion for a notice: none, the viscous liquid ripples, or a quick shrink-and-rebound spring.
public enum NoticeShapeMotion { None, Liquid, Rebound }

// How a notice of one level looks on the collapsed island: the "通知 › 通用" settings page sets subtle notices (level 1: track
// changes, clipboard, quota and device alerts), flash notices (level 2) and stay notices (level 3) via NoticeLevelStyles, and an
// application may have its own for levels 2 and 3 (NoticeAppRule.Styles), which then comes first.
// Seconds: how long levels 1 and 2 stay, one of SecondsSteps; level 3 stays until handled, at most DeckSettings.NoticeStaySeconds.
// Motion: None, Liquid or Rebound (backed by Liquid for pre-1.4.1 settings migration). Light: whether levels 2 and 3 flash the
// backlight. Color: the backlight of levels 2 and 3, "" white (the island's own light), AppColor the application's color, else
// "#RRGGBB". Sound: what levels 2 and 3 play (NoticeSounds): null the level's own default, "" nothing, a built-in sound's id,
// or "file:" and an imported file's name. CustomColor: the last color picked for the custom swatch, kept while another color is
// chosen so that choosing the custom swatch again brings it back; null before one is picked.
public sealed class NoticeStyle
{
    public const string AppColor = "app";
    // The custom swatch's color before one is picked: a cyan none of the swatches has.
    public const string DefaultCustom = "#5FC4D0";
    public const double DefaultSeconds = 3;
    // The times a level-1 or level-2 notice may stay, in seconds.
    public static readonly double[] SecondsSteps = [.5, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
    // The backlights offered next to white and the application's color: blue, green, amber, red and violet, of the middle
    // lightness and softened saturation of the dark theme's state colors.
    public static readonly string[] Swatches = ["#6FA0F2", "#6CC892", "#EDA067", "#EC7B7B", "#A88DEE"];
    // The swatches offered before them, which a saved look still names, and the one of the same hue that took each one's place:
    // the first set, then a lighter set a development build offered for a while.
    private static readonly Dictionary<string, string> Replaced = new(StringComparer.Ordinal)
    {
        ["#6E9CF0"] = "#6FA0F2", ["#5DC98C"] = "#6CC892", ["#F0A35E"] = "#EDA067", ["#EF6A6A"] = "#EC7B7B", ["#B58CF0"] = "#A88DEE",
        ["#9CB9FF"] = "#6FA0F2", ["#98DBB0"] = "#6CC892", ["#F0B37E"] = "#EDA067", ["#E78284"] = "#EC7B7B", ["#B9A8FF"] = "#A88DEE"
    };

    public double Seconds { get; set; } = DefaultSeconds;
    public NoticeShapeMotion? Motion { get; set; }
    public bool Liquid { get; set; }
    public bool Light { get; set; } = true;
    public string Color { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CustomColor { get; set; }
    public string? Sound { get; set; }

    // Whether Color is a color picked for the custom swatch: neither white, the application's, nor one of the swatches.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsCustom => Color.Length > 0 && Color != AppColor && Array.IndexOf(Swatches, Color) < 0;

    // The custom swatch's color: the chosen one while it is custom, else the one last picked, else DefaultCustom.
    [System.Text.Json.Serialization.JsonIgnore]
    public string Custom => IsCustom ? Color : CustomColor is { Length: > 0 } kept ? kept : DefaultCustom;

    [System.Text.Json.Serialization.JsonIgnore]
    public NoticeShapeMotion EffectiveMotion => Motion ?? (Liquid ? NoticeShapeMotion.Liquid : NoticeShapeMotion.None);

    public NoticeStyle Copy() => (NoticeStyle)MemberwiseClone();

    // The step nearest to seconds (a time saved before the steps, or out of range, takes the nearest one).
    public static double Step(double seconds)
        => double.IsFinite(seconds) ? SecondsSteps.MinBy(step => Math.Abs(step - seconds)) : DefaultSeconds;

    internal void Normalize() => Normalize(allowLiquid: true, allowLight: true, requireVisual: false);

    // requireVisual: a look that stays needs something that plays again: the backlight, the liquid, or the rebound (which shakes).
    internal void Normalize(bool allowLiquid, bool allowLight, bool requireVisual)
    {
        Seconds = Step(Seconds);
        var motion = EffectiveMotion;
        if (!Enum.IsDefined(motion)) motion = NoticeShapeMotion.None;
        if (!allowLiquid && motion == NoticeShapeMotion.Liquid) motion = NoticeShapeMotion.None;
        if (!allowLight) Light = false;
        if (requireVisual && motion == NoticeShapeMotion.None && !Light) Light = true;
        Motion = motion;
        Liquid = motion == NoticeShapeMotion.Liquid;
        var color = (Color ?? "").Trim();
        Color = color == AppColor ? AppColor : AppPresets.NormalizeColor(color);
        if (Replaced.TryGetValue(Color, out var replacement)) Color = replacement;
        CustomColor = AppPresets.NormalizeColor(CustomColor) is { Length: > 0 } custom ? custom : null;
    }
}

// The three levels' looks: 轻提示 (Plain), 闪动 (Glow) and 常驻 (Persistent). Call: an incoming call's look, which stays as level 3
// does; only an application's own looks have one (a chat's "来电"), null shows calls as Stay. Text: level 1's look, the
// settings' own only (Of reads the settings' always): an application's own looks have none, so they save none.
public sealed class NoticeLevelStyles
{
    private static NoticeStyle DefaultText() => new() { Motion = NoticeShapeMotion.None, Light = false };

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public NoticeStyle? Text { get; set; } = DefaultText();
    public NoticeStyle Flash { get; set; } = new();
    public NoticeStyle Stay { get; set; } = new() { Motion = NoticeShapeMotion.Liquid, Liquid = true };
    public NoticeStyle? Call { get; set; }

    // The look of a level; Lively, the older name of level 2, is Flash.
    public NoticeStyle For(NoticeLevel level) => level switch { NoticeLevel.Plain => Text ??= DefaultText(), NoticeLevel.Persistent => Stay, _ => Flash };

    // An incoming call's look: its own while set, else level 3's.
    public NoticeStyle ForCall() => Call ?? Stay;

    public NoticeLevelStyles Copy() => new() { Text = Text?.Copy(), Flash = Flash.Copy(), Stay = Stay.Copy(), Call = Call?.Copy() };

    // An application's own looks, from these: without level 1's.
    public NoticeLevelStyles CopyForApp() { var copy = Copy(); copy.Text = null; return copy; }

    // own: an application's own looks, which keep no look for level 1.
    internal void Normalize(bool own = false)
    {
        if (own) Text = null;
        else (Text ??= DefaultText()).Normalize(allowLiquid: false, allowLight: false, requireVisual: false);
        Flash ??= new();
        Stay ??= new() { Motion = NoticeShapeMotion.Liquid, Liquid = true };
        Flash.Normalize(allowLiquid: true, allowLight: true, requireVisual: false);
        Stay.Normalize(allowLiquid: true, allowLight: true, requireVisual: true);
        Call?.Normalize(allowLiquid: true, allowLight: true, requireVisual: true);
    }

    // The look a notice of this level shows with: subtle notices (level 1) follow the settings' own look; others use the
    // application's own while it has one, else the settings'. A call that stays (level 3) shows with the call's look.
    public static NoticeStyle Of(NoticeLevel level, NoticeAppRule? rule, NoticeLevelStyles settings, bool call = false)
    {
        if (level == NoticeLevel.Plain) return settings.For(NoticeLevel.Plain);
        var styles = rule?.Styles ?? settings;
        return call && level == NoticeLevel.Persistent ? styles.ForCall() : styles.For(level);
    }
}
