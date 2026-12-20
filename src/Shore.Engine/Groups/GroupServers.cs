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
    /// <summary>Asks each server IT set who it is, and adds those heard announcing themselves.</summary>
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
                found.Add(new GroupServerStatus(
                    $"{peer.Address}:{peer.ApiPort}", peer.DisplayName, peer.DeviceId, peer.AppVersion, null, new IPEndPoint(peer.Address, peer.ApiPort)));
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

        return notServer ?? new GroupServerStatus(address, null, null, null, L.T("Không kết nối được"));
    }
}
