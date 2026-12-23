using System.Net;
using System.Net.Sockets;

namespace Homebase.SignupGuard;

/// <summary>
/// An address as the limits count it. One person usually has a whole IPv6 /64, so that is what counts as their
/// address, and the /48 around it is the subnet.
/// </summary>
internal sealed record VisitorAddress(IPAddress Ip, string Key, string Subnet)
{
    public static VisitorAddress Parse(string? text)
    {
        if (!IPAddress.TryParse(text?.Trim(), out var ip))
        {
            throw new InvalidGuardInputException("ip is not an address");
        }
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }
        return ip.AddressFamily == AddressFamily.InterNetwork
            ? new VisitorAddress(ip, ip.ToString(), Block(ip, 24))
            : new VisitorAddress(ip, Block(ip, 64), Block(ip, 48));
    }

    /// <summary>
    /// Not an address on the internet: the identity host is seeing its own load balancer instead of the visitor
    /// </summary>
    public bool IsPrivate => PrivateRanges.Any(r => r.Contains(Ip));

    private static readonly IPNetwork[] PrivateRanges = new[]
    {
        "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "::1/128", "fc00::/7", "fe80::/10",
    }.Select(IPNetwork.Parse).ToArray();

    private static string Block(IPAddress ip, int prefix)
    {
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, prefix / 8, bytes.Length - prefix / 8);
        return $"{new IPAddress(bytes)}/{prefix}";
    }
}

internal static class IpRanges
{
    /// <summary>
    /// An address or a range, written the one way; refused when it is neither, or is everything. An IPv6 address is its
    /// /64, as the limits count it: everyone at one place has a different one in it.
    /// </summary>
    public static string Normalize(string text)
    {
        var range = text.Trim();
        // .NET also reads 203.0.113 as 203.0.0.113, and 010.0.0.1 as 8.0.0.1: another place than was meant
        if (!range.Contains(':') && !IsWholeIPv4(range.Split('/')[0]))
        {
            throw new InvalidGuardInputException($"'{range}' is not an IP address or a range like 203.0.113.0/24");
        }
        if (IPAddress.TryParse(range, out _))
        {
            return VisitorAddress.Parse(range).Key;
        }
        if (!IPNetwork.TryParse(range, out var network))
        {
            throw new InvalidGuardInputException($"'{range}' is not an IP address or a range like 203.0.113.0/24");
        }
        // A slip like /0 would switch the address limits off for everyone
        if (network.PrefixLength < (network.BaseAddress.AddressFamily == AddressFamily.InterNetwork ? 16 : 32))
        {
            throw new InvalidGuardInputException($"'{range}' is too wide to trust: /16 at most, or /32 for IPv6");
        }
        return network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 && network.PrefixLength > 64
            ? VisitorAddress.Parse(network.BaseAddress.ToString()).Key
            : network.ToString();
    }

    private static bool IsWholeIPv4(string text) =>
        text.Split('.') is { Length: 4 } parts && parts.All(p => byte.TryParse(p, out var part) && part.ToString() == p);

    public static bool Contain(IEnumerable<string> ranges, IPAddress ip) =>
        ranges.Any(r => r.Contains('/') ? IPNetwork.Parse(r).Contains(ip) : IPAddress.Parse(r).Equals(ip));
}
