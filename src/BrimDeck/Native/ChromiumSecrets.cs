using System.IO;
using System.Security.Cryptography;
using System.Text;
using BrimDeck.Core;

namespace BrimDeck.Native;

// Electron desktop apps (Claude, Grok Bot, Cursor, Qoder, QwenWork) store secrets with Chromium's os_crypt: the AES key sits in
// the profile's Local State, wrapped with DPAPI for the current user, and each value is "v10", a 12-byte nonce, the AES-256-GCM
// ciphertext and a 16-byte tag. Callers clear both the key and the decrypted bytes when done.
internal static class ChromiumSecrets
{
    public static byte[] Key(string localState)
    {
        using var state = SharedFile.Parse(localState);
        var wrappedKey = Convert.FromBase64String(state.RootElement.Get("os_crypt").Get("encrypted_key").Text());
        if (!wrappedKey.AsSpan().StartsWith("DPAPI"u8)) throw new CryptographicException();
        return ProtectedData.Unprotect(wrappedKey.AsSpan(5).ToArray(), null, DataProtectionScope.CurrentUser);
    }

    public static byte[] Decrypt(byte[] key, string base64) => Decrypt(key, Convert.FromBase64String(base64));

    public static byte[] Decrypt(byte[] key, ReadOnlySpan<byte> data)
    {
        if (data.Length < 31 || !data.StartsWith("v10"u8)) throw new CryptographicException();
        var plain = new byte[data.Length - 31];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(data.Slice(3, 12), data.Slice(15, plain.Length), data.Slice(data.Length - 16), plain);
        return plain;
    }

    public static string DecryptUtf8(string localState, string base64) =>
        DecryptWith(localState, Convert.FromBase64String(base64), static plain => Encoding.UTF8.GetString(plain));

    public static string DecryptUtf8(string localState, ReadOnlySpan<byte> data) =>
        DecryptWith(localState, data, static plain => Encoding.UTF8.GetString(plain));

    public static T DecryptWith<T>(string localState, ReadOnlySpan<byte> data, Func<byte[], T> read)
    {
        byte[]? key = null, plain = null;
        try
        {
            key = Key(localState);
            plain = Decrypt(key, data);
            return read(plain);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }
}
