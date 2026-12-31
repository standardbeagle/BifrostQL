using System.Text;
using BifrostQL.Core.Model;
using BifrostQL.Core.Utils;
using BifrostQL.UI.Vault;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Vault endpoints: list saved servers (metadata only, never passwords) and
    /// connect using a saved server by name. Connecting keeps credentials
    /// server-side, starts an SSH tunnel when configured, optionally auto-discovers
    /// WordPress credentials, then activates the connection via
    /// <see cref="ConnectionState"/> + <see cref="ProfileActivation"/>.
    /// </summary>
    public static class VaultEndpoints
    {
        /// <summary>
        /// Maps <c>GET /api/vault/servers</c> and <c>POST /api/vault/connect</c> onto <paramref name="app"/>.
        /// </summary>
        /// <param name="app">The desktop UI's web application.</param>
        /// <param name="state">The active connection a successful connect binds.</param>
        /// <param name="sshTunnel">Opens the SSH tunnel for a saved server that has one.</param>
        /// <param name="probe">Checks the database answers before it is bound
        /// (<see cref="ConnectionProbe.Default"/> when null). Returns null when it does, else the
        /// user-facing reason the connect fails with.</param>
        public static void MapVaultEndpoints(this WebApplication app, ConnectionState state, ISshTunnel sshTunnel,
            Func<ConnectionProbeTarget, CancellationToken, Task<string?>>? probe = null)
        {
            probe ??= ConnectionProbe.Default;
            // GET /api/vault/servers — List saved servers (metadata only, no passwords)
            app.MapGet("/api/vault/servers", async () =>
            {
                try
                {
                    var servers = await VaultServerProvider.LoadServers(state.VaultPath);
                    var result = servers.Select(s => new
                    {
                        name = s.Server.Name,
                        provider = s.Server.Provider,
                        host = s.Server.Host,
                        port = s.Server.Port,
                        database = s.Server.Database,
                        tags = s.Server.Tags,
                        hasSsh = s.Server.Ssh is not null,
                        hasPassword = !string.IsNullOrEmpty(s.Server.Password),
                        source = s.Source,
                    });
                    return Results.Ok(result);
                }
                catch (Exception ex)
                {
                    // Do not mask a corrupt/tampered vault as an empty list — the UI
                    // must be able to tell "no servers configured" from "vault broken".
                    return Results.Problem(
                        title: "Vault could not be read",
                        detail: ex.Message,
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            });

            // POST /api/vault/connect — Connect using a vault server by name (credentials stay server-side)
            app.MapPost("/api/vault/connect", async (VaultConnectRequest request, CancellationToken ct) =>
            {
                // Kept outside the try so the failure path can tell a certificate-validation
                // rejection (actionable: this entry can opt into trusting the certificate)
                // apart from every other connect failure.
                VaultServer? attempted = null;
                // A tunnel this request started is stopped on every failure path: a
                // failed connect leaves nothing bound that could use it.
                var tunnelStarted = false;
                try
                {
                    var servers = await VaultServerProvider.LoadServers(state.VaultPath);
                    var match = servers.FirstOrDefault(s => s.Server.Name.Equals(request.Name, StringComparison.OrdinalIgnoreCase));
                    if (match.Server is null)
                        return Results.NotFound(new { success = false, error = $"Server '{request.Name}' not found" });

                    var server = match.Server;
                    attempted = server;
                    var connStr = VaultServerProvider.BuildConnectionString(server);
                    // The TCP endpoint the probe dials. A SQL Server named instance (host\instance)
                    // finds its port through the Browser service, so only the driver open checks it.
                    string? dialHost = server.Provider.Equals("sqlite", StringComparison.OrdinalIgnoreCase)
                        || server.Host.Contains('\\') ? null : server.Host;
                    var dialPort = server.Port;

                    // Connecting without validating the server certificate is a posture the
                    // operator opted into per entry; say so every time it is exercised, naming
                    // the server, so it cannot sit unnoticed in a vault file.
                    if (VaultServerProvider.SkipsCertificateValidation(server))
                    {
                        app.Services.GetRequiredService<ILogger<Program>>().LogWarning(
                            "Vault entry '{ServerName}' connects to {Host} WITHOUT validating its TLS "
                            + "certificate (TrustServerCertificate). The connection is encrypted but the "
                            + "server's identity is unverified and interceptable on the network path.",
                            server.Name, server.Host);
                    }

                    // The database the entry ends up on (WordPress discovery can name it).
                    var scopeDatabase = server.Database;
                    // If SSH config present, start tunnel and rewrite connection string
                    if (server.Ssh is not null)
                    {
                        var remoteHost = server.Host;
                        var remotePort = server.Port;
                        var sshConfig = new SshTunnelConfig(
                            server.Ssh.Host, server.Ssh.Port, server.Ssh.Username,
                            server.Ssh.IdentityFile, remoteHost, remotePort);
                        var localPort = await sshTunnel.StartAsync(sshConfig, ct);
                        tunnelStarted = true;

                        // WordPress credential auto-discovery runs when the vault entry is
                        // tagged "wordpress" AND has no explicit username. We `wp config get`
                        // over the SSH tunnel to populate DB_USER/DB_PASSWORD/DB_NAME. Other
                        // SSH-tunneled entries (no wordpress tag, or with explicit credentials)
                        // pass straight through and let the DB driver surface auth failures.
                        string? dbUser = null, dbPassword = null, dbName = null;
                        var wantsWpDiscovery =
                            server.Tags.Any(t => string.Equals(t, "wordpress", StringComparison.OrdinalIgnoreCase))
                            && string.IsNullOrWhiteSpace(server.Username);
                        if (wantsWpDiscovery)
                        {
                            WpCredentials? discovered = null;
                            Exception? lastError = null;

                            foreach (var wpRoot in WordPressDiscovery.DefaultRoots)
                            {
                                try
                                {
                                    var wpConfig = new WpDiscoverConfig("wp", wpRoot);
                                    var creds = await sshTunnel.DiscoverWordPressAsync(sshConfig, wpConfig, ct);
                                    if (!string.IsNullOrWhiteSpace(creds.DbUser))
                                    {
                                        discovered = creds;
                                        break;
                                    }
                                }
                                catch (Exception ex)
                                {
                                    lastError = ex;
                                }
                            }

                            if (discovered is null)
                            {
                                await sshTunnel.StopAsync();
                                var rootList = string.Join(", ", WordPressDiscovery.DefaultRoots);
                                // wp-cli stderr and parse errors can carry wp-config values.
                                var detail = SecretScrubber.Scrub(lastError?.Message) ?? "no installations found";
                                return Results.BadRequest(new
                                {
                                    success = false,
                                    error = $"WordPress auto-discovery failed (searched {rootList}): {detail}. " +
                                            "Set explicit Username/Password on the vault entry, or drop the " +
                                            "'wordpress' tag to skip auto-discovery."
                                });
                            }

                            dbUser = discovered.DbUser;
                            dbPassword = discovered.DbPassword;
                            dbName = discovered.DbName;
                        }

                        // Rewrite to tunnel through localhost with discovered credentials
                        var tunneled = server with
                        {
                            Host = "127.0.0.1",
                            Port = localPort,
                            Username = dbUser ?? server.Username,
                            Password = dbPassword ?? server.Password,
                            Database = dbName ?? server.Database
                        };
                        scopeDatabase = tunneled.Database;
                        connStr = VaultServerProvider.BuildConnectionString(tunneled);
                        dialHost = tunneled.Host;
                        dialPort = tunneled.Port;
                    }

                    var provider = DbConnFactoryResolver.ParseProviderName(server.Provider);
                    // Saved objects follow the entry's declared endpoint, not the tunnel's local port.
                    var candidate = new ActiveConnection(connStr, provider, SavedObjectScopes.Vault(
                        server.Provider, server.Host, server.Port, scopeDatabase, server.Ssh?.Host, server.Ssh?.Port));
                    // Reach the database BEFORE binding it: an unreachable server fails here in
                    // seconds with the real reason, and the connection that was bound stays bound.
                    var unreachable = await probe(new ConnectionProbeTarget(candidate, dialHost, dialPort), ct);
                    if (unreachable is not null)
                    {
                        if (tunnelStarted)
                            await sshTunnel.StopAsync();
                        app.Services.GetRequiredService<ILogger<Program>>().LogWarning(
                            "Vault connect to '{ServerName}' refused before binding: {Reason}",
                            server.Name, BifrostQL.Server.Logging.LogText.Escape(unreachable));
                        if (unreachable == ConnectionProbe.CertificateNotTrusted)
                            unreachable += " " + CertificateRemedy(server);
                        return Results.BadRequest(new
                        {
                            success = false,
                            error = $"Could not connect to '{server.Name}': {unreachable}",
                            retryable = true,
                        });
                    }
                    // Arbitrary vault DB — no bundled profile config, so only the synthesized
                    // raw default is offered. Clear any profiles left over from a prior connect.
                    await state.ActivateAsync(app.Services, candidate, profileSchema: null, ct);
                    // A tunnel left by an earlier SSH entry served the connection just
                    // replaced; nothing uses it once a non-SSH entry is bound.
                    if (server.Ssh is null)
                        await sshTunnel.StopAsync();

                    return Results.Ok(new
                    {
                        success = true,
                        provider = server.Provider,
                        server = server.Host,
                        database = server.Database ?? "",
                        name = server.Name,
                    });
                }
                catch (Exception ex)
                {
                    // SECURITY: this is a desktop UI — stack traces and inner-exception
                    // dumps have no business crossing the HTTP boundary to the renderer,
                    // and shipping them there rests the entire secret-safety guarantee on
                    // SecretScrubber's regex coverage (DB drivers embed the full connection
                    // string, Password= and all, inside exception messages / Data dicts /
                    // stack frames). So the HTTP response carries ONLY a scrubbed,
                    // user-actionable message and a correlation id; the full detail
                    // (still scrubbed, belt-and-suspenders) is logged server-side and
                    // referenced by that id.
                    var logger = app.Services.GetRequiredService<ILogger<Program>>();
                    if (tunnelStarted)
                        await sshTunnel.StopAsync();

                    var correlationId = Guid.NewGuid().ToString("N")[..8];
                    var scrubbedMessage = SecretScrubber.Scrub(ex.Message) ?? "";

                    // A certificate rejection is the one connect failure with a specific
                    // remedy, and it is the failure a previously-working entry hits now that
                    // validation is enforced. Name the setting so the user is not left
                    // guessing at an SSL Provider error code.
                    if (attempted is not null
                        && !VaultServerProvider.SkipsCertificateValidation(attempted)
                        && IsCertificateValidationFailure(ex))
                    {
                        scrubbedMessage +=
                            $" — the server's TLS certificate could not be validated. {CertificateRemedy(attempted)}";
                    }

                    var scrubbedDetailsBuilder = new StringBuilder();
                    scrubbedDetailsBuilder.Append(scrubbedMessage);
                    scrubbedDetailsBuilder.Append("\n\nStack trace:\n");
                    scrubbedDetailsBuilder.Append(SecretScrubber.Scrub(ex.StackTrace) ?? "");
                    if (ex.InnerException != null)
                    {
                        scrubbedDetailsBuilder.Append("\n\nInner exception: ");
                        scrubbedDetailsBuilder.Append(SecretScrubber.Scrub(ex.InnerException.Message) ?? "");
                        scrubbedDetailsBuilder.Append('\n');
                        scrubbedDetailsBuilder.Append(SecretScrubber.Scrub(ex.InnerException.StackTrace) ?? "");
                    }

                    // Do NOT pass `ex` directly to the logger — the default logging
                    // formatters call ex.ToString() which would bypass the scrubber.
                    // Instead log the exception type + scrubbed detail as positional args.
                    logger.LogError(
                        "Vault connect failed for '{ServerName}' [{CorrelationId}] ({ExceptionType}): {ScrubbedDetails}",
                        // The name is the caller's text: it is logged before any vault entry
                        // matched it (a vault that fails to load), so it is escaped.
                        BifrostQL.Server.Logging.LogText.Escape(request.Name),
                        correlationId,
                        ex.GetType().FullName,
                        scrubbedDetailsBuilder.ToString());

                    return Results.BadRequest(new
                    {
                        success = false,
                        error = scrubbedMessage,
                        correlationId
                    });
                }
            });
        }

        private static string CertificateRemedy(VaultServer server) =>
            $"If you trust '{server.Host}' and its certificate is self-signed or internally issued, "
            + "enable \"Trust Server Certificate\" on this connection "
            + $"(CLI: bifrostui vault add {server.Name} ... --trust-server-certificate). "
            + "That accepts any certificate the server presents, so only do it on a network path you trust.";

        /// <summary>
        /// Whether a connect failure was the TLS certificate being rejected. Drivers surface
        /// this as a nested SSL/authentication exception with the detail several levels down,
        /// so the whole chain is inspected. Matching on message text is inexact by nature —
        /// this only decides whether to append a hint, never whether the connect succeeded.
        /// </summary>
        public static bool IsCertificateValidationFailure(Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
            {
                var message = current.Message;
                if (message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("cert chain", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
