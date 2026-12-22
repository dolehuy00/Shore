using Shore.Core.Audio;
using Shore.Core.Platform;

namespace Shore.Core.Settings;

/// <summary>
/// Combines defaults, user settings and IT policies into <see cref="EffectiveSettings"/>.
/// Pure function so the precedence rules are easy to test.
/// </summary>
public static class SettingsResolver
{
    public static EffectiveSettings Resolve(
        ShoreSettings user,
        IPolicyProvider policy,
        string defaultDisplayName,
        string defaultDownloadDirectory)
    {
        var locked = new HashSet<string>(StringComparer.Ordinal);

        string downloadDirectory = NonEmpty(user.DownloadDirectory) ?? defaultDownloadDirectory;
        if (NonEmpty(policy.GetString(PolicyNames.DownloadDirectory)) is { } policyDownloadDirectory)
        {
            downloadDirectory = Environment.ExpandEnvironmentVariables(policyDownloadDirectory);
            locked.Add(nameof(ShoreSettings.DownloadDirectory));
        }

        TimeSpan offerLifetime = user.OfferLifetimeHours is > 0
            ? TimeSpan.FromHours(user.OfferLifetimeHours.Value)
            : EffectiveSettings.DefaultOfferLifetime;
        offerLifetime = Min(offerLifetime, EffectiveSettings.MaxOfferLifetime);
        if (policy.GetInt32(PolicyNames.MaxOfferLifetimeHours) is > 0 and var maxHours)
        {
            // A ceiling, not a fixed value: the user may still choose something shorter.
            offerLifetime = Min(offerLifetime, TimeSpan.FromHours(maxHours));
        }

        TimeSpan reconnectWindow = user.ReconnectWindowSeconds is > 0
            ? TimeSpan.FromSeconds(user.ReconnectWindowSeconds.Value)
            : EffectiveSettings.DefaultReconnectWindow;
        if (policy.GetInt32(PolicyNames.ReconnectWindowSeconds) is > 0 and var policyReconnect)
        {
            reconnectWindow = TimeSpan.FromSeconds(policyReconnect);
            locked.Add(nameof(ShoreSettings.ReconnectWindowSeconds));
        }

        reconnectWindow = Clamp(reconnectWindow, EffectiveSettings.MinReconnectWindow, EffectiveSettings.MaxReconnectWindow);

        int discoveryPort = ValidPort(user.DiscoveryPort) ?? EffectiveSettings.DefaultDiscoveryPort;
        if (ValidPort(policy.GetInt32(PolicyNames.DiscoveryPort)) is { } policyDiscoveryPort)
        {
            discoveryPort = policyDiscoveryPort;
            locked.Add(nameof(ShoreSettings.DiscoveryPort));
        }

        int apiPort = ValidPort(user.ApiPort) ?? EffectiveSettings.DefaultApiPort;
        if (ValidPort(policy.GetInt32(PolicyNames.ApiPort)) is { } policyApiPort)
        {
            apiPort = policyApiPort;
            locked.Add(nameof(ShoreSettings.ApiPort));
        }

        // EnableBridge pins the role either way; otherwise AllowBridge = 0 forbids it.
        bool bridgeEnabled = user.EnableBridge;
        if (policy.GetBoolean(PolicyNames.EnableBridge) is { } forcedBridge)
        {
            bridgeEnabled = forcedBridge;
            locked.Add(nameof(ShoreSettings.EnableBridge));
        }
        else if (policy.GetBoolean(PolicyNames.AllowBridge) == false)
        {
            bridgeEnabled = false;
            locked.Add(nameof(ShoreSettings.EnableBridge));
        }

        IReadOnlyList<string> bridgeAddresses = user.BridgeAddresses ?? [];
        if (policy.GetStringList(PolicyNames.BridgeAddresses) is { } policyBridges)
        {
            bridgeAddresses = policyBridges;
            locked.Add(nameof(ShoreSettings.BridgeAddresses));
        }

        IReadOnlyList<string> probeSubnets = user.ProbeSubnets ?? [];
        if (policy.GetStringList(PolicyNames.ProbeSubnets) is { } policySubnets)
        {
            probeSubnets = policySubnets;
            locked.Add(nameof(ShoreSettings.ProbeSubnets));
        }

        return new EffectiveSettings
        {
            DisplayName = NonEmpty(user.DisplayName)?.Trim() ?? defaultDisplayName,
            DownloadDirectory = downloadDirectory,
            CreateSenderSubfolders = user.CreateSenderSubfolders,
            OfferLifetime = offerLifetime,
            ReconnectWindow = reconnectWindow,
            AlwaysSnapshotBeforeSend = user.AlwaysSnapshotBeforeSend,
            AutoAcceptLimitGb = user.AutoAcceptLimitGb is > 0 and var gb ? Math.Min(gb, EffectiveSettings.MaxAutoAcceptLimitGb) : EffectiveSettings.DefaultAutoAcceptLimitGb,
            ChatAutoDownloadPictures = user.ChatAutoDownloadPictures ?? true,
            QuickSendHotkey = user.QuickSendHotkey ?? true,
            QuickSendShortcut = Hotkey.Parse(user.QuickSendShortcut) ?? Hotkey.Default,
            AudioLatency = user.AudioLatency?.ToLowerInvariant() switch
            {
                "stable" => AudioLatency.Stable,
                "preserve" => AudioLatency.Preserve,
                _ => AudioLatency.Low,
            },
            AudioOutputDevice = string.IsNullOrWhiteSpace(user.AudioOutputDevice) ? null : user.AudioOutputDevice,
            AudioControllers = new HashSet<string>(user.AudioControllers ?? [], StringComparer.Ordinal),
            ListenVolumes = (user.ListenVolumes ?? new()).ToDictionary(
                p => p.Key, p => Math.Clamp(p.Value, 0, EffectiveSettings.MaxListenVolume), StringComparer.Ordinal),
            AudioFromMicrophone = string.Equals(user.AudioSource, "mic", StringComparison.OrdinalIgnoreCase),
            DiscoveryPort = discoveryPort,
            ApiPort = apiPort,
            BridgeEnabled = bridgeEnabled,
            BridgeAddresses = bridgeAddresses,
            GroupServerAddresses = policy.GetStringList(PolicyNames.GroupServerAddresses) ?? [],
            GroupServerMessageDays = policy.GetInt32(PolicyNames.GroupServerMessageDays) is > 0 and var days ? days : null,
            GroupServerFileDays = policy.GetInt32(PolicyNames.GroupServerFileDays) is > 0 and var fileDays ? fileDays : EffectiveSettings.DefaultGroupServerFileDays,
            GroupServerFileQuotaBytes =
                (long)(policy.GetInt32(PolicyNames.GroupServerFileQuotaGB) is > 0 and var quotaGb ? quotaGb : EffectiveSettings.DefaultGroupServerFileQuotaGb) << 30,
            ProbeSubnets = probeSubnets,
            GroupsEnabled = policy.GetBoolean(PolicyNames.DisableGroups) != true,
            LockedSettings = locked,
        };
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static int? ValidPort(int? port) => port is > 0 and <= 65535 ? port : null;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) =>
        value < min ? min : value > max ? max : value;
}
