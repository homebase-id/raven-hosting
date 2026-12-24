using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Raven.Hosting;

/// <summary>
/// Checks that a typed identity answers as a Homebase identity before the browser is sent there to sign in, as the
/// chat app does (chat-kmp, IdentityPing.kt): one GET of /api/v2/health/ping. Only a server that answered, and not
/// with 200 or a 5xx, is called "not a Homebase identity"; not reaching it says nothing about the name.
/// </summary>
public class IdentityPing(IHttpClientFactory httpClientFactory, ILogger<IdentityPing> logger)
{
    public const string HttpClientName = "identity-ping";

    /// <summary>
    /// The named client: no redirects, and only public addresses, since anyone can type the name it is sent to
    /// </summary>
    public static void AddHttpClient(IServiceCollection services) =>
        services.AddHttpClient(HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                ConnectCallback = ConnectPublicAsync,
            });

    /// <summary>Null when <paramref name="identity"/> answered as a Homebase identity; otherwise what to tell the owner</summary>
    public async Task<string?> ProblemAsync(string identity, CancellationToken cancellationToken = default)
    {
        var url = $"https://{identity}/api/v2/health/ping";
        try
        {
            using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(url, cancellationToken);
            var code = (int)response.StatusCode;
            if (code == 200)
            {
                return null;
            }

            logger.LogInformation("Ping of {identity} answered {status}", identity, code);
            return code is >= 500 and <= 599
                ? Unreachable(identity)
                : $"{identity} doesn't look like a Homebase identity. Check the spelling, like frodo.homebase.id.";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation("Ping of {identity} failed: {error}", identity, e.Message);
            return e.InnerException is AuthenticationException
                ? $"Couldn't make a secure connection to {identity}. A VPN, ad blocker or antivirus may be " +
                  "intercepting HTTPS; try turning it off, then try again."
                : Unreachable(identity);
        }
    }

    private static string Unreachable(string identity) => $"Couldn't reach {identity}. Check your connection and try again.";

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken);
        var address = addresses.FirstOrDefault(IsPublic)
                      ?? throw new HttpRequestException($"{context.DnsEndPoint.Host} has no public address");
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, context.DnsEndPoint.Port, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            return false;
        }
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal || address.IsIPv6Multicast);
        }

        var b = address.GetAddressBytes();
        return !(b[0] == 10 || b[0] == 0 || b[0] >= 224 ||
                 (b[0] == 172 && b[1] is >= 16 and <= 31) ||
                 (b[0] == 192 && b[1] == 168) ||
                 (b[0] == 169 && b[1] == 254) ||
                 (b[0] == 100 && b[1] is >= 64 and <= 127));
    }
}
