using System.Diagnostics;
using BrimDeck.Core;
using BrimDeck.Core.Notices;

// Verification codes in notices: recognition & false-positive filtering, spans/masking, spoken/history safety, ReDoS guard, and settings.
internal static class NoticeCodeTests
{
    public static void Run(string root, Action<string, bool> check)
    {
        string language = Loc.Language;
        Loc.Use(Loc.Chinese);
        try
        {
            Detect(check);
            SpansAndWords(check);
            Adversarial(check);
            Setting(root, check);
        }
        finally { Loc.Use(language); }
    }

    private static void Detect(Action<string, bool> check)
    {
        (string? Title, string? Body, string? Expected)[] examples =
        [
            ("95588", "【工商银行】验证码：482910", "482910"),
            ("", "123456 is your Facebook code", "123456"),
            ("", "请验证您的新邮箱\n\n720394\n", "720394"),
            ("", "Your Lyft code: 503 918\n\n@ride.example.com #503918", "503918"),
            ("验证码 K7Q2-9XMP", "", "K7Q2-9XMP"),
            ("", "G-583920 is your Google verification code.", "583920"),
            ("", "認証コードは 592013 です。", "592013"),
            ("和风天气用户中心", "我们需要验证你的电子邮件地址，请将下列6位数字输入到验证页面。\n580620 上述6位数字的有效期为30分钟。", "580620"),
            ("", "您的账号 ID：10293847 已完成实名认证。", null),
            ("", "Your verification code is 4821.50", null),
            ("", "Error code: 403921. Please try again later.", null),
            ("", "Verification code: QXTRPA\nSecurity code: JZKWRT", null),
            (null, null, null),
        ];
        foreach (var (title, body, expected) in examples)
            check($"Verification code to copy from {title} {body}", VerificationCode.Find(title, body)?.CopyText == expected);
    }

    private static Notice Note(string title, string body) => new() { AppKey = "windows:Chat", AppName = "Chat", Title = title, Body = body };

    private static void SpansAndWords(Action<string, bool> check)
    {
        string body = "您的验证码是：834921，请勿泄露";
        var hit = VerificationCode.Find("", body)!;
        var title = VerificationCode.Find("验证码 K7Q2-9XMP", "")!;
        string wide = "验证码：８３４９２１", zero = "验证码：83\u200B4921";
        var full = VerificationCode.Find("", wide)!;
        var hidden = VerificationCode.Find("", zero)!;
        check("Spans & Mask: masks body/title/full-width/zero-width codes and ignores invalid spans",
            !hit.InTitle && VerificationCode.Mask(body, hit.Start, hit.Length) == "您的验证码是：••••••，请勿泄露"
            && title.InTitle && "验证码 K7Q2-9XMP".Substring(title.Start, title.Length) == "K7Q2-9XMP"
            && full.Code == "834921" && VerificationCode.Mask(wide, full.Start, full.Length) == "验证码：••••••"
            && VerificationCode.Mask(zero, hidden.Start, hidden.Length) == "验证码：•••••••"
            && VerificationCode.Mask("abc", 2, 5) == "abc" && VerificationCode.Mask("abc", -1, 1) == "abc");

        var notice = Note("验证码 482913", "您的验证码是：482913，请勿泄露。");
        var on = NoticeCodes.Words(notice, true);
        var off = NoticeCodes.Words(notice, false);
        var two = NoticeCodes.Words(Note("", "验证码 111111。备用验证码 222222"), true);
        notice.Body = "没有了";
        check("Words: hides all codes when enabled, leaves spoken output free of digits/dots, and re-evaluates on mutation",
            on is { Title: "验证码 ••••••", Body: "您的验证码是：••••••，请勿泄露。", Hit.Code: "482913" }
            && !on.SpokenBody.Contains('•') && !on.SpokenBody.Contains("482913") && on.SpokenBody.Contains("验证码已隐藏")
            && off is { HasCode: false } && off.Body == "您的验证码是：482913，请勿泄露。"
            && two.Body == "验证码 ••••••。备用验证码 ••••••"
            && NoticeCodes.Words(notice, true) is { Body: "没有了", Title: "验证码 ••••••" });

        var live = Note("", "验证码 654321");
        var saved = NoticeCodes.ForHistory(live, true);
        var window = Note("银行", "您的验证码是：482913");
        check("History & Presented: masks saved copy without mutating live notice and respects CodeMask modes",
            saved.Body == "验证码 ••••••" && live.Body == "验证码 654321" && !ReferenceEquals(saved, live)
            && ReferenceEquals(NoticeCodes.ForHistory(live, false), live) && NoticeCodes.Words(saved, true) is { HasCode: false }
            && NoticeText.Presented(window, CodeMask.Dots).Summary == "您的验证码是：••••••"
            && NoticeText.Presented(window).Summary == "您的验证码是：482913"
            && !NoticeText.Presented(window, CodeMask.Spoken).Summary.Contains("482913"));
    }

    private static void Adversarial(Action<string, bool> check)
    {
        var texts = new (string Name, string Title, string Body)[]
        {
            ("keyword and spaces", "", string.Concat(Enumerable.Repeat("验证码 1 ", 400_000))),
            ("hyphens", "", string.Concat(Enumerable.Repeat("a-", 500_000))),
            ("groups", "验证码", string.Concat(Enumerable.Repeat("123 456 ", 500_000))),
            ("full body of codes", "", string.Concat(Enumerable.Repeat("A1B2C3 ", 570)) + "verification code"),
            ("one long line", "otp", string.Concat(Enumerable.Repeat("1234 ", 800)) + "code: 123456"),
        };
        var slow = new List<string>();
        foreach (var (name, title, body) in texts)
        {
            var clock = Stopwatch.StartNew();
            VerificationCode.Find(title, body);
            NoticeCodes.Words(title, body);
            clock.Stop();
            if (clock.ElapsedMilliseconds > 2000) slow.Add(name + " " + clock.ElapsedMilliseconds + " ms");
        }
        check("Adversarial: pathological inputs stay within time bound and ignore text past MaxBody"
            + (slow.Count > 0 ? ": " + string.Join(", ", slow) : ""),
            slow.Count == 0 && VerificationCode.Find("", new string(' ', VerificationCode.MaxBody) + "验证码 834921") is null);
    }

    private static void Setting(string root, Action<string, bool> check)
    {
        var store = new SettingsStore(Path.Combine(root, "notice-code-settings"), "1.2.0");
        var legacy = store.Load();
        var notice = new Notice { Title = "GitHub", Body = "你的验证码是 482913，10 分钟内有效。" };
        store.Save(new DeckSettings { NoticeCodeCopy = false });
        bool copyOff = !store.Load().NoticeCodeCopy;
        store.Save(new DeckSettings { NoticeCodes = true });
        var back = store.Load();
        check("Settings: defaults, CodesHidden gating, and SettingsStore round-trip",
            new DeckSettings() is { NoticeCodeCopy: true, NoticeCodes: false, CodesHidden: false }
            && new DeckSettings { NoticeCodes = true }.CodesHidden && !new DeckSettings { NoticeCodes = true, NoticeCodeCopy = false }.CodesHidden
            && legacy is { NoticeCodeCopy: true, NoticeCodes: false }
            && NoticeCodes.Code(notice, true)?.CopyText == "482913" && NoticeCodes.Code(notice, false) is null
            && copyOff && back.NoticeCodes);
    }
}
