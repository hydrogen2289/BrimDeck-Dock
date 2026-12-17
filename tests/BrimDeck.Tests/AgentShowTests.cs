using BrimDeck.Core;
using BrimDeck.Core.Agents;
using BrimDeck.Core.Notices;
using BrimDeck.Protocol;

// How a coding agent's moments show on the island by its tool's style (AgentShows), how long its hook waits for an approval or
// a question, the styles' clean-up in the settings, and that a file which still holds the old wait time is read.
internal static class AgentShowTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    public static void Run(Action<string, bool> check)
    {
        Moments(check);
        Levels(check);
        Defaults(check);
        Waits(check);
        StylesAndMigration(check);
    }

    private static Notice Ask(string harness = "claude", bool questions = false, NoticeCategory? category = null, bool awaited = true) => new()
    {
        AppKey = "cli:Claude Code", AppName = "Claude Code", Title = "t", ReplaceKey = AgentKeys.For(harness, "s1"), Level = NoticeLevel.Persistent,
        Category = category ?? (questions ? NoticeCategory.Info : NoticeCategory.Warning), Awaited = awaited,
        Questions = questions ? [new NoticeQuestion { Id = "0", Question = "q" }] : []
    };

    private static Notice Done(string harness = "claude") => new() { AppKey = "cli:Claude Code", AppName = "Claude Code", Title = "t", ReplaceKey = AgentKeysWire.Done(harness, "s1"), Category = NoticeCategory.Success };
    private static Notice Start(string harness = "claude") => new() { AppKey = "cli:Claude Code", AppName = "Claude Code", Title = "t", ReplaceKey = AgentKeys.Start(harness, "s1"), Category = NoticeCategory.Info };

    private static NoticeShow Show(Notice notice, DeckSettings settings, NoticeAppRule? rule = null)
        => AgentShows.Of(notice, rule, settings, T0, AgentShows.LookOf(notice, settings));

    private static DeckSettings With(Action<AgentStyle> edit, string? forTool = "claude")
    {
        var settings = new DeckSettings();
        var style = new AgentStyle { Id = "mine", Name = "Mine" };
        edit(style);
        settings.AgentStyles = [AgentStyle.Default(), style];
        if (forTool is not null) settings.AgentStyleOf[forTool] = "mine";
        settings.Normalize();
        return settings;
    }

    private static void Moments(Action<string, bool> check)
    {
        var toldQuestion = new NoticeMessage { ReplaceId = AgentKeys.For("codeagent", "s"), Category = "info", Wait = true, Holds = true, Questions = [new() { Id = "0", Question = "q" }] };
        var toldApproval = new NoticeMessage { ReplaceId = AgentKeys.For("codex", "s"), Category = "warning", Wait = true, Holds = true };
        AgentAsks.Tell(toldQuestion); AgentAsks.Tell(toldApproval);
        check("AgentShows: moments are classified by key and content, including told-only asks",
            AgentShows.Moment(Done()) == AgentMoment.Done && AgentShows.Moment(Start()) == AgentMoment.Start
            && AgentShows.Moment(Ask()) == AgentMoment.Approval && AgentShows.Moment(Ask(questions: true)) == AgentMoment.Question
            && AgentShows.Moment(toldQuestion) == AgentMoment.Question && AgentShows.Moment(toldApproval) == AgentMoment.Approval
            && AgentShows.Moment(Ask(category: NoticeCategory.Info, awaited: false)) == AgentMoment.Question);
        check("AgentShows: non-agent notices have no moment or custom look",
            AgentShows.Moment(new Notice { ReplaceKey = "x" }) is null && AgentShows.LookOf(new Notice { ReplaceKey = "agentx" }, new DeckSettings()) is null);
    }

    private static void Levels(Action<string, bool> check)
    {
        var own = new NoticeStyle { Seconds = 7, Liquid = true, Light = false, Color = "#6CC892", Sound = "" };
        foreach (var show in new[] { AgentShow.None, AgentShow.Flash, AgentShow.Stay, AgentShow.Text })
            foreach (var mine in new[] { false, true })
            {
                var settings = With(style => style.Approval = new AgentMomentLook { Show = show, Own = mine, Look = own.Copy(), StaySeconds = 300 });
                settings.NoticeStaySeconds = 45;
                var shown = Show(Ask(), settings);
                var level = show switch { AgentShow.None => NoticeLevel.Silent, AgentShow.Flash => NoticeLevel.Glow, AgentShow.Text => NoticeLevel.Plain, _ => NoticeLevel.Persistent };
                bool ownLook = mine && show != AgentShow.Text;
                bool styled = ownLook
                    ? shown.Style.Seconds == 7 && shown.Style.Liquid && !shown.Style.Light && shown.Style.Color == "#6CC892" && shown.Style.Sound == ""
                    : ReferenceEquals(shown.Style, settings.NoticeStyles.For(level));
                var stay = TimeSpan.FromSeconds(ownLook ? 300 : 45);
                var island = show switch { AgentShow.None => TimeSpan.Zero, AgentShow.Flash or AgentShow.Text => TimeSpan.FromSeconds(shown.Style.Seconds), _ => stay };
                check($"AgentShows: Show={show} Own={mine} resolves level, look and stay",
                    shown.Level == level && styled && shown.Stay == stay && shown.OnIsland == island
                    && AgentShows.Shows(settings.AgentStyleFor("claude").Approval, null) == (show != AgentShow.None));
            }
        var staying = With(style => { style.Done = new() { Show = AgentShow.Stay }; style.Start = new() { Show = AgentShow.Flash }; });
        var gone = Ask(); gone.SourcePresent = false;
        check("AgentShows: done/start follow style and a resolved ask drops back to flash",
            Show(Done(), staying).Level == NoticeLevel.Persistent && Show(Start(), staying).Level == NoticeLevel.Glow
            && Show(gone, new DeckSettings()).Level == NoticeLevel.Glow);
        var silenced = new NoticeAppRule { Key = "cli:Claude Code", Level = NoticeLevel.Silent };
        var appLooks = new NoticeAppRule { Key = "cli:Claude Code", Styles = new NoticeLevelStyles { Flash = new() { Seconds = 9 } } };
        var generalDone = With(style => style.Done = new() { Show = AgentShow.Flash });
        check("AgentShows: application rules silence or supply general looks when the moment has no own look",
            Show(Ask(), new DeckSettings(), silenced).Level == NoticeLevel.Silent && Show(Done(), staying, silenced).Level == NoticeLevel.Silent
            && !AgentShows.Shows(new AgentMomentLook { Show = AgentShow.Stay }, silenced)
            && Show(Done(), generalDone, appLooks).Style.Seconds == 9
            && AgentShows.Shows(new AgentMomentLook { Show = AgentShow.Flash }, appLooks));
        var waited = Ask(); waited.Timeout = TimeSpan.FromMinutes(30);
        var shortWait = Ask(); shortWait.Timeout = TimeSpan.FromSeconds(12);
        check("AgentShows: hook wait timeout does not alter agent stay duration",
            Show(waited, new DeckSettings()).Stay == TimeSpan.FromSeconds(60) && Show(shortWait, new DeckSettings()).Stay == TimeSpan.FromSeconds(60));
    }

    private static void Defaults(Action<string, bool> check)
    {
        var saved = new DeckSettings();
        saved.AgentStyles[0].Approval.Look.Color = "#F0A35E"; saved.AgentStyles[0].Question.Look.Color = "#6e9cf0";
        saved.NoticeStyles.Stay.Color = "#EF6A6A"; saved.NoticeStyles.Flash.Color = "#123456"; saved.AgentStyles[0].Done.Look.Color = "#98DBB0";
        saved.Normalize();
        check("NoticeStyle: legacy swatch colors migrate to soft equivalents while custom colors stay",
            saved.AgentStyles[0].Approval.Look.Color == "#EDA067" && saved.AgentStyles[0].Question.Look.Color == "#6FA0F2"
            && saved.NoticeStyles.Stay.Color == "#EC7B7B" && saved.NoticeStyles.Flash.Color == "#123456" && saved.AgentStyles[0].Done.Look.Color == "#6CC892");
        var settings = new DeckSettings();
        settings.Normalize();
        check("AgentShows: unknown tools fall back to default style and non-agent notices honor sender timeout",
            Show(Done(), settings).Level == NoticeLevel.Glow && Show(Start(), settings).Level == NoticeLevel.Plain
            && With(_ => { }).AgentStyleFor("hand-made").IsDefault && AgentShows.LookOf(Done("hand-made"), With(style => style.Done = new() { Show = AgentShow.None })) is { Show: AgentShow.Flash }
            && AgentShows.General(new Notice { Level = NoticeLevel.Persistent, Timeout = TimeSpan.FromSeconds(12) }, null, settings, T0).Stay == TimeSpan.FromSeconds(12));
    }

    private static NoticeMessage Asked(string harness, bool holds, bool questions = false) => new()
    {
        Type = NoticeTypes.Notify, ReplaceId = AgentKeys.For(harness, "s"), Wait = true, Holds = holds ? true : null, Category = questions ? "info" : "warning",
        Questions = questions ? [new() { Id = "0", Question = "q", Options = [new() { Key = "0", Label = "a" }] }] : null
    };

    private static void Waits(Action<string, bool> check)
    {
        var settings = new DeckSettings { NoticeStaySeconds = 90 };
        settings.Normalize();
        settings.AgentStyles[0].Approval = new() { Show = AgentShow.Stay };
        settings.AgentStyles[0].Question = new() { Show = AgentShow.Stay };
        check("AgentShows.Wait: non-agent, non-waiting, or non-ask notices return null",
            AgentShows.Wait(settings, new NoticeMessage { ReplaceId = "x", Wait = true }, null) is null
            && AgentShows.Wait(settings, new NoticeMessage { ReplaceId = AgentKeys.For("codex", "s") }, null) is null
            && AgentShows.Wait(settings, new NoticeMessage { ReplaceId = AgentKeysWire.Done("codex", "s"), Wait = true }, null) is null);
        var hidden = With(style => style.Approval = new AgentMomentLook { Show = AgentShow.None }, "codex");
        hidden.AgentApprovalsHeld.Add("codex");
        check("AgentShows.Wait: holding tool falls back to Tell when unchosen, hidden, or silenced",
            AgentShows.Wait(settings, Asked("codex", holds: true), null) is { Kind: AgentWaitKind.Tell }
            && AgentShows.Wait(hidden, Asked("codex", true), null) is { Kind: AgentWaitKind.Tell }
            && AgentShows.Wait(settings, Asked("codex", true), new NoticeAppRule { Level = NoticeLevel.Silent }) is { Kind: AgentWaitKind.Tell });
        settings.AgentApprovalsHeld.Add("codex");
        settings.AgentQuestionsHeld.Add("codeagent");
        var flashing = With(style => style.Approval = new AgentMomentLook { Show = AgentShow.Flash, Own = true, Look = new NoticeStyle { Seconds = 6 } }, "codex");
        flashing.AgentApprovalsHeld.Add("codex");
        var ownStay = With(style => style.Approval = new AgentMomentLook { Show = AgentShow.Stay, Own = true, StaySeconds = 600 }, "codex");
        ownStay.AgentApprovalsHeld.Add("codex");
        var longest = new AgentWait(AgentWaitKind.Answer, TimeSpan.FromMilliseconds(NoticeProtocol.MaxTimeoutMs));
        check("AgentShows.Wait: chosen or unknown holding tool waits until answered, however long the notice is on the island",
            AgentShows.Wait(settings, Asked("codex", holds: true), null) == longest
            && AgentShows.Wait(settings, Asked("codeagent", holds: true, questions: true), null) == longest
            && AgentShows.Wait(flashing, Asked("codex", true), null) == longest && AgentShows.Wait(ownStay, Asked("codex", true), null) == longest
            && AgentShows.Wait(settings, Asked("hand-made", holds: true), null) == longest
            && longest.For < TimeSpan.FromSeconds(AgentHarnesses.WaitingTimeoutSeconds));
        check("AgentShows.Wait: non-holding tool always waits up to protocol max",
            AgentShows.Wait(settings, Asked("claude", holds: false), null) == longest
            && AgentShows.Wait(With(style => style.Approval = new AgentMomentLook { Show = AgentShow.None }), Asked("claude", holds: false), null) == longest);
    }

    private static void StylesAndMigration(Action<string, bool> check)
    {
        string start = AgentKeys.Start("codex", "abc:1");
        check("AgentKeys: start and done keys round-trip without colliding with ask keys",
            start == "agent-start:codex:abc:1" && AgentKeys.Harness(start) == "codex" && AgentKeys.Ask(start) is null && AgentKeys.Started(start) == ("codex", "abc:1")
            && AgentKeys.Done(AgentKeysWire.Done("cursor", "x")) == ("cursor", "x") && AgentKeys.Started(AgentKeys.For("codex", "x")) is null);

        var look = new AgentMomentLook { Show = (AgentShow)9, StaySeconds = 100, Look = null!, Own = true };
        var style = new AgentStyle { Id = "  a  ", Name = new string('n', 60), Start = null!, Done = null!, Approval = null!, Question = look };
        var styles = AgentStyle.Normalize([null!, style, new AgentStyle { Id = "a" }, new AgentStyle { Id = "" }, new AgentStyle { Id = AgentStyle.DefaultId, Name = "x" }]);
        var settings = new DeckSettings
        {
            AgentStyles = [new AgentStyle { Id = "b" }],
            AgentStyleOf = new() { ["codex"] = "b", ["cursor"] = AgentStyle.DefaultId, ["kimi"] = "missing", [""] = "b" }
        };
        settings.Normalize();
        check("AgentStyle.Normalize: cleans ids/names/moments/tool mappings and defaults empty list",
            styles.Count == 2 && styles[0].IsDefault && styles[1].Id == "a" && styles[1].Name.Length == AgentStyle.MaxName
            && look.Show == AgentShow.None && look.StaySeconds == 120 && look.Look is not null
            && AgentStyle.Normalize(null) is [{ IsDefault: true }]
            && settings.AgentStyleOf.Count == 1 && settings.AgentStyleFor("codex").Id == "b" && settings.AgentStyleFor("kimi").IsDefault);

        // Removed AgentWaitMinutes setting is ignored without breaking older settings files.
        var old = SettingsMigrations.Parse("""{"AppVersion":"1.3.3","AgentWaitMinutes":10,"NoticeStaySeconds":90}""");
        var read = SettingsMigrations.Read(old, new Version(1, 3, 3), out _);
        check("DeckSettings: legacy AgentWaitMinutes field is ignored cleanly on read",
            read.NoticeStaySeconds == 90 && typeof(DeckSettings).GetProperty("AgentWaitMinutes") is null && !Profiles.GlobalKeys.Contains("AgentWaitMinutes"));
    }
}
