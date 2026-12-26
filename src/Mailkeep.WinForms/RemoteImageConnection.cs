using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace Mailkeep.WinForms;

internal static class RemoteImageConnection
{
    private static readonly IPNetwork[] Reserved = new[]
    {
        "0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
        "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.31.196.0/24", "192.52.193.0/24",
        "192.88.99.0/24", "192.175.48.0/24", "198.18.0.0/15",
        "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/4", "240.0.0.0/4",
        "2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"
    }.Select(prefix => IPNetwork.Parse(prefix)).ToArray();
    private static readonly IPNetwork GlobalV6 = IPNetwork.Parse("2000::/3");

    internal static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return (address.AddressFamily == AddressFamily.InterNetwork || GlobalV6.Contains(address))
            && !IsPrivate192(address) && !Reserved.Any(network => network.Contains(address));
    }

    // RFC 1918 private use: the /16 whose first two octets are 192 and 168.
    private static bool IsPrivate192(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var octets = address.GetAddressBytes();
        return octets[0] == 192 && octets[1] == 168;
    }

    internal static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await Dns.GetHostAddressesAsync(endpoint.Host, token);
        // The isolated smoke runner explicitly opts its literal loopback fixtures in.
        var fixture = IPAddress.TryParse(endpoint.Host, out var literal) && IPAddress.IsLoopback(literal)
            && AppContext.TryGetSwitch("Mailkeep.AllowLoopbackImageFixtures", out var enabled) && enabled;
        var permitted = addresses.Where(address => IsPublic(address) || (fixture && address.Equals(literal))).ToArray();
        if (permitted.Length == 0) throw new HttpRequestException("Image site has no public address.");
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(permitted, endpoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
