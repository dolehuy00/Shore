using System.Security.Cryptography;
using System.Text;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Identity;

namespace Shore.Engine.Groups;

/// <summary>
/// What is done with group keys (docs/24-group-e2e.md §4.2): sealing one for a member (ECDH with a key used once,
/// HKDF-SHA256, AES-256-GCM), and the key of the epoch before with that of the next. Every sealing key is used once, so
/// the nonce is zero; what it is for goes into deriving it.
/// </summary>
internal static class GroupKeyCrypto
{
    public const int KeyBytes = 32;
    private const int TagBytes = 16;

    /// <summary>Length of a sealed group key.</summary>
    public const int SealedBytes = KeyBytes + TagBytes;

    /// <summary>
    /// Says which key an epoch has without giving it away. The epoch's author signs it, so a key given by anyone else is
    /// known to be the right one, and wraps need no signature.
    /// </summary>
    public static byte[] Commit(string groupId, int epoch, byte[] key) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"shore-group-key/1\n{groupId}\n{epoch}"));

    /// <param name="card">Checked: <see cref="Chat.GroupChatSignature.VerifyCard"/>.</param>
    public static GroupKeyWrap Wrap(string groupId, int epoch, byte[] key, DeviceId to, KeyCard card)
    {
        using ECDiffieHellman once = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using ECDiffieHellman theirs = ECDiffieHellman.Create();
        theirs.ImportSubjectPublicKeyInfo(card.EncryptionKey, out _);
        byte[] ephemeral = once.ExportSubjectPublicKeyInfo();
        return new GroupKeyWrap(
            to.Value, card.CreatedAt, ephemeral, Seal(Derive(once, theirs, WrapInfo(groupId, epoch, ephemeral, card.EncryptionKey)), key));
    }

    /// <summary>Null when it is not for this key, or not the key of the epoch.</summary>
    public static byte[]? Unwrap(DeviceEncryptionKey mine, string groupId, int epoch, byte[] commit, GroupKeyWrap wrap)
    {
        try
        {
            using ECDiffieHellman theirs = ECDiffieHellman.Create();
            theirs.ImportSubjectPublicKeyInfo(wrap.Ephemeral, out _);
            return Open(Derive(mine.Key, theirs, WrapInfo(groupId, epoch, wrap.Ephemeral, mine.Card.EncryptionKey)), wrap.Sealed, groupId, epoch, commit);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The key of the epoch before <paramref name="epoch"/>, for whoever has that of <paramref name="epoch"/>.</summary>
    public static byte[] SealPrevious(string groupId, int epoch, byte[] key, byte[] previous) => Seal(PreviousKey(groupId, epoch, key), previous);

    /// <param name="commit">Of the epoch before <paramref name="epoch"/>.</param>
    public static byte[]? OpenPrevious(string groupId, int epoch, byte[] key, byte[] previous, byte[] commit) =>
        Open(PreviousKey(groupId, epoch, key), previous, groupId, epoch - 1, commit);

    private static byte[] PreviousKey(string groupId, int epoch, byte[] key) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, KeyBytes, info: Encoding.UTF8.GetBytes($"shore-group-previous/1\n{groupId}\n{epoch}"));

    private static byte[] WrapInfo(string groupId, int epoch, byte[] ephemeral, byte[] recipient) =>
        Encoding.UTF8.GetBytes($"shore-group-wrap/1\n{groupId}\n{epoch}\n{Convert.ToBase64String(ephemeral)}\n{Convert.ToBase64String(recipient)}");

    private static byte[] Derive(ECDiffieHellman mine, ECDiffieHellman theirs, byte[] info)
    {
        using ECDiffieHellmanPublicKey key = theirs.PublicKey;
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, mine.DeriveRawSecretAgreement(key), KeyBytes, info: info);
    }

    private static byte[] Seal(byte[] with, byte[] key)
    {
        byte[] result = new byte[SealedBytes];
        using var aes = new AesGcm(with, TagBytes);
        aes.Encrypt(new byte[AesGcm.NonceByteSizes.MaxSize], key, result.AsSpan(0, KeyBytes), result.AsSpan(KeyBytes));
        return result;
    }

    private static byte[]? Open(byte[] with, byte[] sealedKey, string groupId, int epoch, byte[] commit)
    {
        if (sealedKey.Length != SealedBytes)
        {
            return null;
        }

        byte[] key = new byte[KeyBytes];
        try
        {
            using var aes = new AesGcm(with, TagBytes);
            aes.Decrypt(new byte[AesGcm.NonceByteSizes.MaxSize], sealedKey.AsSpan(0, KeyBytes), sealedKey.AsSpan(KeyBytes), key);
        }
        catch (CryptographicException)
        {
            return null;
        }

        return CryptographicOperations.FixedTimeEquals(Commit(groupId, epoch, key), commit) ? key : null;
    }
}
