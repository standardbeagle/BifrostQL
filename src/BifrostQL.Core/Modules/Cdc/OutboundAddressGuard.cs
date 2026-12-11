using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace BifrostQL.Core.Modules.Cdc
{
    /// <summary>
    /// Refuses outbound connections to addresses an absolute URL must not reach: loopback,
    /// private (RFC 1918, unique-local), link-local (cloud metadata endpoints live there),
    /// carrier-grade NAT, multicast and unspecified addresses. It runs as the
    /// <see cref="SocketsHttpHandler.ConnectCallback"/>, after DNS resolution and for every
    /// resolved address, so a host name that resolves to an internal address (or is rebound to
    /// one) is refused just the same. A refused connection is a network failure to the sink.
    /// </summary>
    public static class OutboundAddressGuard
    {
        /// <summary>
        /// A connect callback that resolves the host, refuses it when any address it resolves to is
        /// not public (allowing loopback when <paramref name="allowLoopback"/>), and connects to the
        /// first allowed address.
        /// </summary>
        public static Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<System.IO.Stream>> ConnectCallback(bool allowLoopback)
            => async (context, ct) =>
            {
                var host = context.DnsEndPoint.Host;
                var addresses = IPAddress.TryParse(host, out var literal)
                    ? new[] { literal }
                    : await Dns.GetHostAddressesAsync(host, ct);
                if (addresses.Length == 0 || addresses.Any(a => !IsAllowed(a, allowLoopback)))
                    throw new HttpRequestException("The destination address is not allowed for an outbound request.");
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };

        /// <summary>True when <paramref name="address"/> is a public unicast address (or loopback, when allowed).</summary>
        public static bool IsAllowed(IPAddress address, bool allowLoopback)
        {
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address))
                return allowLoopback;
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None))
                return false;
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return !(b[0] == 10
                         || b[0] == 0
                         || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)   // carrier-grade NAT
                         || (b[0] == 169 && b[1] == 254)                // link-local, cloud metadata
                         || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                         || (b[0] == 192 && b[1] == 168)
                         || (b[0] == 192 && b[1] == 0 && b[2] == 0)     // IETF protocol assignments
                         || (b[0] == 198 && (b[1] == 18 || b[1] == 19)) // benchmarking
                         || b[0] >= 224);                               // multicast, reserved, broadcast
            }
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                var b = address.GetAddressBytes();
                return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast
                         || (b[0] & 0xFE) == 0xFC);                     // unique-local fc00::/7
            }
            return false;
        }
    }
}
