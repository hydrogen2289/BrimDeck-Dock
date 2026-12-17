using BrimDeck.Core.Agents;

namespace BrimDeck.Core.Notices;

// The notices page's source filter ("全部 / 应用 / Agent / 邮箱"): which of three families a notice belongs to.
public enum NoticeFamily { All, Apps, Agents, Mail }

public static class NoticeFamilies
{
    private static readonly string MailPrefix = NoticeKeys.Internal("mail:");

    // Agents: what a coding tool's hook sent (an approval, a question, a finished turn: AgentKeys.Harness), which the page lists
    // as its session's one row. A Windows notification of a tool's own desktop application is an application's like any other:
    // it belongs to no session. Mail: BrimDeck's own mailboxes (MailAccount.AppKey) and every notice sorted as mail when it arrived
    // (NoticeTimeSources.Classify: web mail sites, Outlook and Windows Mail unless the notice is an event's reminder, the mail
    // programs it knows by name; a brim notice sent as mail). Everything else is an application's.
    public static NoticeFamily Of(Notice notice)
    {
        if (AgentKeys.Harness(notice.ReplaceKey) is not null) return NoticeFamily.Agents;
        if (notice.TimeKind == NoticeTimeKind.Mail || notice.Origin == NoticeOrigin.Internal && notice.AppKey.StartsWith(MailPrefix, StringComparison.Ordinal)) return NoticeFamily.Mail;
        return NoticeFamily.Apps;
    }

    public static bool In(Notice notice, NoticeFamily family) => family == NoticeFamily.All || Of(notice) == family;

    // The choices the filter offers, in order; empty when it would offer only "全部" and "应用", and then shows no filter. A family
    // shows while it is in use: Agents while a tool's hooks are installed or a kept notice is an agent's, Mail while a mailbox is
    // connected or a kept notice is mail.
    public static IReadOnlyList<NoticeFamily> Shown(IEnumerable<Notice> notices, bool agentHooks, bool mailboxes)
    {
        bool agents = agentHooks, mail = mailboxes;
        foreach (var notice in notices)
        {
            if (agents && mail) break;
            switch (Of(notice))
            {
                case NoticeFamily.Agents: agents = true; break;
                case NoticeFamily.Mail: mail = true; break;
            }
        }
        if (!agents && !mail) return [];
        var shown = new List<NoticeFamily> { NoticeFamily.All, NoticeFamily.Apps };
        if (agents) shown.Add(NoticeFamily.Agents);
        if (mail) shown.Add(NoticeFamily.Mail);
        return shown;
    }

    // The family chosen, or "全部" once the filter no longer offers it.
    public static NoticeFamily Settle(NoticeFamily chosen, IReadOnlyList<NoticeFamily> shown) => shown.Contains(chosen) ? chosen : NoticeFamily.All;

    // The filter's words; the settings page of the coding tools uses the same name ("Agent").
    public static string Label(NoticeFamily family) => family switch
    {
        NoticeFamily.Apps => Loc.T("应用", "Apps"),
        NoticeFamily.Agents => Loc.T("Agent", "Agents"),
        NoticeFamily.Mail => Loc.T("邮箱", "Mail"),
        _ => Loc.T("全部", "All")
    };
}
