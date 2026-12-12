using System.Reflection;
using System.Runtime.InteropServices;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Read-only info endpoints: available providers, selectable API profiles,
    /// health, and diagnostics. None of these mutate <see cref="ConnectionState"/>.
    /// </summary>
    public static class MetadataEndpoints
    {
        public static void MapMetadataEndpoints(this WebApplication app, ConnectionState state, DesktopChat? chat = null)
        {
            // GET /api/providers - Returns available database providers
            app.MapGet("/api/providers", () =>
            {
                var registered = DbConnFactoryResolver.GetRegisteredProviders();
                // SQL Server is always available via the built-in fallback
                var providers = new HashSet<BifrostDbProvider>(registered) { BifrostDbProvider.SqlServer };
                var result = providers.OrderBy(p => p).Select(p => new
                {
                    id = p.ToString().ToLowerInvariant(),
                    name = p switch
                    {
                        BifrostDbProvider.SqlServer => "SQL Server",
                        BifrostDbProvider.PostgreSql => "PostgreSQL",
                        BifrostDbProvider.MySql => "MySQL",
                        BifrostDbProvider.Sqlite => "SQLite",
                        _ => p.ToString()
                    }
                });
                return Results.Ok(result);
            });

            // GET /api/profiles - Lists the selectable API shapes for the current
            // connection: a synthesized raw default first, then each registry profile.
            // Gated behind BifrostQL:ExposeProfiles so non-desktop hosts stay closed.
            app.MapGet("/api/profiles", (HttpContext http) =>
            {
                var config = http.RequestServices.GetRequiredService<IConfiguration>();
                if (!config.GetValue("BifrostQL:ExposeProfiles", false))
                    return Results.NotFound();

                var registry = http.RequestServices.GetService<BifrostProfileRegistry>();
                var result = new List<object>
                {
                    new { id = ProfileActivation.RawDefaultId, label = ProfileActivation.RawDefaultLabel, serverProfile = (string?)null },
                };
                if (registry != null)
                {
                    foreach (var profile in registry.All)
                    {
                        result.Add(new
                        {
                            id = profile.Name,
                            label = ProfileActivation.PickerLabel(profile.Name, profile.Label),
                            serverProfile = profile.Name,
                        });
                    }
                }
                return Results.Ok(result);
            });

            // Health check endpoint
            app.MapGet("/api/health", async (HttpContext http) =>
            {
                var active = state.Active;
                // The chat assistant for the profile the SPA names (?profile=, as on /_chat):
                // ready, no-key or no-tables, and for no-tables each prerequisite still
                // unresolved (chatProblems). Never the key itself.
                // A host that mounts no chat (null) reports no-key.
                var chatReadiness = chat is null
                    ? new ChatReadiness(DesktopChat.StatusNoKey, Array.Empty<string>())
                    : await chat.ReadinessAsync(http.RequestServices, DesktopChat.SelectedProfileName(http));
                var startup = state.IsStartupConnection(active);
                return Results.Ok(new
                {
                    status = "ok",
                    connected = active is not null,
                    provider = active?.Provider.ToString().ToLowerInvariant(),
                    // The command-line connection: the SPA opens a fresh window on it
                    // instead of the welcome screen.
                    startupConnection = startup,
                    // The active connection's database, however it was made (a vault
                    // server, a SQLite file, the command line). Only the name crosses,
                    // never the string (it can carry a password).
                    database = active is null ? null : DatabaseNameOf(active),
                    chat = chatReadiness.Status,
                    chatProblems = chatReadiness.Problems,
                    version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3)
                });
            });

            // GET /api/diagnostics — versions + runtime info for the About page. The
            // host (this desktop shell) and server (BifrostQL GraphQL engine) are
            // versioned independently, so reporting both makes a drift obvious.
            app.MapGet("/api/diagnostics", () =>
            {
                var active = state.Active;
                return Results.Ok(new
                {
                    hostVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
                    serverVersion = typeof(BifrostSetupOptions).Assembly.GetName().Version?.ToString(3),
                    runtime = RuntimeInformation.FrameworkDescription,
                    os = RuntimeInformation.OSDescription,
                    connected = active is not null,
                    provider = active?.Provider.ToString().ToLowerInvariant()
                });
            });
        }

        /// <summary>
        /// The database a connection string names, for display: <c>Database</c> or
        /// <c>Initial Catalog</c>, or a SQLite file's name. Null when none parses.
        /// </summary>
        internal static string? DatabaseNameOf(ActiveConnection connection)
        {
            try
            {
                var builder = new System.Data.Common.DbConnectionStringBuilder { ConnectionString = connection.ConnectionString };
                foreach (var key in new[] { "Database", "Initial Catalog" })
                {
                    if (builder.TryGetValue(key, out var value) && value?.ToString() is { Length: > 0 } name)
                        return name;
                }
                if (connection.Provider == BifrostDbProvider.Sqlite
                    && builder.TryGetValue("Data Source", out var source) && source?.ToString() is { Length: > 0 } file)
                    return Path.GetFileName(file);
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }
    }
}
