using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BrimDeck.Core;

namespace BrimDeck.Native;

// The Grok Bot desktop app keeps its sign-ins in %APPDATA%\Grok Bot\sand-secrets.json: "cursor-accounts" is a JSON
// string naming the active account, and each account's tokens are encrypted with the app's own os_crypt key. Only the
// active account's access token is read; the refresh token is never touched.
internal static class GrokBotDesktopReader
{
    public static GrokBotSignIn Read(DataLocations locations)
    {
        var folder = locations.GrokBotDirectory ?? GrokBotUsage.Folder(locations.Roaming);
        var secrets = Path.Combine(folder, "sand-secrets.json");
        if (!File.Exists(secrets)) return new(Directory.Exists(folder), "");
        try
        {
            string accountsText;
            using (var file = SharedFile.Parse(secrets)) accountsText = file.RootElement.Get("cursor-accounts").Text();
            if (accountsText.Length == 0) return new(true, "");
            string encrypted;
            using (var accounts = JsonDocument.Parse(accountsText))
            {
                var root = accounts.RootElement;
                encrypted = root.Get("accounts").Get(root.Get("active").Text()).Get("cursor-access-token").Text();
            }
            if (encrypted.Length == 0) return new(true, "");
            return new(true, ChromiumSecrets.DecryptUtf8(Path.Combine(folder, "Local State"), encrypted).Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or CryptographicException or ArgumentException)
        { return new(true, "", true); }
    }
}
