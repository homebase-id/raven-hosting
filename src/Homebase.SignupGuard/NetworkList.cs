using System.Buffers.Binary;
using System.Globalization;
using System.Net;

namespace Homebase.SignupGuard;

/// <summary>
/// Which network (AS number: an internet or hosting provider) an address belongs to. Read from iptoasn.com's
/// ip2asn-combined.tsv: first address, last address, AS number (0 is nobody's), country, name; sorted, not overlapping.
/// </summary>
public sealed class NetworkList
{
    private readonly UInt128[] _starts;
    private readonly UInt128[] _ends;
    private readonly long[] _networks;

    private NetworkList(List<(UInt128 Start, UInt128 End, long Network)> ranges)
    {
        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
        _starts = ranges.Select(r => r.Start).ToArray();
        _ends = ranges.Select(r => r.End).ToArray();
        _networks = ranges.Select(r => r.Network).ToArray();
    }

    public int Count => _starts.Length;

    /// <summary>Throws <see cref="FormatException"/> on a line that is not one, so a broken download is never used</summary>
    public static NetworkList Read(TextReader reader)
    {
        // The whole list has some 580,000: growing to that would copy it over and over
        var ranges = new List<(UInt128, UInt128, long)>(600_000);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t', 4);
            if (fields.Length < 3 || !IPAddress.TryParse(fields[0], out var start) ||
                !IPAddress.TryParse(fields[1], out var end) ||
                !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var network))
            {
                throw new FormatException($"Line {ranges.Count + 1} of the network list is not a range");
            }
            if (network != 0)
            {
                ranges.Add((Number(start), Number(end), network));
            }
        }
        return new NetworkList(ranges);
    }

    /// <summary>The AS number; null when the address is nobody's</summary>
    public long? Find(IPAddress ip)
    {
        var number = Number(ip);
        var at = Array.BinarySearch(_starts, number);
        // Not a range's first address: the range before where it would go
        var range = at >= 0 ? at : ~at - 1;
        return range >= 0 && number <= _ends[range] ? _networks[range] : null;
    }

    // IPv4 as IPv4-mapped IPv6, so both are in one order
    private static UInt128 Number(IPAddress ip) =>
        BinaryPrimitives.ReadUInt128BigEndian(ip.MapToIPv6().GetAddressBytes());
}
