using System.Net;
using System.Security.Claims;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// The identity the desktop's chat assistant runs under. bifrostui has no authentication: the
    /// only caller of its loopback host is the window it opened, run by the person who also holds
    /// the raw SQL console. The chat mount still refuses anonymous callers, so the desktop stamps
    /// this one fixed principal (<c>sub = "desktop"</c>) on chat requests, and only on a request
    /// that is loopback on both counts: the peer address and the Host header. Anything else is
    /// left unstamped, and the chat mount answers it 401 (fail closed).
    /// <para>The principal carries no roles, tenant or permissions. A profile with a
    /// <c>requireRole</c> therefore refuses the desktop chat (403), as it refuses the desktop's
    /// own anonymous GraphQL requests.</para>
    /// </summary>
    internal static class DesktopPrincipal
    {
        /// <summary>The <c>sub</c> claim every desktop chat request carries.</summary>
        public const string Subject = "desktop";

        /// <summary>The authentication type of the stamped identity (non-null, so it counts as authenticated).</summary>
        public const string AuthenticationType = "BifrostDesktop";

        /// <summary>
        /// Stamps the desktop principal on <paramref name="context"/> when the request is loopback
        /// (<see cref="IsLoopback"/>), and returns whether it did. A refused request keeps the
        /// principal it arrived with, which on this host is always anonymous.
        /// </summary>
        public static bool TryStamp(HttpContext context)
        {
            if (!IsLoopback(context))
                return false;
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", Subject)], AuthenticationType));
            return true;
        }

        /// <summary>
        /// True only when the peer address is a loopback address AND the Host header names a
        /// loopback host (<see cref="BifrostUiWebHost.LoopbackHostNames"/>, any port). The host
        /// filter refuses other Host headers first on the loopback bind; this check does not
        /// rely on it. A request with no peer address (an in-memory test server) is not loopback.
        /// </summary>
        public static bool IsLoopback(HttpContext context)
        {
            var remote = context.Connection.RemoteIpAddress;
            if (remote is null)
                return false;
            if (remote.IsIPv4MappedToIPv6)
                remote = remote.MapToIPv4();
            if (!IPAddress.IsLoopback(remote))
                return false;

            var host = context.Request.Host.Host;
            foreach (var name in BifrostUiWebHost.LoopbackHostNames)
            {
                if (string.Equals(host, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
