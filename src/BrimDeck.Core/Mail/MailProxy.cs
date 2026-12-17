using System.Net;
using MailKit.Net.Proxy;

namespace BrimDeck.Core.Mail;

// Mailboxes are reached the way the app's HTTPS requests are: through the system proxy (Windows' proxy settings, or the
// HTTPS_PROXY and NO_PROXY variables when they are set). .NET reads Windows' settings again whenever they change, and each
// connection asks anew, so turning the proxy on or off takes effect at the next connection without a restart.
internal static class MailProxy
{
    public static IProxyClient? System(string host, int port) => For(HttpClient.DefaultProxy, host, port);

    // A mailbox is reached over TLS, as an HTTPS address is, so the proxy is asked for https://host:port: the proxy and the
    // bypass list that apply to HTTPS apply to the mailbox. Null: no proxy, or the host is bypassed; connect directly.
    internal static IProxyClient? For(IWebProxy system, string host, int port)
    {
        var target = new UriBuilder(Uri.UriSchemeHttps, host, port).Uri;
        if (system.IsBypassed(target) || system.GetProxy(target) is not { } proxy || proxy == target) return null;
        var credential = system.Credentials?.GetCredential(proxy, "Basic");
        return proxy.Scheme.ToLowerInvariant() switch
        {
            "http" => credential is null ? new HttpProxyClient(proxy.Host, proxy.Port) : new HttpProxyClient(proxy.Host, proxy.Port, credential),
            "https" => credential is null ? new HttpsProxyClient(proxy.Host, proxy.Port) : new HttpsProxyClient(proxy.Host, proxy.Port, credential),
            "socks4" => credential is null ? new Socks4Client(proxy.Host, proxy.Port) : new Socks4Client(proxy.Host, proxy.Port, credential),
            "socks4a" => credential is null ? new Socks4aClient(proxy.Host, proxy.Port) : new Socks4aClient(proxy.Host, proxy.Port, credential),
            "socks5" => credential is null ? new Socks5Client(proxy.Host, proxy.Port) : new Socks5Client(proxy.Host, proxy.Port, credential),
            // A kind of proxy MailKit cannot speak: as before, directly.
            _ => null
        };
    }
}
