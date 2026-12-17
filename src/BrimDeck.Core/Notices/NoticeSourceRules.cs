using BrimDeck.Core.Mail;

namespace BrimDeck.Core.Notices;

// Where a notice's source has its row in the settings: the "应用" page for a Windows application, a taskbar-flash chat and a
// program that sends through brim or from WSL; the "邮箱" page for a mailbox. BrimDeck's own features, a coding agent's hook and
// a Windows sender that is not named have none.
public enum NoticeSourcePage { None, Apps, Mail }

// The switches of a source's row in the settings ("岛上提示", "接收"), changed from the settings or from a notice's menu on the
// notices page, so that both change the same thing.
public static class NoticeSourceRules
{
    // agent: the source is a coding agent's hook, whose settings are on the "Agent" page.
    public static NoticeSourcePage PageOf(DeckSettings settings, string appKey, bool agent)
    {
        if (MailAccountOf(settings, appKey) is not null) return NoticeSourcePage.Mail;
        if (agent) return NoticeSourcePage.None;
        return NoticeKeys.OnAppList(appKey) || ProgramSource(appKey) ? NoticeSourcePage.Apps : NoticeSourcePage.None;
    }

    // A coding agent's hook, by what its notices said of it or by the name its harness sends under: its settings are on the
    // "Agent" page, not among the programs.
    public static bool AgentSource(IEnumerable<NoticeKnownApp> known, string appKey)
        => known.Any(app => app.Key == appKey && app.Agent) || Agents.AgentHarnesses.All.Any(harness => appKey == NoticeKeys.Cli(null, harness.Name));

    // A program that sends through brim, from Windows or from WSL.
    public static bool ProgramSource(string appKey) => appKey.StartsWith("cli:", StringComparison.Ordinal) || appKey.StartsWith("wsl:", StringComparison.Ordinal);

    public static MailAccount? MailAccountOf(DeckSettings settings, string appKey) => settings.MailAccounts.FirstOrDefault(account => account.AppKey == appKey);

    // Changes a source's rule, adding it for a source that had none; a rule that no longer differs from having none goes, so the
    // list holds only what the user chose. A rule is what lists a Windows application or a program on the "应用" page, so theirs
    // stays.
    public static void Edit(DeckSettings settings, string appKey, string name, Action<NoticeAppRule> edit)
    {
        var rule = settings.NoticeRule(appKey);
        if (rule is null) { rule = new NoticeAppRule { Key = appKey, Name = name }; settings.NoticeApps.Add(rule); }
        edit(rule);
        if (!NoticeKeys.OnAppList(appKey) && !ProgramSource(appKey) && rule.Enabled && rule.Level == NoticeLevel.Auto && rule.Styles is null && rule.SavedStyles is null && rule.Calls)
            settings.NoticeApps.Remove(rule);
    }

    // "接收": a mailbox's is whether it is connected at all; any other source's is its rule's.
    public static bool Receives(DeckSettings settings, string appKey)
        => MailAccountOf(settings, appKey) is { } account ? account.Enabled : settings.NoticeReceives(appKey);

    public static void SetReceives(DeckSettings settings, string appKey, string name, bool receives)
    {
        if (MailAccountOf(settings, appKey) is { } account) account.Enabled = receives;
        else Edit(settings, appKey, name, rule => rule.Enabled = receives);
    }

    // "岛上提示": off, the notices only go to the notices page (NoticeAppRule.Level Silent).
    public static bool OnIsland(DeckSettings settings, string appKey) => settings.NoticeRule(appKey)?.Level != NoticeLevel.Silent;

    public static void SetOnIsland(DeckSettings settings, string appKey, string name, bool onIsland)
        => Edit(settings, appKey, name, rule => rule.Level = onIsland ? NoticeLevel.Auto : NoticeLevel.Silent);

    // Lists a source on the "应用" page with the defaults, as "添加应用" and "管理来源" do, so that its settings open on its own row.
    public static void List(DeckSettings settings, string appKey, string name)
    {
        if (settings.NoticeRule(appKey) is null && (NoticeKeys.OnAppList(appKey) || ProgramSource(appKey)))
            settings.NoticeApps.Add(new NoticeAppRule { Key = appKey, Name = name });
    }
}
