using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using TelegramChatGptBridge.Configuration;

namespace TelegramChatGptBridge.Security;

public interface ICallbackClient
{
    Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken);
}

public sealed class SafeCallbackClient : ICallbackClient, IDisposable
{
    private readonly HttpClient client;
    private readonly HashSet<string> allowedHosts;

    public SafeCallbackClient(IOptions<BridgeOptions> options, ILogger<SafeCallbackClient> logger)
    {
        allowedHosts = new(options.Value.CallbackAllowedHosts, StringComparer.OrdinalIgnoreCase);
        this.logger = logger;
        client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            // Force DNS validation for every delivery rather than reusing a pooled connection.
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = ConnectAsync
        }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4096 };
    }

    private readonly ILogger<SafeCallbackClient> logger;

    public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri ?? throw new ArgumentException("Missing callback URL.");
        ValidateUrl(url);
        if (allowedHosts.Count == 0 || !allowedHosts.Contains(url.IdnHost))
        {
            logger.LogWarning("Callback hostname {CallbackHost} is not trusted. Review it and configure Bridge:CallbackAllowedHosts before subscribing again.", url.IdnHost);
            throw new ArgumentException("Callback hostname is not in Bridge:CallbackAllowedHosts. Add the exact trusted hostname before subscribing.");
        }
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    public static void ValidateUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme != "https" || url.Port != 443 || url.UserInfo.Length > 0
            || url.Fragment.Length > 0 || Uri.CheckHostName(url.Host) != UriHostNameType.Dns)
            throw new ArgumentException("Callback must be an HTTPS DNS hostname on port 443 without credentials or fragments.");
    }

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        string[] excluded = address.AddressFamily == AddressFamily.InterNetwork
            ? ["0.0.0.0/8", "10.0.0.0/8", "100.64.0.0/10", "127.0.0.0/8", "169.254.0.0/16",
               "172.16.0.0/12", "192.0.0.0/24", "192.0.2.0/24", "192.88.99.0/24", "192.168.0.0/16",
               "198.18.0.0/15", "198.51.100.0/24", "203.0.113.0/24", "224.0.0.0/3"]
            : ["2001::/23", "2001:db8::/32", "2002::/16", "3fff::/20"];
        if (address.AddressFamily == AddressFamily.InterNetworkV6 && !IPNetwork.Parse("2000::/3").Contains(address)) return false;
        return excluded.All(cidr => !IPNetwork.Parse(cidr).Contains(address));
    }

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        if (addresses.Length == 0 || addresses.Any(address => !IsPublic(address)))
            throw new HttpRequestException("Callback resolved to a non-public destination.");
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Could not connect to the validated callback destination.");
    }

    public void Dispose() => client.Dispose();
}
