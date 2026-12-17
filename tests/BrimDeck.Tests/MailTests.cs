using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BrimDeck.Core;
using BrimDeck.Core.Mail;
using BrimDeck.Core.Notices;

// The mailboxes: the listed mail services and what an address makes of them, a new message as a notice, the Microsoft sign-in's
// parts, and the watch itself against a small IMAP server on this PC (what it reports, what it leaves alone, how it comes back).
internal static class MailTests
{
    public static async Task Run(Action<string, bool> check)
    {
        Providers(check);
        Notices(check);
        Microsoft(check);
        Proxy(check);
        await Watching(check);
        await FullBodies(check);
        await Failures(check);
    }

    // A mailbox is asked of the system proxy as https://host:port, so the HTTPS proxy and its bypass list apply; a bypassed host,
    // or a proxy MailKit cannot speak, means a direct connection.
    private static void Proxy(Action<string, bool> check)
    {
        var system = new FakeProxy();
        var gmail = MailProxy.For(system, "imap.gmail.com", 993);
        var socks = MailProxy.For(new FakeProxy(new Uri("socks5://127.0.0.1:7891")), "imap.gmail.com", 993);
        check("Mail proxy: asks for the mailbox as an HTTPS address, uses the proxy it names, and connects directly to a bypassed host",
            gmail is MailKit.Net.Proxy.HttpProxyClient { ProxyHost: "127.0.0.1", ProxyPort: 7890 } && system.Asked.Contains("https://imap.gmail.com:993/")
            && socks is MailKit.Net.Proxy.Socks5Client { ProxyPort: 7891 }
            && MailProxy.For(system, "imap.qq.com", 993) is null
            && MailProxy.For(new FakeProxy(new Uri("ftp://127.0.0.1:21")), "imap.gmail.com", 993) is null);
    }

    private sealed class FakeProxy(Uri? address = null) : IWebProxy
    {
        private readonly Uri _address = address ?? new Uri("http://127.0.0.1:7890");
        public readonly List<string> Asked = [];
        public ICredentials? Credentials { get; set; }
        // Like WebProxy: an address for every https request, bypassed ones included; nothing for any other scheme.
        public Uri? GetProxy(Uri destination) { Asked.Add(destination.AbsoluteUri); return destination.Scheme == Uri.UriSchemeHttps ? _address : null; }
        public bool IsBypassed(Uri host) => host.Host.EndsWith("qq.com", StringComparison.Ordinal);
    }

    private static void Providers(Action<string, bool> check)
    {
        var netease = MailProviders.Find(MailProviders.NetEase);
        var vip = MailProviders.Find(MailProviders.NetEaseVip);
        var work = MailProviders.Find(MailProviders.NetEaseWork);
        check("Mail: maps address domains to services (including free vs paid NetEase) and rejects malformed addresses",
            MailProviders.ForAddress("someone@QQ.com")?.Id == MailProviders.Qq && MailProviders.ForAddress("a@foxmail.com")?.Id == MailProviders.Qq
            && MailProviders.ForAddress("a@126.com")?.Id == MailProviders.NetEase && MailProviders.ForAddress("a@vip.163.com")?.Id == MailProviders.NetEaseVip
            && MailProviders.ForAddress("a@188.com")?.Id == MailProviders.NetEaseVip && MailProviders.ForAddress("a@hotmail.com")?.Id == MailProviders.Outlook
            && MailProviders.ForAddress("a@yandex.ru")?.Id == MailProviders.Yandex && MailProviders.ForAddress("a@example.com") is null
            && MailProviders.Domain("someone") is null && MailProviders.Domain("@qq.com") is null && MailProviders.Domain("a b@qq.com") is null);

        check("Mail: resolves per-domain hosts, multi-host fallback, username rules, and host validation",
            MailProviders.HostFor(netease, "a@126.com") == "imap.126.com" && MailProviders.HostFor(vip, "a@188.com") == "imap.188.com"
            && MailProviders.HostsFor(work, "a@company.com").SequenceEqual(["imaphz.qiye.163.com", "imap.qiye.163.com"])
            && new MailAccount { Provider = MailProviders.NetEaseWork, Address = "a@company.com", Host = "imap.qiye.163.com" }.Endpoint()?.Host == "imap.qiye.163.com"
            && new MailAccount { Provider = MailProviders.NetEaseWork, Address = "a@company.com", Host = "imap.example.com" }.Endpoint()?.Host == "imaphz.qiye.163.com"
            && MailProviders.UserFor(MailProviders.Find(MailProviders.ICloud), "john@icloud.com") == "john"
            && MailProviders.UserFor(MailProviders.Find(MailProviders.Yandex), "ivan@yandex.ru") == "ivan"
            && MailProviders.UserFor(MailProviders.Find(MailProviders.Gmail), " john@gmail.com ") == "john@gmail.com"
            && MailProviders.Host(" IMAP.Example.com ") == "imap.example.com" && MailProviders.Host("imap.example.com:993") is null
            && MailProviders.Host("https://imap.example.com") is null && MailProviders.Host("") is null);

        check("Mail: catalog ids and domains are unique, hosts are valid, and URLs use https",
            MailProviders.All.SelectMany(p => p.Domains).GroupBy(d => d).All(g => g.Count() == 1)
            && MailProviders.All.Select(p => p.Id).Distinct().Count() == MailProviders.All.Count
            && MailProviders.All.Where(p => p.Id != MailProviders.Custom).All(p => MailProviders.Host(p.Host) == p.Host && p.WebMail.StartsWith("https://"))
            && MailProviders.All.All(p => p.CodePage.Length == 0 || p.CodePage.StartsWith("https://"))
            && !MailProviders.Listed.Any(p => p.Id == MailProviders.Custom));

        var recognized = MailProviders.Choose(" Someone@Foxmail.com ");
        var unknown = MailProviders.Choose("lin.chen@company.com");
        check("Mail picker: recognizes addresses, filters by Chinese/English name or domain, and excludes Custom",
            recognized is { Address: true, Domain: "foxmail.com", Match.Id: MailProviders.Qq } && recognized.Shown.Count == MailProviders.All.Count - 1
            && unknown is { Address: true, Domain: "company.com", Match: null }
            && MailProviders.Choose("name@qq") is { Address: false, Match: null }
            && MailProviders.Choose("网易").Shown.Select(p => p.Id).SequenceEqual([MailProviders.NetEase, MailProviders.NetEaseVip, MailProviders.NetEaseWork])
            && MailProviders.Choose("HOTMAIL").Shown.Select(p => p.Id).SequenceEqual([MailProviders.Outlook])
            && MailProviders.Choose("zzz-nothing").Shown.Count == 0 && MailProviders.Choose(null) is { Address: false, Match: null }
            && !MailProviders.Choose("imap").Shown.Any(p => p.Id == MailProviders.Custom));

        var account = new MailAccount { Provider = MailProviders.ICloud, Address = "john@icloud.com" };
        check("Mail: listed and custom endpoints resolve host/port/TLS/username overrides",
            account.Endpoint() is { Host: "imap.mail.me.com", Port: 993, UserName: "john", Tls: true }
            && new MailAccount { Provider = MailProviders.Custom, Address = "a@example.com" }.Endpoint() is null
            && new MailAccount { Provider = MailProviders.Custom, Address = "a@example.com", Host = "imap.example.com", UserName = " e1234567 " }.Endpoint() is { Host: "imap.example.com", UserName: "e1234567" }
            && new MailAccount { Provider = MailProviders.Custom, Address = "a@example.com", Host = "imap.example.com", UserName = "  " }.Endpoint()?.UserName == "a@example.com");

        var settings = new DeckSettings();
        var id = Guid.NewGuid();
        settings.MailAccounts = [new() { Id = id, Provider = "qq", Address = " a@qq.com " }, new() { Id = id, Provider = "qq", Address = "b@qq.com" },
            new() { Provider = "later-service", Address = "c@example.com", Host = "IMAP.example.com" }, new() { Provider = "qq", Address = "" }];
        settings.Normalize();
        bool cleaned = settings.MailAccounts.Count == 2 && settings.MailAccounts[0].Address == "a@qq.com"
            && settings.MailAccounts[1] is { Provider: MailProviders.Custom, Host: "imap.example.com" };
        settings.MailAccounts = [.. Enumerable.Range(0, 20).Select(i => new MailAccount { Provider = "qq", Address = $"a{i}@qq.com" })];
        settings.Normalize();
        var json = JsonSerializer.Serialize(settings);
        var read = JsonSerializer.Deserialize<DeckSettings>(json)!;
        check("Mail: settings normalize/preserve unlimited accounts globally without serializing secrets",
            cleaned && settings.MailAccounts.Count == 20 && read.MailAccounts.Count == 20
            && !Profiles.IsProfileKey(nameof(DeckSettings.MailAccounts))
            && !JsonSerializer.Serialize(settings.MailAccounts[0]).Contains("assword", StringComparison.OrdinalIgnoreCase)
            && new MailAccount { Address = "a@qq.com", Secret = Guid.NewGuid() }.Signature != new MailAccount { Address = "a@qq.com", Secret = Guid.NewGuid() }.Signature);
    }

    private static void Notices(Action<string, bool> check)
    {
        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var account = new MailAccount { Provider = MailProviders.Qq, Address = "me@qq.com" };
        var notice = MailNotices.Notice(account, new MailMessage(7, 42, "GitHub", "noreply@github.com", "Your code", "Verification code: 482913", now.AddSeconds(-20)), now);
        check("Mail notice: formats sender/subject/body/webmail action/icon and supports verification code detection",
            notice is { Origin: NoticeOrigin.Internal, Title: "GitHub", Body: "Your code\nVerification code: 482913", Context: "me@qq.com", IconRef: "brand:mail-qq", Missed: false }
            && notice.Timing?.Kind == NoticeTimeKind.Mail && notice.InstanceKey == $"mail:{account.Id:N}:7:42"
            && notice.Actions is [{ Kind: NoticeActionKind.Open, Value: "https://wx.mail.qq.com/" }]
            && VerificationCode.Find(notice.Title, notice.Body) is not null);

        var whole = MailNotices.Notice(account, new MailMessage(7, 43, "GitHub", "noreply@github.com", "Report", "First line", now, "First line\n\nSecond paragraph"), now);
        string longText = new string('a', MailNotices.MaxText - 1) + "😀" + "tail";
        var cut = MailNotices.Notice(account, new MailMessage(7, 44, "GitHub", "noreply@github.com", "Long", "aaa", now, longText), now);
        var empty = MailNotices.Notice(account, new MailMessage(7, 45, "GitHub", "noreply@github.com", "Empty", "", now, ""), now);
        check("Mail notice: keeps the whole text read with the message and marks it whole; a longer text is cut and read on opening",
            whole is { Body: "Report\nFirst line\n\nSecond paragraph" } && whole.InstanceKey == $"mail:{account.Id:N}:7:43" + MailNotices.WholeMark
            && cut.InstanceKey == $"mail:{account.Id:N}:7:44" && cut.Body == "Long\n" + new string('a', MailNotices.MaxText - 1) + "…"
            && empty is { Body: "Empty" } && empty.InstanceKey.EndsWith(MailNotices.WholeMark, StringComparison.Ordinal));

        var bare = MailNotices.Notice(new MailAccount { Provider = MailProviders.Custom, Address = "me@example.com", Host = "imap.example.com" }, new MailMessage(1, 1, "", "a@b.c", "", "", now.AddHours(-2)), now);
        check("Mail notice: custom/empty sender falls back to address, domain, envelope icon, and marks old mail Missed",
            bare is { Title: "a@b.c", AppName: "example.com", IconRef: MailProviders.EnvelopeIcon, Actions.Count: 0, Missed: true } && bare.Body.Length > 0);

        var hub = new NoticeHub(_ => null, _ => true);
        var outcome = hub.Receive(notice, now);
        check("Mail notice: hub accepts, deduplicates, and records late mail without presenting",
            outcome is { Receipt: NoticeReceipt.Accepted, Present: true, Notice.TimeKind: NoticeTimeKind.Mail }
            && hub.Receive(notice, now).Receipt != NoticeReceipt.Accepted && hub.Notices.Count == 1
            && hub.Receive(bare, now) is { Receipt: NoticeReceipt.Accepted, Present: false });

        check("Mail preview: collapses whitespace and truncates long text",
            MailWatch.Preview("  Hello   there \r\n\r\n\r\n  second\tline  ") == "Hello there\nsecond line"
            && MailWatch.Preview(null) == "" && MailWatch.Preview(new string('a', 1000)).Length == MailWatch.MaxPreview + 1);
        check("Mail text: drops trailing spaces and closes up runs of blank lines",
            MailWatch.Tidy("\r\n  Hi  \r\n\r\n\r\n \r\n  next\t\r\nlast\r\n\r\n") == "  Hi\n\n  next\nlast" && MailWatch.Tidy(" \n ") == "");
    }

    private static void Microsoft(Action<string, bool> check)
    {
        // RFC 7636, appendix B.
        string url = MicrosoftMail.AuthorizeUrl("client-1", "http://localhost:5000", "st", "ch", "me@outlook.com");
        check("Microsoft sign-in: PKCE S256 challenge/verifier and OAuth authorize URL with optional login_hint",
            MicrosoftMail.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk") == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM"
            && MicrosoftMail.Verifier() is { Length: 43 } verifier && verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            && url.StartsWith("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?") && url.Contains("code_challenge=ch")
            && url.Contains("IMAP.AccessAsUser.All") && url.Contains("login_hint=me%40outlook.com")
            && !MicrosoftMail.AuthorizeUrl("client-1", "http://localhost:5000", "st", "ch", null).Contains("login_hint"));

        static string IdToken(string claims) => "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".sig";
        string ours = MicrosoftMail.ClientId;
        check("Microsoft sign-in: extracts address from ID token verifying audience and rejects malformed tokens",
            MicrosoftMail.Address(IdToken($$"""{"aud":"{{ours}}","email":"real@outlook.com","preferred_username":"+8613800000000"}"""), ours) == "real@outlook.com"
            && MicrosoftMail.Address(IdToken($$"""{"aud":"{{ours}}","preferred_username":"me@contoso.com"}"""), ours) == "me@contoso.com"
            && MicrosoftMail.Address(IdToken("""{"aud":"other","email":"real@outlook.com"}"""), ours) is null
            && MicrosoftMail.Address("not-a-token", ours) is null && MicrosoftMail.Address("a.!!!.b", ours) is null);

        var now = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        bool refused = false, broken = false;
        try { MicrosoftMail.ReadTokens("""{"error":"invalid_grant","error_description":"AADSTS70000: expired"}""", "rt", now); } catch (MailSecretException ex) { refused = ex.Message.Contains("expired"); }
        try { MicrosoftMail.ReadTokens("""{"access_token":""}""", null, now); } catch (InvalidDataException) { broken = true; }
        check("Microsoft sign-in: parses tokens, preserves refresh token on refresh, and classifies errors",
            MicrosoftMail.ReadTokens("""{"access_token":"at","refresh_token":"rt","expires_in":3599}""", null, now) == new MicrosoftTokens("at", "rt", now.AddSeconds(3599))
            && MicrosoftMail.ReadTokens($$"""{"access_token":"at","refresh_token":"rt","expires_in":3599,"id_token":"{{IdToken($$"""{"aud":"{{ours}}","email":"real@outlook.com"}""")}}"}""", null, now).Address == "real@outlook.com"
            && MicrosoftMail.ReadTokens("""{"access_token":"at2","expires_in":60}""", "rt", now).Refresh == "rt"
            && refused && broken);

        check("Microsoft sign-in: parses OAuth callback query on root GET only",
            MicrosoftMail.Query("GET /?code=M.C5%2Babc&state=st HTTP/1.1\r\nHost: localhost\r\n\r\n") is { } query && query["code"] == "M.C5+abc" && query["state"] == "st"
            && MicrosoftMail.Query("GET /favicon.ico HTTP/1.1\r\n\r\n") is null && MicrosoftMail.Query("POST /?code=1 HTTP/1.1\r\n\r\n") is null);
    }

    private static readonly MailPace Fast = new() { Idle = TimeSpan.FromMilliseconds(300), Poll = TimeSpan.FromMilliseconds(150), Timeout = TimeSpan.FromSeconds(5),
        Retry = [TimeSpan.FromMilliseconds(100)] };

    private static async Task<bool> Until(Func<bool> done, int milliseconds = 8000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < end) { if (done()) return true; await Task.Delay(20); }
        return done();
    }

    private sealed class Seen
    {
        public List<MailMessage> Mail { get; } = [];
        public List<MailStatus> States { get; } = [];
        public MailWatch Watch(FakeImap server, string password = "secret", MailPace? pace = null)
            => new(new MailEndpoint("127.0.0.1", server.Port, "me@example.com", Tls: false), _ => Task.FromResult(new MailSecret(password)),
                message => { lock (Mail) Mail.Add(message); }, status => { lock (States) States.Add(status); }, pace ?? Fast);
        public int Count { get { lock (Mail) return Mail.Count; } }
        public MailState? State { get { lock (States) return States.Count > 0 ? States[^1].State : null; } }
        public bool Was(MailState state) { lock (States) return States.Any(s => s.State == state); }
    }

    private static async Task Watching(Action<string, bool> check)
    {
        using (var server = new FakeImap { RequiresId = true })
        {
            server.Add("Old One", "old@example.com", "Before", "was here already");
            server.Add("Old Two", "old@example.com", "Before too", "was here already");
            var seen = new Seen();
            using var watch = seen.Watch(server);
            watch.Start();
            check("Mail watch: signs in with ID, watches, and ignores existing inbox mail",
                await Until(() => seen.State == MailState.Watching) && server.Log.Any(line => line.StartsWith("ID ", StringComparison.Ordinal)));
            await Task.Delay(500);
            bool ignoredOld = seen.Count == 0;

            server.Add("张三", "zhang@example.com", "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes("你的验证码")) + "?=", "验证码：482913，10 分钟内有效。", push: true);
            bool pushed = await Until(() => seen.Count == 1, 3000);
            MailMessage? first = null; if (pushed) { lock (seen.Mail) first = seen.Mail[0]; }
            check("Mail watch: ignores pre-existing mail and decodes pushed UTF-8 mail immediately, with its whole text",
                ignoredOld && pushed && first is { FromName: "张三", FromAddress: "zhang@example.com", Subject: "你的验证码", UidValidity: FakeImap.Validity, Uid: 3, Text: "验证码：482913，10 分钟内有效。" }
                && first.Preview.Contains("482913"));

            server.Add("Quiet", "quiet@example.com", "No push", "the server said nothing", push: false);
            bool polled = await Until(() => seen.Count == 2);
            server.Add("Read", "read@example.com", "Read elsewhere", "already read", push: true, seen: true);
            server.Add("After", "after@example.com", "Unread", "new", push: true);
            check("Mail watch: polls unpushed mail and skips already-read messages",
                polled && await Until(() => seen.Count == 3) && seen.Mail[^1].FromName == "After");

            server.Drop();
            server.Add("Meanwhile", "m@example.com", "While away", "arrived with no connection");
            bool recovered = await Until(() => seen.Count == 4) && seen.Mail[^1].FromName == "Meanwhile" && seen.Was(MailState.Retrying) && await Until(() => seen.State == MailState.Watching);
            watch.Dispose();
            await Task.Delay(200);
            check("Mail watch: reconnects after drop to deliver missed mail and stays strictly read-only (EXAMINE + BODY.PEEK)",
                recovered && server.Log.Any(line => line.StartsWith("EXAMINE", StringComparison.Ordinal))
                && !server.Log.Any(line => line.StartsWith("SELECT", StringComparison.Ordinal) || line.StartsWith("STORE", StringComparison.Ordinal) || line.Contains("UID STORE"))
                && server.Log.Where(line => line.Contains("BODY", StringComparison.Ordinal)).All(line => !Regex.IsMatch(line, @"BODY\["))
                && server.Log.Any(line => line.Contains("BODY.PEEK[", StringComparison.Ordinal)));
        }

        using (var server = new FakeImap { Idle = false })
        {
            var seen = new Seen();
            using var watch = seen.Watch(server);
            watch.Start();
            await Until(() => seen.State == MailState.Watching);
            server.Add("Polled", "p@example.com", "No idle", "found by asking");
            check("Mail watch: a server without IDLE is asked in turns", await Until(() => seen.Count == 1) && !server.Log.Contains("IDLE"));
        }

        using (var server = new FakeImap())
        {
            var seen = new Seen();
            using var watch = seen.Watch(server);
            watch.Start();
            await Until(() => seen.State == MailState.Watching);
            // "【议题征集】" and "：11/28(周六)" as GBK bytes, written out so that the test needs no code page of its own.
            byte[] subject = [0xA1, 0xBE, 0xD2, 0xE9, 0xCC, 0xE2, 0xD5, 0xF7, 0xBC, 0xAF, 0xA1, 0xBF];
            byte[] text = [0xA3, 0xBA, 0x31, 0x31, 0x2F, 0x32, 0x38, 0x28, 0xD6, 0xDC, 0xC1, 0xF9, 0x29];
            server.Add("Sender", "s@example.com", "=?gb2312?B?" + Convert.ToBase64String(subject) + "?=", text, "gb2312", push: true);
            check("Mail watch: a subject and a text in GB2312 (Chinese mail from Outlook and Exchange) are read as Chinese",
                await Until(() => seen.Count == 1) && seen.Mail[0] is { Subject: "【议题征集】", Preview: "：11/28(周六)", Text: "：11/28(周六)" });
        }

        using (var server = new FakeImap())
        {
            var seen = new Seen();
            using var watch = seen.Watch(server);
            watch.Start();
            await Until(() => seen.State == MailState.Watching);
            string longText = new string('长', 4000) + "\r\n\r\n\r\n结尾";
            server.Add("Long", "l@example.com", "Long", longText, push: true);
            server.Add("Huge", "h@example.com", "Huge", new string('x', MailWatch.MaxDownload + 1), push: true);
            bool both = await Until(() => seen.Count == 2);
            MailMessage[] mail; lock (seen.Mail) mail = [.. seen.Mail];
            check("Mail watch: reads each new message's whole text past the preview, and only the preview of a text larger than MaxDownload",
                both && mail[0].Text == new string('长', 4000) + "\n\n结尾" && mail[0].Preview.Length == MailWatch.MaxPreview + 1
                && mail[1].Text is null && mail[1].Preview.Length > 0 && mail[1].Preview.Trim('…').All(c => c == 'x'));
        }

        using (var server = new FakeImap())
        {
            var seen = new Seen();
            using var watch = seen.Watch(server);
            watch.Start();
            await Until(() => seen.State == MailState.Watching);
            for (int i = 0; i < MailWatch.MaxAtOnce + 15; i++) server.Add("Sender " + i, "s@example.com", "Mail " + i, "text");
            server.Push();
            check("Mail watch: of a flood only the latest are reported", await Until(() => seen.Count >= MailWatch.MaxAtOnce) && await Task.Delay(400).ContinueWith(_ => true)
                && seen.Count == MailWatch.MaxAtOnce && seen.Mail[^1].Subject == "Mail " + (MailWatch.MaxAtOnce + 14));
        }
    }

    private static async Task FullBodies(Action<string, bool> check)
    {
        using var server = new FakeImap { RequiresId = true };
        using var watch = new Seen().Watch(server);
        string longText = new string('中', 5000) + "\r\n最后一行";
        server.Add("Reader", "a@example.com", "Long", longText);
        server.Add("Reader", "a@example.com", "HTML", Encoding.UTF8.GetBytes("<p>第一段</p><p>Second &amp; last</p>"), "UTF-8", htmlWithAttachment: true);
        string? plain = await watch.ReadBodyAsync(FakeImap.Validity, 1, default);
        string? html = await watch.ReadBodyAsync(FakeImap.Validity, 2, default);
        check("Mail details: reads past both preview and notification limits, decodes HTML as text",
            plain?.ReplaceLineEndings("\n") == longText.ReplaceLineEndings("\n") && html is not null
            && html.Contains("第一段") && html.Contains("Second & last") && !html.Contains("<p>"));
        check("Mail details: missing message and changed UIDVALIDITY never return another message",
            await watch.ReadBodyAsync(FakeImap.Validity, 3, default) is null
            && await watch.ReadBodyAsync(FakeImap.Validity + 1, 1, default) is null);
        check("Mail details: fetches only the HTML part of a message with an attachment, without marking it read",
            server.Log.Any(command => command.StartsWith("EXAMINE")) && server.Log.Any(command => command.Contains("BODY.PEEK[1]"))
            && !server.Log.Any(command => command.Contains("STORE") || command.Contains("BODY.PEEK[2") || command.StartsWith("UID FETCH 2 (BODY.PEEK[]")));
    }

    private static async Task Failures(Action<string, bool> check)
    {
        using (var server = new FakeImap())
        {
            var seen = new Seen();
            using var watch = seen.Watch(server, password: "wrong");
            watch.Start();
            bool refused = await Until(() => seen.State == MailState.Refused);
            await Task.Delay(400);
            watch.Nudge(refused: false);
            await Task.Delay(200);
            bool noAutoRetry = server.Log.Count(line => line.StartsWith("LOGIN", StringComparison.Ordinal)) == 1;
            watch.Nudge();
            check("Mail watch: refused login stops auto/wake retries until explicit user nudge",
                refused && noAutoRetry && await Until(() => server.Log.Count(line => line.StartsWith("LOGIN", StringComparison.Ordinal)) == 2));
        }

        using (var server = new FakeImap { RequiresId = true })
        {
            var endpoint = new MailEndpoint("127.0.0.1", server.Port, "me@example.com", Tls: false);
            bool ok = await MailWatch.CheckAsync(endpoint, new MailSecret("secret"), CancellationToken.None, Fast) is null;
            bool bad = await MailWatch.CheckAsync(endpoint, new MailSecret("nope"), CancellationToken.None, Fast) is { Refused: true, Detail.Length: > 0 };
            int port = server.Port;
            server.Dispose();
            bool down = await MailWatch.CheckAsync(endpoint with { Port = port }, new MailSecret("secret"), CancellationToken.None, Fast) is { Refused: false };
            check("Mail check: distinguishes success, auth refusal, and unreachable server", ok && bad && down);
        }

        {
            var seen = new Seen();
            using var missing = new MailWatch(new MailEndpoint("127.0.0.1", 9, "me@example.com", Tls: false), _ => throw new MailSecretException("gone"), _ => { }, status => { lock (seen.States) seen.States.Add(status); }, Fast);
            missing.Start();
            check("Mail watch: a mailbox whose saved code is gone waits for the user", await Until(() => seen.State is MailState.Refused or MailState.Retrying) );
        }
    }

    // A small IMAP server on this PC, without TLS: one inbox, the commands MailKit sends to watch it, and a log of each command
    // (without its tag) to see what the client did.
    private sealed class FakeImap : IDisposable
    {
        public const uint Validity = 7;
        // Text is the body's bytes as the server holds them, in Charset.
        private sealed record Message(uint Uid, string FromName, string FromAddress, string Subject, byte[] Text, string Charset, bool Seen, bool Html);

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<Message> _messages = [];
        private readonly object _gate = new();
        private TcpClient? _current;
        // Completed by each Push; _pushed is the count an idling client is to be told of.
        private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _pushed;
        private uint _nextUid = 1;

        public bool Idle { get; init; } = true;
        // As NetEase: the inbox opens only for a client that has sent ID.
        public bool RequiresId { get; init; }
        public int Port { get; }
        public List<string> Log { get; } = [];

        public FakeImap()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public void Add(string fromName, string fromAddress, string subject, string text, bool push = false, bool seen = false)
            => Add(fromName, fromAddress, subject, Encoding.UTF8.GetBytes(text), "UTF-8", push, seen);

        // A message whose body is in another charset: its bytes and the charset's name.
        public void Add(string fromName, string fromAddress, string subject, byte[] text, string charset, bool push = false, bool seen = false, bool htmlWithAttachment = false)
        {
            lock (_gate) _messages.Add(new(_nextUid++, fromName, fromAddress, subject, text, charset, seen, htmlWithAttachment));
            if (push) Push();
        }

        // Tells an idling client that the count changed.
        public void Push()
        {
            TaskCompletionSource signal;
            lock (_gate) { _pushed = _messages.Count; signal = _signal; _signal = new(TaskCreationOptions.RunContinuationsAsynchronously); }
            signal.TrySetResult();
        }

        // Cuts the connection, as a network that went away does.
        public void Drop() { lock (_gate) { _current?.Close(); _current = null; } }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); Drop(); }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_gate) _current = client;
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private void Note(string command) { lock (Log) Log.Add(command); }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                using var stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                async Task Send(string text) => await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
                bool identified = false, authenticated = false;
                int told = 0;
                await Send("* OK IMAP4rev1 ready\r\n");
                while (await reader.ReadLineAsync() is { } line)
                {
                    int space = line.IndexOf(' ');
                    if (space < 0) continue;
                    string tag = line[..space], command = line[(space + 1)..];
                    Note(command);
                    string verb = command.Split(' ')[0].ToUpperInvariant();
                    if (verb == "UID") verb = "UID " + command.Split(' ')[1].ToUpperInvariant();
                    List<Message> messages; lock (_gate) messages = [.. _messages];
                    switch (verb)
                    {
                        case "CAPABILITY": await Send($"* CAPABILITY IMAP4rev1 ID{(Idle ? " IDLE" : "")}\r\n{tag} OK done\r\n"); break;
                        case "LOGIN":
                            if (command.Contains("secret", StringComparison.Ordinal)) { authenticated = true; await Send($"{tag} OK signed in\r\n"); }
                            else await Send($"{tag} NO [AUTHENTICATIONFAILED] Login fail. The code is incorrect.\r\n");
                            break;
                        case "ID": identified = true; await Send($"* ID (\"name\" \"fake\")\r\n{tag} OK done\r\n"); break;
                        case "LIST":
                            await Send((command.Contains("INBOX", StringComparison.OrdinalIgnoreCase) ? "* LIST () \"/\" INBOX\r\n" : "* LIST (\\Noselect) \"/\" \"\"\r\n") + $"{tag} OK done\r\n");
                            break;
                        case "EXAMINE" or "SELECT":
                            if (!authenticated) { await Send($"{tag} NO not signed in\r\n"); break; }
                            if (RequiresId && !identified) { await Send($"{tag} NO SELECT Unsafe Login. Please contact kefu@188.com for help\r\n"); break; }
                            uint next; lock (_gate) next = _nextUid;
                            told = messages.Count;
                            await Send($"* {messages.Count} EXISTS\r\n* 0 RECENT\r\n* FLAGS (\\Seen)\r\n* OK [UIDVALIDITY {Validity}] valid\r\n* OK [UIDNEXT {next}] next\r\n{tag} OK [READ-ONLY] opened\r\n");
                            break;
                        case "UID SEARCH":
                        {
                            var range = Regex.Match(command, @"UID (\d+):\*");
                            uint from = range.Success ? uint.Parse(range.Groups[1].Value) : 1;
                            // "n:*" names the highest message even when it is below n.
                            var found = messages.Where(m => m.Uid >= from).Select(m => m.Uid).ToList();
                            if (found.Count == 0 && messages.Count > 0) found.Add(messages[^1].Uid);
                            await Send($"* SEARCH {string.Join(' ', found)}\r\n{tag} OK done\r\n");
                            break;
                        }
                        case "UID FETCH" or "FETCH":
                        {
                            var parts = command.Split(' ');
                            string set = parts[verb == "FETCH" ? 1 : 2];
                            using var reply = new MemoryStream();
                            void Put(string words) => reply.Write(Encoding.UTF8.GetBytes(words));
                            foreach (var (message, index) in messages.Select((m, i) => (m, i)))
                            {
                                uint number = verb == "FETCH" ? (uint)index + 1 : message.Uid;
                                if (!InSet(set, number, verb == "FETCH" ? (uint)messages.Count : messages[^1].Uid)) continue;
                                var items = new List<string> { $"UID {message.Uid}" };
                                if (command.Contains("FLAGS")) items.Add($"FLAGS ({(message.Seen ? "\\Seen" : "")})");
                                if (command.Contains("INTERNALDATE")) items.Add($"INTERNALDATE \"{DateTimeOffset.UtcNow:dd-MMM-yyyy HH:mm:ss} +0000\"");
                                if (command.Contains("ENVELOPE"))
                                {
                                    string name = "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(message.FromName)) + "?=";
                                    string[] address = message.FromAddress.Split('@');
                                    string from = $"((\"{name}\" NIL \"{address[0]}\" \"{address[1]}\"))";
                                    items.Add($"ENVELOPE (\"{DateTimeOffset.UtcNow:r}\" \"{message.Subject}\" {from} NIL NIL ((NIL NIL \"me\" \"example.com\")) NIL NIL NIL \"<{message.Uid}@example.com>\")");
                                }
                                byte[] text = message.Text;
                                string subtype = message.Html ? "HTML" : "PLAIN";
                                if (command.Contains("BODYSTRUCTURE"))
                                {
                                    string structure = $"(\"TEXT\" \"{subtype}\" (\"CHARSET\" \"{message.Charset}\") NIL NIL \"8BIT\" {text.Length} 1)";
                                    if (message.Html) structure = $"({structure}(\"APPLICATION\" \"PDF\" NIL NIL NIL \"BASE64\" 100) \"MIXED\")";
                                    items.Add("BODYSTRUCTURE " + structure);
                                }
                                Put($"* {index + 1} FETCH ({string.Join(' ', items)}");
                                var body = Regex.Match(command, @"BODY\.PEEK\[([^\]]*)\]<(\d+)\.(\d+)>");
                                if (body.Success) { Put($" BODY[{body.Groups[1].Value}]<{body.Groups[2].Value}> {{{text.Length}}}\r\n"); reply.Write(text); }
                                foreach (Match part in Regex.Matches(command, @"BODY\.PEEK\[(1\.MIME|1|)\](?!<)"))
                                {
                                    string section = part.Groups[1].Value;
                                    byte[] headers = Encoding.ASCII.GetBytes($"Content-Type: text/{subtype}; charset={message.Charset}\r\nContent-Transfer-Encoding: 8bit\r\n\r\n");
                                    byte[] data = section switch { "1" => text, "1.MIME" => headers, _ => [.. headers, .. text] };
                                    Put($" BODY[{section}] {{{data.Length}}}\r\n"); reply.Write(data);
                                }
                                Put(")\r\n");
                            }
                            Put($"{tag} OK done\r\n");
                            await stream.WriteAsync(reply.ToArray());
                            break;
                        }
                        case "NOOP":
                            if (messages.Count != told) { told = messages.Count; await Send($"* {told} EXISTS\r\n"); }
                            await Send($"{tag} OK done\r\n");
                            break;
                        case "IDLE":
                        {
                            await Send("+ idling\r\n");
                            var done = reader.ReadLineAsync();
                            while (true)
                            {
                                Task signal; int pushed;
                                lock (_gate) { signal = _signal.Task; pushed = _pushed; }
                                // Only what was pushed is said while idle; the rest waits for the client to ask (NOOP).
                                if (pushed > told) { told = pushed; await Send($"* {told} EXISTS\r\n"); }
                                if (await Task.WhenAny(done, signal) == done) break;
                            }
                            if (await done is null) return;
                            await Send($"{tag} OK idle ended\r\n");
                            break;
                        }
                        case "LOGOUT": await Send($"* BYE\r\n{tag} OK bye\r\n"); return;
                        default: await Send($"{tag} BAD unknown\r\n"); break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
            finally { client.Close(); }
        }

        // "3", "3:5", "3:*", "3,5,7:9".
        private static bool InSet(string set, uint number, uint highest) => set.Split(',').Any(part =>
        {
            var ends = part.Split(':');
            uint low = ends[0] == "*" ? highest : uint.Parse(ends[0]), high = ends.Length == 1 ? low : ends[1] == "*" ? highest : uint.Parse(ends[1]);
            return number >= Math.Min(low, high) && number <= Math.Max(low, high);
        });
    }
}
