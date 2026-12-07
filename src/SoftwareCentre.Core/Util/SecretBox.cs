using System.Security.Cryptography;
using System.Text;

namespace SoftwareCentre.Core.Util;

/// <summary>
/// Encrypts stored secrets (SSH keys and passwords, SMTP password, ntfy token) with AES-256-GCM. The key is a random
/// file in the server's locked data folder (Administrators and SYSTEM only), so the secrets in the state file are
/// useless without it. Encrypted values look like "v1:base64".
/// </summary>
public static class SecretBox
{
    static byte[]? _key;
    static string KeyPath => Path.Combine(AppPaths.ServerData, "secrets.key");

    static byte[] Key()
    {
        if (_key != null) return _key;
        lock (typeof(SecretBox))
        {
            if (_key != null) return _key;
            if (File.Exists(KeyPath))
            {
                var k = File.ReadAllBytes(KeyPath);
                if (k.Length == 32) return _key = k;
            }
            Directory.CreateDirectory(AppPaths.ServerData);
            var key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllBytes(KeyPath, key);
            return _key = key;
        }
    }

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(Key(), 16)) aes.Encrypt(nonce, data, cipher, tag);
        return "v1:" + Convert.ToBase64String(nonce.Concat(cipher).Concat(tag).ToArray());
    }

    public static string? Unprotect(string? sealedValue)
    {
        if (string.IsNullOrEmpty(sealedValue) || !sealedValue.StartsWith("v1:")) return null;
        try
        {
            var all = Convert.FromBase64String(sealedValue[3..]);
            var nonce = all[..12];
            var tag = all[^16..];
            var cipher = all[12..^16];
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(Key(), 16)) aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }
}
