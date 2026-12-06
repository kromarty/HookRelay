using System.Net;
using System.Net.Sockets;

namespace HookRelay.Core.Security;

/// <summary>
/// Checks resolved IP addresses against forbidden SSRF networks (ARCHITECTURE.md section 10).
/// </summary>
public static class IpAddressSafetyValidator
{
    private static readonly IPNetwork[] _forbiddenIpv4Networks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4")
    ];

    private static readonly IPNetwork[] _forbiddenIpv6Networks =
    [
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8")
    ];

    public static bool IsPublicAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            foreach (var network in _forbiddenIpv4Networks)
            {
                if (network.Contains(address))
                {
                    return false;
                }
            }

            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            // ScopeId on link-local addresses must be stripped before network containment checks.
            if (address.ScopeId != 0)
            {
                address = new IPAddress(address.GetAddressBytes());
            }

            foreach (var network in _forbiddenIpv6Networks)
            {
                if (network.Contains(address))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }
}

