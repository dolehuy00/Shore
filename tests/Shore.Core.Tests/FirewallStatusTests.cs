using Shore.Core.Platform;

namespace Shore.Core.Tests;

public class FirewallStatusTests
{
    [Theory]
    // Allowed on Public only, while the Wi-Fi is Private and a VPN is Public.
    [InlineData(NetworkProfiles.Private | NetworkProfiles.Public, NetworkProfiles.Private | NetworkProfiles.Public, NetworkProfiles.Public, NetworkProfiles.Private)]
    [InlineData(NetworkProfiles.Private, NetworkProfiles.Private, NetworkProfiles.Private, NetworkProfiles.None)]
    [InlineData(NetworkProfiles.Private, NetworkProfiles.Private, NetworkProfiles.None, NetworkProfiles.Private)]
    // The firewall is off on Private: nothing is closed there.
    [InlineData(NetworkProfiles.Private | NetworkProfiles.Public, NetworkProfiles.Public, NetworkProfiles.Public, NetworkProfiles.None)]
    [InlineData(NetworkProfiles.Private, NetworkProfiles.None, NetworkProfiles.None, NetworkProfiles.None)]
    public void Each_active_network_type_needs_its_own_way_in(
        NetworkProfiles active, NetworkProfiles filtered, NetworkProfiles allowed, NetworkProfiles closed)
    {
        Assert.Equal(closed, new FirewallStatus(active, filtered, allowed, HasBlockRule: false).ClosedProfiles);
    }
}
