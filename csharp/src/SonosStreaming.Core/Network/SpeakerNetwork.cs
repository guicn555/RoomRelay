using System.Net;
using System.Net.Sockets;

namespace SonosStreaming.Core.Network;

// Share one routing choice across discovery, SOAP and the advertised stream.
// Validate lazily so a stale user setting cannot prevent the app from opening.
public sealed class SpeakerNetwork(string? localBindAddress = null)
{
    public IPAddress? BindAddress
    {
        get
        {
            if (string.IsNullOrWhiteSpace(localBindAddress)) return null;
            if (!IPAddress.TryParse(localBindAddress, out var ip) ||
                ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.IsIPv4MappedToIPv6)
                throw new InvalidOperationException("Set LocalBindAddress in settings.json to this PC's LAN IP or remove it, then restart RoomRelay.");
            return ip;
        }
    }

    public IPAddress StreamAddress(IPAddress target)
    {
        var local = BindAddress;
        if (local == null) return LocalIpResolver.PickLocalIpFor(target);
        if (local.AddressFamily != target.AddressFamily)
            throw new InvalidOperationException("LocalBindAddress and the speaker must both use IPv4 or both use IPv6.");
        return local;
    }

    public HttpClient CreateClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
        if (!string.IsNullOrWhiteSpace(localBindAddress))
            handler.ConnectCallback = ConnectAsync;
        return new HttpClient(handler) { Timeout = timeout };
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var remote = context.DnsEndPoint;
        var target = IPAddress.Parse(remote.Host);
        var local = StreamAddress(target);
        var socket = new Socket(local.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            socket.Bind(new IPEndPoint(local, 0));
            await socket.ConnectAsync(new IPEndPoint(target, remote.Port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
