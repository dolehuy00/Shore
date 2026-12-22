using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shore.Core.Platform;
using Shore.Engine.Api;
using Shore.Engine.Audio;
using Shore.Engine.Chat;
using Shore.Engine.Discovery;
using Shore.Engine.Groups;
using Shore.Engine.Monitoring;
using Shore.Engine.Identity;
using Shore.Engine.Settings;
using Shore.Engine.Storage;
using Shore.Engine.Transfers;
using Shore.Engine.Trust;

namespace Shore.Engine.Hosting;

/// <summary>
/// Hosted services start in registration order. Call <see cref="AddShoreEngine"/>, then
/// <see cref="AddTransfers"/>, <see cref="AddPeerApi"/> and <see cref="AddMulticastDiscovery"/>:
/// transfers load before the API serves them, and discovery announces the API port.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the engine. The caller must also register an <see cref="ISecretProtector"/>
    /// (platform-specific); <see cref="IPolicyProvider"/> defaults to no policies, <see cref="IAuditSink"/> to nowhere.
    /// </summary>
    public static IServiceCollection AddShoreEngine(this IServiceCollection services, AppPaths paths)
    {
        services.AddSingleton(paths);
        services.TryAddSingleton(new EngineOptions());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPolicyProvider>(NullPolicyProvider.Instance);
        services.TryAddSingleton<IFirewallInspector>(NullFirewallInspector.Instance);
        services.TryAddSingleton<IDirectoryInfo>(NullDirectoryInfo.Instance);
        services.TryAddSingleton<IAuditSink>(NullAuditSink.Instance);

        services.AddSingleton<SettingsStore>();
        services.AddSingleton<SettingsService>();
        services.AddSingleton<SqliteDatabase>();
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<IdentityStore>();
        services.AddSingleton<EncryptionKeyStore>();
        services.AddSingleton<IdentityBackup>();
        services.AddSingleton<TrustStore>();
        services.AddSingleton<GroupStore>();
        services.AddSingleton<PeerDirectory>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<PeerNaming>();
        services.AddSingleton<LocalDevice>();
        services.AddSingleton<ShoreEngine>();
        services.AddHostedService<EngineHostedService>();
        services.AddSingleton<DirectoryProfileService>();
        services.AddHostedService(sp => sp.GetRequiredService<DirectoryProfileService>());

        return services;
    }

    /// <summary>Registers sending and receiving files, and messages.</summary>
    public static IServiceCollection AddTransfers(this IServiceCollection services)
    {
        services.TryAddSingleton<IFileTagger>(NullFileTagger.Instance);
        services.TryAddSingleton<IExternalFileSource>(NullExternalFileSource.Instance);
        services.TryAddSingleton<IThumbnailMaker>(NullThumbnailMaker.Instance);
        services.AddSingleton<FileHasher>();
        services.AddSingleton<FileDownloader>();
        services.AddSingleton<UsageStatsService>();
        services.AddHostedService(sp => sp.GetRequiredService<UsageStatsService>());
        services.AddSingleton<OfferService>();
        services.AddSingleton<InboxService>();
        services.AddHostedService<TransferWorker>();
        // Sends only with an IMediaLibrary (Android).
        services.AddSingleton<PhotoBackupService>();
        services.AddHostedService(sp => sp.GetRequiredService<PhotoBackupService>());
        services.AddSingleton<ChatService>();
        services.AddHostedService(sp => sp.GetRequiredService<ChatService>());
        services.AddSingleton<GroupServerLog>();
        services.AddSingleton<GroupServerFiles>();
        services.AddSingleton<GroupChatService>();
        services.AddHostedService(sp => sp.GetRequiredService<GroupChatService>());

        return services;
    }

    /// <summary>
    /// Registers the HTTPS peer API (mutual TLS, served by <see cref="MiniHttpServer"/> unless another
    /// <see cref="ApiServer"/> replaces it), the client for calling peers, connecting,
    /// what runs over the API to see other subnets (PEX, the Bridge role), and groups.
    /// </summary>
    public static IServiceCollection AddPeerApi(this IServiceCollection services)
    {
        services.TryAddSingleton(new ApiServerOptions());
        services.AddSingleton<ApiServer, MiniHttpServer>();
        services.AddHostedService(sp => sp.GetRequiredService<ApiServer>());
        services.AddSingleton<PeerClient>();
        services.AddSingleton<PairingService>();

        services.AddSingleton<LocalPresence>();
        services.AddSingleton<ILocalPresence>(sp => sp.GetRequiredService<LocalPresence>());
        services.AddSingleton<ProbeHints>();
        services.AddSingleton<BridgeRegistry>();
        services.AddSingleton<PeerAvatars>();
        services.AddSingleton<ContactNames>();
        services.AddSingleton<BridgeClient>();
        services.AddHostedService(sp => sp.GetRequiredService<BridgeClient>());
        services.AddSingleton<PexService>();
        services.AddHostedService(sp => sp.GetRequiredService<PexService>());
        services.AddSingleton<GroupKeyStore>();
        services.AddSingleton<GroupKeys>();
        services.AddSingleton<GroupServerKeys>();
        services.AddSingleton<GroupService>();
        services.AddHostedService(sp => sp.GetRequiredService<GroupService>());
        services.AddSingleton<GroupServers>();
        // Plays only with an IAudioCapture (Windows), listens only with an IAudioOutput (Android).
        services.AddSingleton<AudioPasswords>();
        services.AddSingleton<AudioService>();

        return services;
    }

    /// <summary>Registers UDP discovery: multicast in the subnet, unicast probes beyond it, Subnet Probe.</summary>
    public static IServiceCollection AddMulticastDiscovery(this IServiceCollection services)
    {
        services.AddSingleton<IProbeTargetSource, ProbeTargets>();
        services.AddSingleton<ManualPeerFinder>();
        services.AddHostedService<MulticastDiscovery>();
        services.AddHostedService<SubnetScanner>();

        return services;
    }
}
