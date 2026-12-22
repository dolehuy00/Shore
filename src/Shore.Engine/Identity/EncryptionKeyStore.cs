using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Shore.Core.Platform;
using Shore.Engine.Api;
using Shore.Engine.Chat;

namespace Shore.Engine.Identity;

/// <summary>
/// This device's key for being given group keys (docs/24-group-e2e.md §4.1), apart from the device key, which only signs.
/// <see cref="Card"/> is its public half signed by the device key, for others.
/// </summary>
public sealed class DeviceEncryptionKey(ECDiffieHellman key, KeyCard card) : IDisposable
{
    public ECDiffieHellman Key { get; } = key;

    public KeyCard Card { get; } = card;

    public void Dispose() => Key.Dispose();
}

/// <summary>
/// Loads the encryption key, creating it when there is none. File: the time it was made (8 bytes) and the PKCS#8 key,
/// protected by <see cref="ISecretProtector"/> like the identity next to it.
/// </summary>
public sealed class EncryptionKeyStore(AppPaths paths, ISecretProtector protector, TimeProvider timeProvider, ILogger<EncryptionKeyStore> logger)
{
    private const int TimeLength = 8;

    public DeviceEncryptionKey LoadOrCreate(DeviceIdentity identity)
    {
        if (File.Exists(paths.EncryptionKeyFile))
        {
            try
            {
                return Load(Read()!, identity);
            }
            catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
            {
                // As with the identity: kept for diagnosis. Members give the new key the group keys again.
                Set(null, "broken");
                logger.LogWarning(ex, "The encryption key could not be read. A new one will be created.");
            }
        }

        using ECDiffieHellman created = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        byte[] pkcs8 = created.ExportPkcs8PrivateKey();
        byte[] content = new byte[TimeLength + pkcs8.Length];
        try
        {
            BinaryPrimitives.WriteInt64LittleEndian(content, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
            pkcs8.CopyTo(content, TimeLength);
            Set(content);
            return Load(content, identity);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
            CryptographicOperations.ZeroMemory(content);
        }
    }

    /// <summary>What a backup keeps; null when there is no key yet. The caller clears it after use.</summary>
    public byte[]? Read() => File.Exists(paths.EncryptionKeyFile) ? protector.Unprotect(File.ReadAllBytes(paths.EncryptionKeyFile)) : null;

    /// <summary>Replaces the key with a restored one; with null (a backup from before there was one) the next start makes a new one.</summary>
    /// <param name="suffix">The current file is kept next to it with this in its name.</param>
    public void Set(byte[]? content, string suffix = "replaced")
    {
        string path = paths.EncryptionKeyFile;
        if (File.Exists(path))
        {
            File.Move(path, $"{path}.{suffix}-{timeProvider.GetUtcNow():yyyyMMddHHmmss}", overwrite: true);
        }

        if (content is not null)
        {
            string temp = path + ".tmp";
            File.WriteAllBytes(temp, protector.Protect(content));
            File.Move(temp, path);
        }
    }

    private static DeviceEncryptionKey Load(byte[] content, DeviceIdentity identity)
    {
        if (content.Length <= TimeLength)
        {
            throw new InvalidDataException("Encryption key file has an unknown format.");
        }

        ECDiffieHellman key = ECDiffieHellman.Create();
        try
        {
            key.ImportPkcs8PrivateKey(content.AsSpan(TimeLength), out _);
            var card = new KeyCard(
                identity.Certificate.PublicKey.ExportSubjectPublicKeyInfo(), key.ExportSubjectPublicKeyInfo(), BinaryPrimitives.ReadInt64LittleEndian(content), []);
            using ECDsa device = identity.Certificate.GetECDsaPrivateKey()!;
            return new DeviceEncryptionKey(key, card with { Sig = GroupChatSignature.SignCard(device, card) });
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}
