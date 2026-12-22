using Microsoft.Extensions.Logging;
using Shore.Engine.Groups;
using Shore.Engine.Identity;
using Shore.Engine.Monitoring;
using Shore.Engine.Settings;
using Shore.Engine.Storage;
using Shore.Engine.Trust;

namespace Shore.Engine;

/// <summary>
/// Entry point of the engine shared by the desktop app (and headless test hosts).
/// Prepares folders, settings, database schema, contacts and the device identity.
/// </summary>
public sealed class ShoreEngine(
    AppPaths paths,
    SettingsService settings,
    MigrationRunner migrations,
    IdentityStore identityStore,
    EncryptionKeyStore encryptionKeys,
    TrustStore trustStore,
    GroupStore groupStore,
    IdentityBackup backup,
    AuditLog audit,
    ILogger<ShoreEngine> logger) : IDisposable
{
    private DeviceIdentity? identity;
    private DeviceEncryptionKey? encryptionKey;

    public bool IsInitialized => identity is not null;

    public DeviceIdentity Identity => identity ?? throw new InvalidOperationException("Engine has not been initialized.");

    public DeviceEncryptionKey EncryptionKey => encryptionKey ?? throw new InvalidOperationException("Engine has not been initialized.");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (identity is not null)
        {
            return;
        }

        paths.EnsureCreated();
        settings.Load();
        await migrations.MigrateAsync(cancellationToken);
        await trustStore.LoadAsync(cancellationToken);
        await groupStore.LoadAsync(cancellationToken);
        await backup.ApplyPendingRestoreAsync(cancellationToken);
        DeviceIdentity loaded = identityStore.LoadOrCreate();
        encryptionKey = encryptionKeys.LoadOrCreate(loaded);
        identity = loaded;
        audit.Self = identity.DeviceId;

        logger.LogInformation(
            "Engine ready: {DisplayName} ({DeviceId}), data in {DataDirectory}",
            settings.Current.DisplayName,
            identity.DeviceId,
            paths.DataDirectory);
    }

    public void Dispose()
    {
        encryptionKey?.Dispose();
        identity?.Dispose();
    }
}
