using BrimDeck.Core.Notices;

namespace BrimDeck.Core.Agents;

// The moments of a coding agent's session that may show on the island: its start, a finished turn, an approval it waits
// for and a question it asks.
public enum AgentMoment { Start, Done, Approval, Question }

// Whether a moment shows on the island and how: not at all, for a while (as a level-2 notice does), until it is handled (as a
// level-3 notice does), or as words alone for a while (as a level-1 notice does: no effect, no sound, nothing of its own to set).
// Text comes last so that the numbers of the others stay as saved.
public enum AgentShow { None, Flash, Stay, Text }

// How one moment shows. Own false is the general style: what the notices' "通用" page holds for the level that Show names
// (NoticeLevelStyles.Flash or Stay, and DeckSettings.NoticeStaySeconds for how long a staying one stays at most). Own true is
// the moment's own: Look's effect, color and sound, its Seconds while Show is Flash, and StaySeconds while Show is Stay.
public sealed class AgentMomentLook
{
    // How long a staying notice of its own look may stay, in seconds.
    public static readonly int[] StaySteps = [30, 60, 120, 180, 300, 600, 1800];
    public const int DefaultStaySeconds = 60;

    public AgentShow Show { get; set; }
    public bool Own { get; set; }
    public NoticeStyle Look { get; set; } = new();
    public int StaySeconds { get; set; } = DefaultStaySeconds;

    // The look a moment starts with when it is first given one of its own, or switched between flashing and staying: the
    // default style's own look for the moment while that shows the same way (AgentStyle.Default), else the level's default
    // (level 3 plays the liquid too).
    public static NoticeStyle Fresh(AgentMoment moment, AgentShow show)
        => AgentStyle.Default().Of(moment) is { Own: true } made && made.Show == show ? made.Look.Copy() : new() { Liquid = show == AgentShow.Stay };

    public AgentMomentLook Copy() => new() { Show = Show, Own = Own, Look = (Look ?? new()).Copy(), StaySeconds = StaySeconds };

    internal void Normalize()
    {
        if (!Enum.IsDefined(Show)) Show = AgentShow.None;
        // Words alone have no look of their own.
        if (Show == AgentShow.Text) Own = false;
        Look ??= new();
        Look.Normalize(allowLiquid: true, allowLight: true, requireVisual: Show == AgentShow.Stay);
        StaySeconds = StaySteps.MinBy(step => Math.Abs(step - StaySeconds));
    }
}

// A named set of looks, one for each moment, that any number of tools may use (DeckSettings.AgentStyles, AgentStyleOf). The
// first one is the default, which every tool uses until it is given another: its Id is DefaultId and it has no name of its
// own (the settings page calls it "默认").
public sealed class AgentStyle
{
    public const string DefaultId = "default";
    public const int MaxName = 40;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public AgentMomentLook Start { get; set; } = DefaultStart();
    public AgentMomentLook Done { get; set; } = DefaultDone();
    public AgentMomentLook Approval { get; set; } = DefaultApproval();
    public AgentMomentLook Question { get; set; } = DefaultQuestion();

    // The moments as the default style has them, set apart from the applications' notices (the user's call, 2026-11-29): a
    // session's start as words alone (level 1); a finished turn, an approval and a question flash with a look of their own for
    // the general level 2's three seconds, each with a sound made for it (NoticeSounds: "finish", "request", "query"), a
    // finished turn glowing green, an approval amber and a question blue where the general look is white (NoticeStyle.Swatches:
    // the colors of the collapsed ring's and the notices page's states), each playing the liquid as well as the glow (the user's
    // call, 2026-12-02).
    private static AgentMomentLook DefaultStart() => new() { Show = AgentShow.Text };
    private static AgentMomentLook DefaultDone() => new() { Show = AgentShow.Flash, Own = true, Look = new() { Liquid = true, Color = "#6CC892", Sound = "finish" } };
    private static AgentMomentLook DefaultApproval() => new() { Show = AgentShow.Flash, Own = true, Look = new() { Liquid = true, Color = "#EDA067", Sound = "request" } };
    private static AgentMomentLook DefaultQuestion() => new() { Show = AgentShow.Flash, Own = true, Look = new() { Liquid = true, Color = "#6FA0F2", Sound = "query" } };

    public bool IsDefault => Id == DefaultId;

    public AgentMomentLook Of(AgentMoment moment) => moment switch
    {
        AgentMoment.Start => Start, AgentMoment.Done => Done, AgentMoment.Approval => Approval, _ => Question
    };

    // The style every tool starts with, its moments as DefaultStart, DefaultDone, DefaultApproval and DefaultQuestion have them.
    public static AgentStyle Default() => new() { Id = DefaultId };

    public AgentStyle Copy() => new() { Id = Id, Name = Name, Start = Start.Copy(), Done = Done.Copy(), Approval = Approval.Copy(), Question = Question.Copy() };

    internal void Normalize()
    {
        Id = (Id ?? "").Trim();
        Name = (Name ?? "").Trim();
        if (Name.Length > MaxName) Name = Name[..MaxName];
        Start ??= DefaultStart(); Done ??= DefaultDone(); Approval ??= DefaultApproval(); Question ??= DefaultQuestion();
        Start.Normalize(); Done.Normalize(); Approval.Normalize(); Question.Normalize();
    }

    // The styles as the settings keep them: the default first and there always, each with an id of its own.
    public static List<AgentStyle> Normalize(List<AgentStyle>? styles)
    {
        var kept = new List<AgentStyle>();
        foreach (var style in styles ?? [])
        {
            if (style is null) continue;
            style.Normalize();
            if (style.Id.Length == 0 || kept.Any(known => known.Id == style.Id)) continue;
            kept.Add(style);
        }
        var first = kept.FirstOrDefault(style => style.IsDefault);
        if (first is null) kept.Insert(0, Default());
        else if (kept[0] != first) { kept.Remove(first); kept.Insert(0, first); }
        return kept;
    }
}
