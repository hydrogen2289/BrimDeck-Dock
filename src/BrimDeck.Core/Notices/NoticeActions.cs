using BrimDeck.Protocol;

namespace BrimDeck.Core.Notices;

// Which of a notice's buttons show on the collapsed island. BrimDeck decides this by how the panel opens, not by the notice's
// level (dev-docs/brim-cli.md): where the pointer resting on the island opens the panel at once, a button there could not be
// reached before the panel covers it, and the notices page has the buttons anyway. DeckSettings.NoticeHoverStays keeps the
// panel closed while a notice shows, so that its buttons can be reached however short the delay. A coding agent's approval or
// question shows its buttons however the panel opens: resting on it then opens the panel only after HoverDelayForButtons.
public static class NoticeActions
{
    // With the panel opening on hover, the delay from which the island shows buttons, in milliseconds: time enough to reach one.
    public const int HoverDelayForButtons = 500;
    // Buttons the island shows at most; the notices page shows them all.
    public const int IslandLimit = 2;
    // The room the words keep beside the buttons, in DIPs before the island's scale: with less, a button goes. Enough for a few
    // characters, which scroll: the island keeps its size, and on a narrow one the button is what must stay in reach.
    public const double WordsRoom = 48;
    // A button's label at most, in DIPs before the island's scale; a longer one ends in an ellipsis.
    public const double LabelRoom = 96;

    // Options of a question the island offers as buttons at most; a question with more is answered on the notices page.
    public const int OptionLimit = 3;

    // Whether the island shows buttons at all: the panel opens on a click, or on hover after a delay long enough, or hovering a
    // notice does not open it (DeckSettings.NoticeHoverStays), or a coding agent waits for an approval or an answer (ask);
    // never on the indicator, which has no room, nor for a notice that only takes a part's place.
    public static bool OnIsland(bool clickToExpand, int openDelayMs, IslandForm form, bool inPart, bool hoverStays = false, bool ask = false)
        => form != IslandForm.Line && !inPart && (ask || clickToExpand || hoverStays || openDelayMs >= HoverDelayForButtons);

    // How long the pointer rests on a notice before the panel opens, in milliseconds: the setting's delay, and for a coding agent's
    // approval or question (ask) at least HoverDelayForButtons, so that its buttons on the island can be reached.
    public static int HoverDelay(int openDelayMs, bool ask) => ask ? Math.Max(openDelayMs, HoverDelayForButtons) : openDelayMs;

    // Whether resting on a notice leaves the panel closed: the switch is on and the notice can show its buttons there.
    public static bool HoverStays(bool hoverStays, IslandForm form, bool inPart) => hoverStays && form != IslandForm.Line && !inPart;

    // Sender: one of the notice's own (Action). CopyCode and OpenApp: BrimDeck's own, for a verification code it recognized and
    // for a source application it can open. Choice: an option of the notice's question, which answers it (Answer). Page: opens
    // the notices page on the notice, where questions the island cannot answer have their form.
    public enum ButtonKind { Sender, CopyCode, OpenApp, Choice, Page }

    // Short: a shorter label for where the whole one does not fit (a narrow island); null when there is none.
    public sealed record Button(ButtonKind Kind, string Label, NoticeAction? Action = null, bool Primary = false, string? Short = null, NoticeAnswer? Answer = null);

    // The buttons of a coding agent's approval: the sender's main button and its first other one ("允许", "拒绝"). What it offers
    // beyond them (a rule, a mode, handing it back to the tool) is on the notices page, under "更多".
    public static IReadOnlyList<Button> ForApproval(IReadOnlyList<NoticeAction> sender) => Pick(sender, hasCode: false, canOpen: false);

    // The buttons of a sender's questions: one per option of a single question that takes one option and has OptionLimit at most,
    // each answering it alone; for anything else (several questions, several picks, more options, none) one button that opens the
    // notices page, where every question has its form and its box for words of the user's own.
    public static IReadOnlyList<Button> ForQuestions(IReadOnlyList<NoticeQuestion> questions)
    {
        if (questions is [{ MultiSelect: not true, Options: { Count: > 0 and <= OptionLimit } options } only])
            return [.. options.Select(option => new Button(ButtonKind.Choice, option.Label, Answer: new NoticeAnswer { Id = only.Id, Keys = [option.Key] }))];
        return [AnswerOnPage];
    }

    // The button that opens the notices page to answer there.
    public static Button AnswerOnPage => new(ButtonKind.Page, Loc.T("去回答", "Answer"), Primary: true);

    // The buttons for the island, in order: the sender's main button, its others, copying a verification code, opening the
    // source application; at most limit. sender: the notice's buttons that can still do something (NoticeCenter.Buttons).
    public static IReadOnlyList<Button> Pick(IReadOnlyList<NoticeAction> sender, bool hasCode, bool canOpen, int limit = IslandLimit)
    {
        var buttons = new List<Button>();
        foreach (var action in sender.OrderByDescending(action => action.Primary)) buttons.Add(new(ButtonKind.Sender, action.Label, action, action.Primary));
        if (hasCode) buttons.Add(new(ButtonKind.CopyCode, Loc.T("复制验证码", "Copy code"), Short: Loc.T("复制", "Copy")));
        if (canOpen) buttons.Add(new(ButtonKind.OpenApp, Loc.T("打开", "Open")));
        // Without a main button of the sender's, the first one is drawn as the main one.
        if (buttons.Count > 0 && !buttons[0].Primary) buttons[0] = buttons[0] with { Primary = true };
        return buttons.Count > limit ? buttons.GetRange(0, Math.Max(0, limit)) : buttons;
    }

    // How many of the buttons show, by their widths: all while the words keep their room, else the first alone, else none.
    public static int Fit(IReadOnlyList<double> widths, double gap, double available, double wordsRoom)
    {
        if (widths.Count == 0) return 0;
        double all = widths.Sum() + gap * widths.Count;
        if (available - all >= wordsRoom) return widths.Count;
        return available - widths[0] - gap >= wordsRoom ? 1 : 0;
    }
}

// The backlight of a notice that stays until handled, when the notice itself says or implies one: the sender's own color, else
// one for a warning, an error or a success. Null leaves it to the level's style (NoticeStyle.Color).
public static class NoticeTones
{
    // The swatches of the settings (NoticeStyle.Swatches) that read as a warning, an error and a success.
    public const string Warning = "#EDA067", Error = "#EC7B7B", Success = "#6CC892";

    public static string? Glow(Notice notice) => notice.Glow ?? notice.Category switch
    {
        NoticeCategory.Warning => Warning, NoticeCategory.Error => Error, NoticeCategory.Success => Success, _ => null
    };
}
