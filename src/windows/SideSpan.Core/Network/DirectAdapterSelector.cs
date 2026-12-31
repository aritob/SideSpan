using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SideSpan.Core.Network;

public sealed record DirectAdapterInfo(
    string Name,
    string Description,
    int IfIndexV4,
    int IfIndexV6,
    bool IsUp,
    IPAddress? IPv4Address,
    IPAddress? IPv6LinkLocalAddress,
    bool HasDefaultGateway,
    IPAddress? IPv4Mask = null,
    int IPv4PrefixLength = 0);

/// <summary>
/// Selects the direct wired Gigabit Ethernet adapter, strictly excluding Wi-Fi, VPN/TUN, and VMware virtual adapters.
/// </summary>
public static class DirectAdapterSelector
{
    private static readonly string[] ExcludedNameTokens =
    [
        "WLAN", "Wi-Fi", "Wireless", "VMnet", "VirtualBox", "Mihomo", "Clash", "Tailscale", "ZeroTier", "Hyper-V", "vEthernet", "Bluetooth",
        "WFP Native MAC", "WFP 802.3", "QoS Packet Scheduler", "LightWeight Filter", "NDIS Capture",
        "WAN Miniport", "Kernel Debug Network Adapter", "VPN", "VNIC"
    ];

    public static DirectAdapterInfo? FindDirectAdapter(string? preferredName = null)
    {
        var all = NetworkInterface.GetAllNetworkInterfaces();

        if (!string.IsNullOrWhiteSpace(preferredName))
        {
            var exact = all.FirstOrDefault(n => string.Equals(n.Name, preferredName, StringComparison.OrdinalIgnoreCase));
            if (exact != null && IsEligibleWiredAdapter(exact))
                return ToInfo(exact);
        }

        var candidates = all
            .Where(IsEligibleWiredAdapter)
            .Select(ToInfo)
            .Where(i => i.IsUp && (i.IPv4Address != null || i.IPv6LinkLocalAddress != null))
            .OrderByDescending(i => !i.HasDefaultGateway) // Direct point-to-point cable has no default gateway
            .ThenByDescending(i => i.IPv6LinkLocalAddress != null)
            .ThenByDescending(i => i.IPv4Address != null)
            .FirstOrDefault();

        return candidates;
    }

    public static bool IsEligibleWiredAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.Tunnel)
            return false;

        if (nic.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT))
            return false;

        string combined = $"{nic.Name} {nic.Description}";
        return !ExcludedNameTokens.Any(tok => combined.Contains(tok, StringComparison.OrdinalIgnoreCase));
    }

    public static DirectAdapterInfo ToInfo(NetworkInterface nic)
    {
        var props = nic.GetIPProperties();
        int idxV4 = 0, idxV6 = 0;
        try { idxV4 = props.GetIPv4Properties()?.Index ?? 0; } catch { }
        try { idxV6 = props.GetIPv6Properties()?.Index ?? idxV4; } catch { idxV6 = idxV4; }

        IPAddress? v4 = props.UnicastAddresses
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));

        IPAddress? v6 = props.UnicastAddresses
            .Select(u => u.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6 && a.IsIPv6LinkLocal);

        bool hasGateway = props.GatewayAddresses.Any(g =>
            !IPAddress.Any.Equals(g.Address) && !IPAddress.IPv6Any.Equals(g.Address));

        var unicast = props.UnicastAddresses.FirstOrDefault(u => u.Address.Equals(v4));
        return new DirectAdapterInfo(
            Name: nic.Name,
            Description: nic.Description,
            IfIndexV4: idxV4,
            IfIndexV6: idxV6,
            IsUp: nic.OperationalStatus == OperationalStatus.Up,
            IPv4Address: v4,
            IPv6LinkLocalAddress: v6,
            HasDefaultGateway: hasGateway,
            IPv4Mask: unicast?.IPv4Mask,
            IPv4PrefixLength: unicast?.PrefixLength ?? 0);
    }
}
