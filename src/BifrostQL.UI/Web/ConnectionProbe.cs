using System.Data.Common;
using System.Net.Sockets;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// What a connect must reach before it is bound: the connection, and the TCP endpoint it
    /// dials (null host for SQLite, or a SQL Server named instance that resolves its port itself).
    /// </summary>
    public sealed record ConnectionProbeTarget(ActiveConnection Connection, string? Host, int Port);

    /// <summary>
    /// Checks a database answers before <c>/api/vault/connect</c> binds it, so an unreachable
    /// server fails the connect in seconds with the real reason (connection refused, host not
    /// found, no answer) and the shell stays on the welcome screen. Without it the connect bound
    /// anything, the editor opened, and the schema load hit the driver's own timeout (SqlClient:
    /// 15 s of retries) and reported "Check your connection string", whose server-side detail on
    /// Linux was the socket text "Success".
    /// </summary>
    public static class ConnectionProbe
    {
        /// <summary>How long the probe waits for the server, TCP and driver open each.</summary>
        public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        /// <summary>The reason for a SQL Server whose certificate failed validation; the caller adds the remedy.</summary>
        public const string CertificateRefused = "the server's TLS certificate was not trusted.";

        /// <summary>The production probe: <see cref="ProbeAsync"/> with <see cref="DefaultTimeout"/>.</summary>
        public static Task<string?> Default(ConnectionProbeTarget target, CancellationToken ct)
            => ProbeAsync(target, DefaultTimeout, ct);

        /// <summary>
        /// Null when the server accepted a connection; otherwise a user-facing reason with no
        /// connection-string text in it. A TCP dial goes first because it names the failure
        /// plainly on every engine; the driver open after it catches login and database errors.
        /// </summary>
        public static async Task<string?> ProbeAsync(ConnectionProbeTarget target, TimeSpan timeout, CancellationToken ct)
        {
            if (target.Host is { Length: > 0 } host && target.Port > 0)
            {
                var unreachable = await DialAsync(host, target.Port, timeout, ct);
                if (unreachable is not null)
                    return unreachable;
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout + TimeSpan.FromSeconds(1));
            try
            {
                var connectionString = WithConnectTimeout(target.Connection, timeout);
                await using var connection = DbConnFactoryResolver.Create(connectionString, target.Connection.Provider).GetConnection();
                await connection.OpenAsync(cts.Token);
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return $"the database did not answer within {timeout.TotalSeconds:0} seconds.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // SqlClient's own words for this are a "pre-login handshake ... error: 35".
                if (IsCertificateRefused(target.Connection.Provider, ex))
                    return CertificateRefused;
                var message = SecretScrubber.Scrub(ex.Message);
                return string.IsNullOrWhiteSpace(message) ? "the database refused the connection." : message;
            }
        }

        /// <summary>Whether SQL Server was refused because its certificate failed validation.</summary>
        internal static bool IsCertificateRefused(BifrostDbProvider provider, Exception ex)
            => provider == BifrostDbProvider.SqlServer && VaultEndpoints.IsCertificateValidationFailure(ex);

        private static async Task<string?> DialAsync(string host, int port, TimeSpan timeout, CancellationToken ct)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var tcp = new TcpClient();
            try
            {
                await tcp.ConnectAsync(host, port, cts.Token);
                return null;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return $"nothing answered at {host}:{port} within {timeout.TotalSeconds:0} seconds.";
            }
            catch (SocketException ex)
            {
                return ex.SocketErrorCode switch
                {
                    SocketError.ConnectionRefused =>
                        $"the connection to {host}:{port} was refused. Check that the database server is running and listening on that port.",
                    SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain =>
                        $"the host '{host}' could not be found.",
                    SocketError.TimedOut =>
                        $"nothing answered at {host}:{port} within {timeout.TotalSeconds:0} seconds.",
                    SocketError.NetworkUnreachable or SocketError.HostUnreachable =>
                        $"{host}:{port} is unreachable from this machine.",
                    _ => $"could not open a connection to {host}:{port} ({ex.SocketErrorCode}).",
                };
            }
        }

        /// <summary>
        /// The connection string with the driver's connect timeout capped at
        /// <paramref name="timeout"/>, so an open that gets past TCP still fails in seconds.
        /// A smaller timeout the entry already sets is kept.
        /// </summary>
        internal static string WithConnectTimeout(ActiveConnection connection, TimeSpan timeout)
        {
            var key = connection.Provider switch
            {
                BifrostDbProvider.SqlServer => "Connect Timeout",
                BifrostDbProvider.PostgreSql => "Timeout",
                BifrostDbProvider.MySql => "Connection Timeout",
                _ => null,
            };
            if (key is null)
                return connection.ConnectionString;

            var builder = new DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
            var seconds = (int)Math.Ceiling(timeout.TotalSeconds);
            var existing = FindTimeout(builder, connection.Provider);
            if (existing is { } current && current > 0 && current <= seconds)
                return connection.ConnectionString;
            foreach (var alias in TimeoutAliases(connection.Provider))
                builder.Remove(alias);
            builder[key] = seconds;
            return builder.ConnectionString;
        }

        private static int? FindTimeout(DbConnectionStringBuilder builder, BifrostDbProvider provider)
        {
            foreach (var alias in TimeoutAliases(provider))
                if (builder.TryGetValue(alias, out var value) && int.TryParse(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture), out var parsed))
                    return parsed;
            return null;
        }

        private static string[] TimeoutAliases(BifrostDbProvider provider) => provider switch
        {
            BifrostDbProvider.SqlServer => ["Connect Timeout", "Connection Timeout", "Timeout"],
            BifrostDbProvider.PostgreSql => ["Timeout"],
            BifrostDbProvider.MySql => ["Connection Timeout", "Connect Timeout"],
            _ => [],
        };
    }
}
