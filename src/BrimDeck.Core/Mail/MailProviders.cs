namespace BrimDeck.Core.Mail;

// How a mailbox is signed in to. Code: an authorization code or app password the user makes on the provider's website and types
// here. Microsoft: signing in to the Microsoft account in the browser (Outlook.com and Microsoft 365 take nothing else).
public enum MailSignIn { Code, Microsoft }

// A mail service BrimDeck knows the IMAP server of. Host is its server; with HostByDomain the server is "imap." and the address'
// domain (NetEase and Sina have one per domain), and Host is the one for a domain not listed. Domains are the address endings
// that belong to it. WebMail is opened by a mail notice's button; CodePage is where its code is made (the website itself where
// no page leads there; empty where the code is not made on a website). LocalUser: the sign-in name is the part of the address
// before "@" (iCloud, Yandex). OtherHosts: the service's other servers, where an address does not say which of them its mailbox
// is on (NetEase's business mail is in one of two data centers); the one that let the mailbox in is kept with it.
public sealed record MailProvider(string Id, string NameZh, string NameEn, string Host, MailSignIn SignIn, string[] Domains, string WebMail, string CodePage,
    bool HostByDomain = false, bool LocalUser = false, string[]? OtherHosts = null)
{
    public string Name => Loc.T(NameZh, NameEn);
}

// The mail services offered when a mailbox is added, and what the window that adds one says for each. Hosts were read from the
// providers' help pages and answered on port 993 (the first seven 2026-11-24, the others 2026-11-28; 189 and Sohu document the
// host but not the port, which answered).
public static class MailProviders
{
    public const string Custom = "imap", Qq = "qq", NetEase = "netease", Exmail = "exmail", ICloud = "icloud", Gmail = "gmail", Sina = "sina", Outlook = "outlook";
    public const string Mobile139 = "139", Telecom189 = "189", Sohu = "sohu", Aliyun = "aliyun", NetEaseVip = "neteasevip";
    public const string Alimail = "alimail", NetEaseWork = "neteaseqiye", Feishu = "feishu", Mail263 = "263";
    public const string Yahoo = "yahoo", Aol = "aol", Yandex = "yandex", MailRu = "mailru", Fastmail = "fastmail", Lark = "lark";
    // Every mailbox is reached by IMAP over TLS on this port.
    public const int Port = 993;

    // In the order the list shows them, two to a row: the services of one company stay together (Tencent's, NetEase's,
    // Alibaba's, Feishu and its international version Lark), the most used come first.
    public static IReadOnlyList<MailProvider> All { get; } =
    [
        new(Qq, "QQ 邮箱", "QQ Mail", "imap.qq.com", MailSignIn.Code, ["qq.com", "foxmail.com", "vip.qq.com"], "https://wx.mail.qq.com/", "https://wx.mail.qq.com/account"),
        new(Exmail, "腾讯企业邮", "Tencent Exmail", "imap.exmail.qq.com", MailSignIn.Code, [], "https://exmail.qq.com/", "https://exmail.qq.com/"),
        new(NetEase, "网易邮箱", "NetEase Mail", "imap.163.com", MailSignIn.Code, ["163.com", "126.com", "yeah.net"], "https://mail.163.com/", "https://mail.163.com/", HostByDomain: true),
        new(NetEaseVip, "网易 VIP 邮箱", "NetEase VIP Mail", "imap.vip.163.com", MailSignIn.Code, ["vip.163.com", "vip.126.com", "188.com"], "https://vip.163.com/", "https://vip.163.com/", HostByDomain: true),
        new(NetEaseWork, "网易企业邮箱", "NetEase Business Mail", "imaphz.qiye.163.com", MailSignIn.Code, [], "https://mail.qiye.163.com/", "https://mail.qiye.163.com/", OtherHosts: ["imap.qiye.163.com"]),
        new(Gmail, "Gmail", "Gmail", "imap.gmail.com", MailSignIn.Code, ["gmail.com", "googlemail.com"], "https://mail.google.com/", "https://myaccount.google.com/apppasswords"),
        new(Outlook, "Outlook", "Outlook", "outlook.office365.com", MailSignIn.Microsoft, ["outlook.com", "hotmail.com", "live.com", "msn.com"], "https://outlook.live.com/mail/", "https://outlook.live.com/mail/"),
        new(ICloud, "iCloud 邮件", "iCloud Mail", "imap.mail.me.com", MailSignIn.Code, ["icloud.com", "me.com", "mac.com"], "https://www.icloud.com/mail", "https://account.apple.com/", LocalUser: true),
        new(Sina, "新浪邮箱", "Sina Mail", "imap.sina.com", MailSignIn.Code, ["sina.com", "sina.cn", "vip.sina.com", "vip.sina.cn"], "https://mail.sina.com.cn/", "https://mail.sina.com.cn/", HostByDomain: true),
        new(Sohu, "搜狐邮箱", "Sohu Mail", "imap.sohu.com", MailSignIn.Code, ["sohu.com"], "https://mail.sohu.com/", "https://mail.sohu.com/"),
        new(Mobile139, "139 邮箱", "139 Mail", "imap.139.com", MailSignIn.Code, ["139.com"], "https://mail.10086.cn/", "https://mail.10086.cn/"),
        new(Telecom189, "189 邮箱", "189 Mail", "imap.189.cn", MailSignIn.Code, ["189.cn"], "https://mail.189.cn/", "https://mail.189.cn/"),
        new(Aliyun, "阿里云邮箱", "Alibaba Cloud Mail", "imap.aliyun.com", MailSignIn.Code, ["aliyun.com"], "https://mail.aliyun.com/", "https://mail.aliyun.com/"),
        new(Alimail, "阿里企业邮箱", "Alibaba Mail", "imap.qiye.aliyun.com", MailSignIn.Code, [], "https://qiye.aliyun.com/", "https://qiye.aliyun.com/"),
        new(Feishu, "飞书邮箱", "Feishu Mail", "imap.feishu.cn", MailSignIn.Code, [], "https://www.feishu.cn/mail", ""),
        new(Lark, "Lark 邮箱", "Lark Mail", "imap.larksuite.com", MailSignIn.Code, [], "https://www.larksuite.com/mail", ""),
        new(Mail263, "263 企业邮箱", "263 Business Mail", "imap.263.net", MailSignIn.Code, [], "https://mail.263.net/", "https://mail.263.net/"),
        new(Yahoo, "Yahoo 邮箱", "Yahoo Mail", "imap.mail.yahoo.com", MailSignIn.Code, ["yahoo.com"], "https://mail.yahoo.com/", "https://login.yahoo.com/account/security"),
        new(Aol, "AOL 邮箱", "AOL Mail", "imap.aol.com", MailSignIn.Code, ["aol.com"], "https://mail.aol.com/", "https://login.aol.com/myaccount/security"),
        new(Yandex, "Yandex 邮箱", "Yandex Mail", "imap.yandex.com", MailSignIn.Code, ["yandex.com", "yandex.ru", "ya.ru"], "https://mail.yandex.com/", "https://id.yandex.com/security/app-passwords", LocalUser: true),
        new(MailRu, "Mail.ru", "Mail.ru", "imap.mail.ru", MailSignIn.Code, ["mail.ru", "inbox.ru", "list.ru", "bk.ru", "internet.ru"], "https://e.mail.ru/", "https://e.mail.ru/"),
        new(Fastmail, "Fastmail", "Fastmail", "imap.fastmail.com", MailSignIn.Code, ["fastmail.com"], "https://app.fastmail.com/", "https://app.fastmail.com/settings/security"),
        new(Custom, "其他邮箱", "Other mailbox", "", MailSignIn.Code, [], "", "")
    ];

    // The services offered in the list of the window that adds a mailbox; the mailbox with its own server is offered apart.
    public static IEnumerable<MailProvider> Listed => All.Where(provider => provider.Id != Custom);

    // The icon of a service's mailboxes, in the settings and on their notices: the service's own, built into BrimDeck
    // ("brand:mail-<id>"); a mailbox with its own server has BrimDeck's envelope on a plate (EnvelopeIcon).
    public const string EnvelopeIcon = "glyph:mail";
    public static string IconRef(MailProvider provider) => provider.Id == Custom ? EnvelopeIcon : "brand:mail-" + provider.Id;

    // What a service's entry in the list says under its name: the endings of its addresses (the usual two, not every one), or
    // for a business mail service that it is the company's own domain. It is short enough to show whole: nothing else shows it.
    // Feishu and Lark are one product under two names (mainland China, elsewhere) with separate servers: the list says so for
    // the name the user's language knows less, Lark in Chinese and Feishu in English.
    public static string DomainNote(MailProvider provider) => provider.Id switch
    {
        Custom => Loc.T("公司、学校或自建邮箱，填写 IMAP 服务器", "Work, school or own mail, by its IMAP server"),
        Gmail => "gmail.com",
        Feishu => Loc.T("公司自己的域名", "Lark in mainland China"),
        Lark => Loc.T("飞书国际版", "Your company's own domain"),
        _ when provider.Domains.Length == 0 => Loc.T("公司自己的域名", "Your company's own domain"),
        _ => string.Join(" · ", provider.Domains.Take(2))
    };

    // What the box at the top of the window that adds a mailbox makes of its text. A whole address (its domain has a dot) is
    // Address, with the service it belongs to (Match, null when none is listed for it); anything else filters the list by the
    // services' names and domains (Shown). Empty text shows every service.
    public sealed record Pick(bool Address, string? Domain, MailProvider? Match, IReadOnlyList<MailProvider> Shown);

    public static Pick Choose(string? text)
    {
        string typed = (text ?? "").Trim();
        if (Domain(typed) is { } domain && domain.Contains('.')) return new(true, domain, ForAddress(typed), [.. Listed]);
        if (typed.Length == 0 || typed.Contains('@')) return new(false, null, null, [.. Listed]);
        return new(false, null, null, [.. Listed.Where(provider => Matches(provider, typed))]);
    }

    private static bool Matches(MailProvider provider, string typed)
        => new[] { provider.NameZh, provider.NameEn, DomainNote(provider) }.Concat(provider.Domains).Any(word => word.Contains(typed, StringComparison.OrdinalIgnoreCase));

    // The name a mailbox's notices come under: the service's, or for a mailbox with its own server the address' domain.
    public static string SourceName(MailProvider provider, string address)
        => provider.Id == Custom && Domain(address) is { } domain ? domain : provider.Name;

    // The provider of that id; the mailbox with its own server for an id not known.
    public static MailProvider Find(string? id) => All.FirstOrDefault(provider => provider.Id == id) ?? All[^1];

    // The provider an address belongs to by its ending, if a listed one.
    public static MailProvider? ForAddress(string address)
        => Domain(address) is { } domain ? All.FirstOrDefault(provider => provider.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase)) : null;

    // The part after "@", in lower case; null for what is not an address.
    public static string? Domain(string address)
    {
        address = address.Trim();
        int at = address.LastIndexOf('@');
        return at > 0 && at < address.Length - 1 && address.IndexOf(' ') < 0 && Host(address[(at + 1)..]) is { } domain ? domain : null;
    }

    // The provider's server for that address.
    public static string HostFor(MailProvider provider, string address)
        => provider.HostByDomain && Domain(address) is { } domain && provider.Domains.Contains(domain, StringComparer.OrdinalIgnoreCase) ? "imap." + domain : provider.Host;

    // Every server a mailbox of that address may be on, the usual one first.
    public static IReadOnlyList<string> HostsFor(MailProvider provider, string address) => [HostFor(provider, address), .. provider.OtherHosts ?? []];

    // The name the provider's server signs that address in with.
    public static string UserFor(MailProvider provider, string address)
        => provider.LocalUser && address.Trim().LastIndexOf('@') is > 0 and var at ? address.Trim()[..at] : address.Trim();

    // A server's name as typed, in lower case: letters, digits, "-" and "." only, no port, no path. Null for anything else.
    public static string? Host(string? text)
    {
        string host = (text ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        return host.Length is > 0 and <= 253 && Uri.CheckHostName(host) == UriHostNameType.Dns && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') ? host : null;
    }

    // What the provider calls the secret a mail program signs in with.
    public static string SecretName(MailProvider provider) => provider.Id switch
    {
        ICloud => Loc.T("App 专用密码", "App-specific password"),
        Gmail or Yahoo or Aol or Yandex or Fastmail => Loc.T("应用专用密码", "App password"),
        MailRu => Loc.T("外部应用密码", "Password for external apps"),
        Exmail => Loc.T("密码或客户端专用密码", "Password or client password"),
        Telecom189 => Loc.T("客户端专用密码", "Client password"),
        Sohu => Loc.T("独立密码", "Separate password"),
        Aliyun => Loc.T("邮箱密码", "Mailbox password"),
        Alimail => Loc.T("密码或三方客户端安全密码", "Password or client security password"),
        NetEaseWork or Mail263 => Loc.T("密码或客户端授权码", "Password or client authorization code"),
        Feishu or Lark => Loc.T("专用密码", "Dedicated password"),
        Custom => Loc.T("密码或授权码", "Password or authorization code"),
        Outlook => Loc.T("登录凭据", "Sign-in credential"),
        _ => Loc.T("授权码", "Authorization code")
    };

    // What the steps lead to, over them: where, and what the user comes back with.
    public static string StepsHeading(MailProvider provider) => provider.Id switch
    {
        Qq => Loc.T("先在 QQ 邮箱网页版取得授权码", "First, get an authorization code on the QQ Mail website"),
        NetEase => Loc.T("先在网易邮箱网页版取得授权码", "First, get an authorization code on the NetEase Mail website"),
        Exmail => Loc.T("先在企业邮箱网页版开启 IMAP 服务", "First, turn on IMAP on the Exmail website"),
        Sina => Loc.T("先在新浪邮箱网页版取得授权码", "First, get an authorization code on the Sina Mail website"),
        ICloud => Loc.T("先在 Apple 账户网站生成 App 专用密码", "First, generate an app-specific password on the Apple Account website"),
        Gmail => Loc.T("先在 Google 账号网站创建应用专用密码", "First, create an app password on the Google Account website"),
        Outlook => Loc.T("先在 Outlook 网页版打开 IMAP", "First, turn on IMAP in Outlook on the web"),
        Mobile139 => Loc.T("先在 139 邮箱网页版取得授权码", "First, get an authorization code on the 139 Mail website"),
        Telecom189 => Loc.T("先在 189 邮箱网页版生成客户端专用密码", "First, generate a client password on the 189 Mail website"),
        Sohu => Loc.T("先在搜狐邮箱网页版取得独立密码", "First, get a separate password on the Sohu Mail website"),
        Aliyun => Loc.T("先在阿里云邮箱网页版开启 IMAP", "First, turn on IMAP on the Alibaba Cloud Mail website"),
        NetEaseVip => Loc.T("先在网易 VIP 邮箱网页版取得授权码", "First, get an authorization code on the NetEase VIP Mail website"),
        Alimail => Loc.T("先在阿里邮箱网页版生成三方客户端安全密码", "First, generate a client security password on the Alibaba Mail website"),
        NetEaseWork => Loc.T("先在网易企业邮箱网页版确认 IMAP 已开启", "First, check that IMAP is on on the NetEase Business Mail website"),
        Feishu => Loc.T("先在飞书桌面客户端生成专用密码", "First, generate a dedicated password in the Feishu desktop app"),
        Lark => Loc.T("先在 Lark 桌面客户端生成专用密码", "First, generate a dedicated password in the Lark desktop app"),
        Mail263 => Loc.T("先在 263 企业邮箱网页版查看账号安全设置", "First, check the account security settings on the 263 Mail website"),
        Yahoo => Loc.T("先在 Yahoo 账户安全页面创建应用专用密码", "First, create an app password on the Yahoo Account Security page"),
        Aol => Loc.T("先在 AOL 账户安全页面创建应用专用密码", "First, create an app password on the AOL Account Security page"),
        Yandex => Loc.T("先在 Yandex 开启 IMAP 并创建应用专用密码", "First, turn on IMAP and create an app password at Yandex"),
        MailRu => Loc.T("先在 Mail.ru 网页版创建外部应用密码", "First, create a password for external apps on the Mail.ru website"),
        Fastmail => Loc.T("先在 Fastmail 网页版创建应用专用密码", "First, create an app password on the Fastmail website"),
        _ => Loc.T("先在邮箱的网页版开启 IMAP 服务", "First, turn on IMAP on your mailbox's website")
    };

    // What to do on the provider's website before signing in here, in the website's own words.
    public static string[] Steps(MailProvider provider) => provider.Id switch
    {
        Qq =>
        [
            Loc.T("在 QQ 邮箱网页版点击右上角的“设置”，再点击左侧的“账号与安全”。", "On the QQ Mail website, choose 设置 at the top right, then 账号与安全 on the left."),
            Loc.T("在新打开的页面左侧点击“安全设置”。", "On the page that opens, choose 安全设置 on the left."),
            Loc.T("在“POP3/IMAP/SMTP/Exchange/CardDAV 服务”下点击“开启服务”，按页面提示验证身份后生成授权码。",
                "Under POP3/IMAP/SMTP/Exchange/CardDAV 服务, choose 开启服务, verify as the page asks, and generate an authorization code (授权码)."),
            Loc.T("把 16 位授权码填在下面。", "Enter the 16-character code below.")
        ],
        NetEase =>
        [
            Loc.T("在网易邮箱网页版点击页面上方的“设置”，选择“POP3/SMTP/IMAP”。", "On the NetEase Mail website, choose 设置 at the top, then POP3/SMTP/IMAP."),
            Loc.T("开启“IMAP/SMTP 服务”，完成短信验证后页面显示授权码；已经开启的，点“新增授权密码”。", "Turn on the IMAP/SMTP service; after the text-message check the page shows the code. If it is already on, choose 新增授权密码."),
            Loc.T("授权码只显示一次，把它填在下面。", "The code is shown once. Enter it below.")
        ],
        Exmail =>
        [
            Loc.T("在企业邮箱网页版进入“设置 › 收发信设置”，开启 IMAP 服务。", "On the Exmail website, open 设置 › 收发信设置 and turn on the IMAP service."),
            Loc.T("开启了“安全登录”的账号：在“设置 › 邮箱绑定”的“客户端专用密码”处点“生成新密码”，填这个密码。其他账号填邮箱密码。",
                "With 安全登录 on: under 设置 › 邮箱绑定, choose 生成新密码 beside 客户端专用密码 and enter that password. Otherwise enter the mailbox password.")
        ],
        Sina =>
        [
            Loc.T("在新浪邮箱网页版进入“设置”，找到“客户端pop/imap/smtp”。", "On the Sina Mail website, open 设置 and find 客户端pop/imap/smtp."),
            Loc.T("开启授权码和 IMAP4/SMTP 服务，完成短信验证后得到授权码。", "Turn on both the authorization code and the IMAP4/SMTP service; the text-message check gives you the code."),
            Loc.T("授权码只显示一次，把它填在下面。", "The code is shown once. Enter it below.")
        ],
        ICloud =>
        [
            Loc.T("打开 account.apple.com 并登录。Apple 账户需要已开启双重认证。", "Sign in at account.apple.com. The Apple Account needs two-factor authentication."),
            Loc.T("在“登录和安全”中选择“App 专用密码”，生成一个。", "Under Sign-In and Security, choose App-Specific Passwords and generate one."),
            Loc.T("把生成的密码填在下面。", "Enter the generated password below.")
        ],
        Gmail =>
        [
            Loc.T("Google 账号需要已开启两步验证。", "The Google Account needs 2-Step Verification."),
            Loc.T("打开“应用专用密码”页面，创建一个，得到 16 位密码。", "Open the App passwords page and create one; it has 16 characters."),
            Loc.T("把这个密码填在下面。工作或学校账号可能没有这一项。", "Enter it below. Work or school accounts may not offer app passwords.")
        ],
        Outlook =>
        [
            Loc.T("在 Outlook 网页版右上角打开“设置”，进入“邮件 › 转发和 IMAP”，打开“让设备和应用使用 IMAP”。个人账户默认关闭，已打开的可跳过。",
                "In Outlook on the web, open Settings at the top right, go to Mail › Forwarding and IMAP and turn on Let devices and apps use IMAP. It is off by default for personal accounts; skip this if it is on."),
            Loc.T("点“在浏览器中登录”，在打开的页面登录要连接的 Microsoft 账户，点“接受”。", "Choose Sign in in the browser, sign in to the Microsoft account to connect on the page that opens, and accept the request.")
        ],
        Mobile139 =>
        [
            Loc.T("在 139 邮箱网页版点击“设置”，在“账号与安全”的“邮箱协议设置”中勾选“开启IMAP/SMTP服务”，点“保存”，按页面提示完成短信验证。",
                "On the 139 Mail website, choose 设置; under 账号与安全 › 邮箱协议设置, tick 开启IMAP/SMTP服务, choose 保存 and pass the text-message check."),
            Loc.T("点击服务开关下方的“获取授权码”，完成短信验证后得到授权码。", "Choose 获取授权码 under the switch; the text-message check gives you the code."),
            Loc.T("把授权码填在下面。授权码 90 天后失效，到期后需要重新获取，再在这里重新填写。", "Enter the code below. It expires after 90 days; get a new one then and enter it here again.")
        ],
        Telecom189 =>
        [
            Loc.T("在 189 邮箱网页版的“设置”中确认已开启 IMAP/POP3/SMTP 服务。", "On the 189 Mail website, check under 设置 that the IMAP/POP3/SMTP service is on."),
            Loc.T("进入“设置 › 安全”，点击“生成客户端专用密码”，用邮箱绑定的手机号扫码验证。", "Open 设置 › 安全, choose 生成客户端专用密码 and verify by scanning with the phone number bound to the mailbox."),
            Loc.T("专用密码只显示一次，把它填在下面。", "The password is shown once. Enter it below.")
        ],
        Sohu =>
        [
            Loc.T("在搜狐邮箱网页版进入“选项 › 设置 › 邮件服务”，开启 IMAP 服务。", "On the Sohu Mail website, open 选项 › 设置 › 邮件服务 and turn on the IMAP service."),
            Loc.T("在“选项 › 设置 › 邮箱服务”中获取独立密码，把它填在下面。这里填写的不是邮箱登录密码。", "Get a separate password (独立密码) under 选项 › 设置 › 邮箱服务 and enter it below. It is not the password you sign in to the website with.")
        ],
        Aliyun =>
        [
            Loc.T("在阿里云邮箱网页版进入“邮箱设置 › POP设置”，开启“POP/IMAP代收功能”并保存。", "On the Alibaba Cloud Mail website, open 邮箱设置 › POP设置, turn on POP/IMAP代收功能 and save."),
            Loc.T("把邮箱登录密码填在下面。", "Enter the password you sign in to the mailbox with below.")
        ],
        NetEaseVip =>
        [
            Loc.T("在网易 VIP 邮箱网页版进入“设置 › 常规设置”，点击左侧的“POP3/SMTP/IMAP”，在 IMAP/SMTP 服务处点“开启”，再点“继续开启”。",
                "On the NetEase VIP Mail website, open 设置 › 常规设置, choose POP3/SMTP/IMAP on the left, choose 开启 beside the IMAP/SMTP service, then 继续开启."),
            Loc.T("按页面提示用手机发送短信，点“我已发送”，页面显示授权码。", "Send the text message the page asks for and choose 我已发送; the page then shows the code."),
            Loc.T("授权码只显示一次，把它填在下面。", "The code is shown once. Enter it below.")
        ],
        Alimail =>
        [
            Loc.T("企业的管理员需要先允许第三方客户端登录，新开通的企业邮箱默认不允许。", "The company's administrator has to allow third-party clients first; a newly opened company mailbox does not by default."),
            Loc.T("在阿里邮箱网页版点击右上角的“设置”，再点“查看更多设置”，进入“账户与安全 › 账户安全”。", "On the Alibaba Mail website, choose 设置 at the top right, then 查看更多设置, and open 账户与安全 › 账户安全."),
            Loc.T("打开“三方客户端安全密码”的开关，点“生成新密码”，把生成的密码填在下面。没有打开这个开关的账号填邮箱登录密码。",
                "Turn on 三方客户端安全密码, choose 生成新密码 and enter the generated password below. With that switch off, enter the mailbox password.")
        ],
        NetEaseWork =>
        [
            Loc.T("在网易企业邮箱网页版进入“设置 › 客户端设置”，确认已勾选“启用 IMAP 服务”。", "On the NetEase Business Mail website, open 设置 › 客户端设置 and check that 启用 IMAP 服务 is ticked."),
            Loc.T("开启了客户端授权码的账号：在“客户端授权码”处生成一个，填这个授权码。其他账号填邮箱密码。",
                "With 客户端授权码 on: generate one there and enter that code. Otherwise enter the mailbox password.")
        ],
        Feishu =>
        [
            Loc.T("企业的管理员需要先在飞书管理后台开启“支持第三方邮箱客户端登录飞书邮箱”。", "The company's administrator has to turn on 支持第三方邮箱客户端登录飞书邮箱 in the Feishu admin console first."),
            Loc.T("在飞书桌面客户端点击左上角的头像，进入“设置 › 邮箱”，找到“第三方邮箱客户端登录”，点“进入设置”。",
                "In the Feishu desktop app, click your profile photo at the top left, open 设置 › 邮箱, find 第三方邮箱客户端登录 and choose 进入设置."),
            Loc.T("选择设备后点“生成”，把专用密码填在下面。手机端和网页端不能生成。", "Choose the device, choose 生成 and enter the password below. It cannot be generated on a phone or on the web.")
        ],
        Lark =>
        [
            Loc.T("企业的管理员需要先在 Lark 管理后台允许第三方邮箱客户端登录。", "The company's administrator has to allow third-party email clients in the Lark Admin Console first."),
            Loc.T("在 Lark 桌面客户端点击左上角的头像，进入 Settings › Email，找到 Third-party email client login，点 Set Up Now。",
                "In the Lark desktop app, click your profile photo at the top left, open Settings › Email, find Third-party email client login and choose Set Up Now."),
            Loc.T("选择设备后点 Generate，把生成的密码填在下面。手机端和网页端不能生成。", "Choose the device, choose Generate and enter the password below. It cannot be generated on a phone or on the web.")
        ],
        Mail263 =>
        [
            Loc.T("在 263 企业邮箱网页版点击右上角的头像，点“设置”，选择“账号安全”。", "On the 263 Mail website, click your profile photo at the top right, choose 设置, then 账号安全."),
            Loc.T("开启了“客户端授权码”的账号：新增一个授权码（只显示一次），填这个授权码。没有开启的账号填邮箱密码。",
                "With 客户端授权码 on: add a code (it is shown once) and enter it. Otherwise enter the mailbox password.")
        ],
        Yahoo =>
        [
            Loc.T("登录 Yahoo 的 Account Security（账户安全）页面。", "Sign in to your Yahoo Account Security page."),
            Loc.T("在 External connections 下点击 Create app password，填写名称后点击 Generate password。", "Under External connections, click Create app password, enter a name and click Generate password."),
            Loc.T("把生成的密码填在下面。部分账号没有 Create app password 这一项，这样的账号无法连接。", "Enter the generated password below. Some accounts have no Create app password option and cannot be connected.")
        ],
        Aol =>
        [
            Loc.T("登录 AOL 的 Account Security（账户安全）页面。", "Sign in to your AOL Account Security page."),
            Loc.T("点击 Generate app password（或 Generate and manage app passwords），再点 Get Started，填写名称后点击 Generate password。",
                "Click Generate app password (or Generate and manage app passwords), then Get Started; enter a name and click Generate password."),
            Loc.T("把生成的密码填在下面。", "Enter the generated password below.")
        ],
        Yandex =>
        [
            Loc.T("在 Yandex 邮箱网页版的设置中打开 Email clients，勾选 From the imap.yandex.com server via IMAP 和 App passwords and OAuth tokens，保存。",
                "In Yandex Mail's settings on the web, open Email clients, tick From the imap.yandex.com server via IMAP and App passwords and OAuth tokens, and save."),
            Loc.T("在 Yandex ID 的 App passwords 页面点击 Create an app password，类型选 Mail，填写名称后继续。", "On the App passwords page of Yandex ID, click Create an app password, choose Mail as the type, enter a name and go on."),
            Loc.T("密码只显示一次，把它填在下面。", "The password is shown once. Enter it below.")
        ],
        MailRu =>
        [
            Loc.T("在 Mail.ru 邮箱网页版进入 Настройки → Все настройки → Безопасность → Пароли для внешних приложений。账号需要已绑定手机号。",
                "On the Mail.ru website, open Настройки → Все настройки → Безопасность → Пароли для внешних приложений. The account needs a phone number linked."),
            Loc.T("点击 Создать，填写名称后点 Продолжить，选择 Полный доступ к Почте。", "Click Создать, enter a name and click Продолжить, then choose Полный доступ к Почте."),
            Loc.T("把生成的密码填在下面。", "Enter the generated password below.")
        ],
        Fastmail =>
        [
            Loc.T("在 Fastmail 网页版进入 Settings → Privacy & Security，在 Connected apps & API tokens 下点击 Manage app passwords and access。",
                "On the Fastmail website, open Settings → Privacy & Security and click Manage app passwords and access under Connected apps & API tokens."),
            Loc.T("点击 New app password，访问范围选 Mail, Contacts & Calendars，再点 Generate password。", "Click New app password, choose Mail, Contacts & Calendars as the access, then Generate password."),
            Loc.T("把生成的密码填在下面。Basic 套餐不提供 IMAP。", "Enter the generated password below. The Basic plan does not include IMAP.")
        ],
        _ =>
        [
            Loc.T("在邮箱网页版的设置中开启 IMAP 服务，需要授权码的一并生成。", "Turn on IMAP in the mailbox's web settings; where the service asks for an authorization code, generate one."),
            Loc.T("IMAP 服务器填主机名，例如 imap.example.com。只支持 993 端口的加密连接。", "Enter the IMAP server (for example imap.example.com). Only encrypted connections on port 993 are supported."),
            Loc.T("登录名不是邮箱地址的（例如公司邮箱用工号登录），把登录名填在“用户名”中；否则留空。",
                "If the mailbox signs in with a name other than the email address (a work mailbox may use an employee ID), enter it under User name; otherwise leave it empty.")
        ]
    };
}
