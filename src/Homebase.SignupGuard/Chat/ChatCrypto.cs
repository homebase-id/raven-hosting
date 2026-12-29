using System.Security.Cryptography;

namespace Homebase.SignupGuard.Chat;

/// <summary>
/// The encryption a Homebase identity's files and API calls use, matching odin-core and chat-kmp: AES-128-CBC with PKCS7
/// padding. A file's key header is its IV then its key, encrypted as one piece.
/// </summary>
internal static class ChatCrypto
{
    public const int KeySize = 16;

    public static byte[] RandomKey() => RandomNumberGenerator.GetBytes(KeySize);

    public static byte[] Encrypt(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, iv);
    }

    public static byte[] Decrypt(byte[] cipher, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(cipher, iv);
    }

    public static byte[] LockKeyHeader(byte[] fileIv, byte[] fileKey, byte[] sharedSecret, byte[] iv) =>
        Encrypt([.. fileIv, .. fileKey], sharedSecret, iv);

    public static (byte[] FileIv, byte[] FileKey) OpenKeyHeader(byte[] locked, byte[] sharedSecret, byte[] iv)
    {
        var header = Decrypt(locked, sharedSecret, iv);
        return header.Length == 2 * KeySize
            ? (header[..KeySize], header[KeySize..])
            : throw new CryptographicException("A key header is an IV and a key");
    }
}
