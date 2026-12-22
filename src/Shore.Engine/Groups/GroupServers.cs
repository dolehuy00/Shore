using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Core.Localization;
using Shore.Core.Settings;
using Shore.Engine.Api;
using Shore.Engine.Discovery;
using Shore.Engine.Settings;

namespace Shore.Engine.Groups;

/// <summary>A group server as one check found it.</summary>
/// <param name="Address">As IT set it, or where it announced itself from.</param>
/// <param name="Error">Why it cannot be used; null when it answered as a group server.</param>
/// <param name="Endpoint">Where it answered, to create groups there.</param>
public sealed record GroupServerStatus(string Address, string? Name, DeviceId? Id, string? Version, string? Error, IPEndPoint? Endpoint = null);

/// <summary>
/// The group servers this device knows (docs/23-group-server.md §5.1): those IT set (policy
/// <c>GroupServerAddresses</c>), then those announcing themselves. Groups can be created on those that answer (G3).
/// </summary>
public sealed class GroupServers(SettingsService settings, PeerDirectory directory, PeerClient client, ILogger<GroupServers> logger)
{
    /// <summary>
    /// What to check when a server does not answer: from here, one that is off and one behind a firewall look the same.
    /// </summary>
    public static string FirewallHint =>
        L.T("Nếu máy chủ vẫn đang chạy, có thể tường lửa đang chặn: Windows chặn kết nối tới khi mạng trên máy đó để là Public.");

    /// <summary>Asks each server who it is: those IT set, then those heard announcing themselves.</summary>
    public async Task<IReadOnlyList<GroupServerStatus>> CheckAsync(CancellationToken cancellationToken)
    {
        var found = new List<GroupServerStatus>();
        foreach (string address in settings.Current.GroupServerAddresses)
        {
            found.Add(await CheckAsync(address, cancellationToken));
        }

        foreach (PeerInfo peer in directory.Snapshot().Where(p => p is { IsGroupServer: true, State: PeerState.Online }))
        {
            if (!found.Exists(f => f.Id == peer.DeviceId))
            {
                var endpoint = new IPEndPoint(peer.Address, peer.ApiPort);
                string? error = null;
                try
                {
                    await client.HelloAsync(endpoint, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or PeerApiException)
                {
                    // Its announcements get out through a firewall that lets nobody in.
                    logger.LogDebug(ex, "Group server {Server} heard at {Endpoint} did not answer", peer.DeviceId, endpoint);
                    error = $"{L.T("Thấy máy chủ trên mạng nhưng không kết nối được.")} {FirewallHint}";
                }

                found.Add(new GroupServerStatus(endpoint.ToString(), peer.DisplayName, peer.DeviceId, peer.AppVersion, error, endpoint));
            }
        }

        return found;
    }

    /// <summary>A configured "host" or "host:port"; without a port, the group server's own.</summary>
    private async Task<GroupServerStatus> CheckAsync(string address, CancellationToken cancellationToken)
    {
        ManualTarget target = ManualTarget.Parse(address);
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(target.Host, out IPAddress? literal)
                ? [literal]
                : await Dns.GetHostAddressesAsync(target.Host, AddressFamily.InterNetwork, cancellationToken);
        }
        catch (SocketException ex)
        {
            logger.LogDebug(ex, "Cannot resolve group server {Address}", address);
            return new GroupServerStatus(address, null, null, null, L.T("Không tìm thấy tên máy"));
        }

        GroupServerStatus? notServer = null;
        foreach (IPAddress ip in addresses)
        {
            try
            {
                var endpoint = new IPEndPoint(ip, target.Port ?? EffectiveSettings.DefaultGroupServerPort);
                (HelloResponse hello, DeviceId id) = await client.HelloAsync(endpoint, cancellationToken);
                var status = new GroupServerStatus(address, hello.Name, id, hello.App, null, endpoint);
                if (hello.Caps?.Contains(PresenceCapabilities.GroupServer) == true)
                {
                    return status;
                }

                notServer = status with { Error = L.T("Máy này chạy Shore nhưng không phải máy chủ nhóm") };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or PeerApiException)
            {
                logger.LogDebug(ex, "Group server {Address} did not answer at {Ip}", address, ip);
            }
        }

        return notServer ?? new GroupServerStatus(address, null, null, null, $"{L.T("Không kết nối được.")} {FirewallHint}");
    }
}
