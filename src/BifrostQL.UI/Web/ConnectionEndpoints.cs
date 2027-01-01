using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Utils;

namespace BifrostQL.UI.Web
{
    /// <summary>
    /// Connection-oriented endpoints: list databases on a server, the disabled
    /// legacy create tombstone, and the SQLite quickstart creation stream (which
    /// self-binds the freshly created database). SQLite file test/connect live in
    /// <see cref="SqliteEndpoints"/>.
    /// </summary>
    public static class ConnectionEndpoints
    {
        private static IResult LoopbackOnly() =>
            Results.Json(new { error = "Database servers can only be listed from this machine.", databases = Array.Empty<string>() },
                statusCode: StatusCodes.Status403Forbidden);

        private const string CertificateRefusedError = "Could not connect: " + ConnectionProbe.CertificateRefused
            + " If you trust this server and its certificate is self-signed or internally issued, tick \"Trust Server Certificate\". "
            + "That accepts any certificate the server presents, so only do it on a network path you trust.";

        public static void MapConnectionEndpoints(this WebApplication app, ConnectionState state)
            => app.MapConnectionEndpoints(state, (cs, provider) => DbConnFactoryResolver.Create(cs, provider));

        /// <summary>
        /// The same endpoints with the provider factory taken from <c>createFactory</c>. A test
        /// passes its fake here instead of replacing the provider in the process-wide
        /// <see cref="DbConnFactoryResolver"/>, which every other test in the process reads.
        /// </summary>
        internal static void MapConnectionEndpoints(
            this WebApplication app, ConnectionState state, Func<string, BifrostDbProvider, IDbConnFactory> createFactory)
        {
            // POST /api/databases - Lists available databases on the server.
            // Loopback callers only: it opens a connection to any server a caller names
            // (or shells out to psql), so under --expose a LAN peer could use the host as
            // a network prober and credential tester.
            app.MapPost("/api/databases", async (ListDatabasesRequest request, HttpContext http, CancellationToken ct) =>
            {
                if (!SqliteEndpoints.IsLoopback(http)) return LoopbackOnly();
                if (string.IsNullOrWhiteSpace(request.ConnectionString))
                    return Results.BadRequest(new { error = "Connection string is required", databases = Array.Empty<string>() });

                BifrostDbProvider? attempted = null;
                try
                {
                    var provider = request.Provider != null
                        ? DbConnFactoryResolver.ParseProviderName(request.Provider)
                        : DbConnFactoryResolver.DetectProvider(request.ConnectionString);

                    attempted = provider;

                    if (provider == BifrostDbProvider.Sqlite)
                        return Results.Ok(new { databases = Array.Empty<string>() });

                    // Peer/ident auth for PostgreSQL — shell out to psql since the .NET process
                    // may not be running as the correct OS user for peer authentication
                    if (request.PeerAuth && provider == BifrostDbProvider.PostgreSql)
                    {
                        var databases = await PsqlDatabaseLister.ListDatabasesAsync(request.ConnectionString, request.PsqlUser, ct);
                        return Results.Ok(new { databases });
                    }

                    var factory = createFactory(request.ConnectionString, provider);
                    var databases2 = await factory.ListDatabasesAsync(ct);
                    return Results.Ok(new { databases = databases2 });
                }
                catch (Exception ex)
                {
                    if (attempted is { } engine && ConnectionProbe.IsCertificateRefused(engine, ex))
                        return Results.BadRequest(new { error = CertificateRefusedError, databases = Array.Empty<string>() });
                    return Results.BadRequest(new { error = SecretScrubber.Scrub(ex.Message) ?? "", databases = Array.Empty<string>() });
                }
            });

            // GET /api/databases/peer-users - The OS users the peer-auth gate
            // permits, so the connection form defaults to the current user and
            // never offers a value the gate would refuse. Read-only, no state
            // change. Loopback callers only, like the lister it feeds: the OS user
            // names are not for the LAN.
            app.MapGet("/api/databases/peer-users", (HttpContext http) =>
            {
                if (!SqliteEndpoints.IsLoopback(http)) return LoopbackOnly();
                var permitted = PsqlDatabaseLister.GetPermittedPsqlUsers();
                return Results.Ok(new { current = Environment.UserName, permitted });
            });

            // Legacy SQL Server test-database creation accepted password-bearing
            // connection strings over HTTP. Keep the route as an explicit tombstone so
            // older clients receive a clear migration response without sending secrets
            // through the old streaming path.
            app.MapPost("/api/database/create", () =>
            {
                return Results.Json(new
                {
                    error = "The legacy SQL Server database creation endpoint is disabled because it accepted password-bearing connection strings over HTTP. Use /api/database/create-quickstart for SQLite quickstarts or create a saved vault entry and connect with /api/vault/connect."
                }, statusCode: StatusCodes.Status410Gone);
            });

            // POST /api/database/create-quickstart - Creates a SQLite quickstart database
            app.MapPost("/api/database/create-quickstart", (QuickstartRequest request, CancellationToken ct) =>
            {
                var validSchemas = QuickstartSchemas.SchemaNames;
                if (string.IsNullOrWhiteSpace(request.Schema) || !validSchemas.Contains(request.Schema))
                {
                    return Results.BadRequest(new { error = $"Invalid schema. Must be one of: {string.Join(", ", validSchemas)}" });
                }

                var validSizes = QuickstartSchemas.DataSizes;
                var dataSize = string.IsNullOrWhiteSpace(request.DataSize) ? "sample" : request.DataSize;
                if (!validSizes.Contains(dataSize))
                {
                    return Results.BadRequest(new { error = $"Invalid dataSize. Must be one of: {string.Join(", ", validSizes)}" });
                }

                // A size the schema has no seed for used to fall through to a DDL-only,
                // empty database reported as "Quickstart database created successfully".
                var offered = QuickstartSchemas.SeedSizesFor(request.Schema);
                if (!offered.Contains(dataSize))
                {
                    return Results.BadRequest(new { error = $"The {request.Schema} quickstart has no {dataSize} dataset. Choose: {string.Join(", ", offered)}." });
                }

                async IAsyncEnumerable<string> StreamProgress()
                {
                    var dbPath = QuickstartSchemas.NewFilePath(request.Schema, DateTime.UtcNow);
                    var fileName = Path.GetFileName(dbPath);
                    var sqliteConnectionString = $"Data Source={dbPath}";

                    yield return SseWriter.Event("Creating database", 10, $"Creating SQLite database: {fileName}");

                    var factory = createFactory(sqliteConnectionString, BifrostDbProvider.Sqlite);

                    yield return SseWriter.Event("Loading schema", 20, $"Reading {request.Schema} schema definition");

                    var ddlSql = await QuickstartSchemas.LoadSchemaSql(request.Schema);
                    if (ddlSql == null)
                    {
                        yield return SseWriter.Event("Error", 0, $"Schema '{request.Schema}' not found in embedded resources", error: true);
                        yield break;
                    }

                    yield return SseWriter.Event("Creating tables", 30, "Executing DDL script");

                    // Execute DDL - yields not allowed in try-catch, so run the script then report
                    Exception? ddlError = null;
                    try
                    {
                        await QuickstartSchemas.ExecuteScriptAsync(factory, ddlSql, ct);
                    }
                    catch (Exception ex)
                    {
                        ddlError = ex;
                    }

                    if (ddlError != null)
                    {
                        yield return SseWriter.Event("Error", 0, $"Failed to create schema: {ddlError.Message}", error: true);
                        yield break;
                    }

                    yield return SseWriter.Event("Schema created", 70, $"Created the {request.Schema} schema");

                    yield return SseWriter.Event("Loading seed data", 75, $"Loading {dataSize} dataset");

                    var seedSql = await QuickstartSchemas.LoadSeedSql(request.Schema, dataSize);

                    if (seedSql != null)
                    {
                        Exception? seedError = null;
                        try
                        {
                            await QuickstartSchemas.ExecuteScriptAsync(factory, seedSql, ct);
                        }
                        catch (Exception ex)
                        {
                            seedError = ex;
                        }

                        if (seedError != null)
                        {
                            yield return SseWriter.Event("Error", 0, $"Failed to insert seed data: {seedError.Message}", error: true);
                            yield break;
                        }

                        yield return SseWriter.Event("Data loaded", 95, $"Loaded the {dataSize} dataset");
                    }
                    else
                    {
                        // Unreachable after the SeedSizesFor check; never report an empty database as done.
                        yield return SseWriter.Event("Error", 0, $"No {dataSize} dataset for {request.Schema}", error: true);
                        yield break;
                    }

                    // Self-bind the freshly created SQLite database on the server
                    // side. Previously the client would POST the returned
                    // connection string back to /api/connection/set to activate
                    // the schema cache, but that endpoint has been deleted (task
                    // XGSUbdBiIzla) so passwords can't cross HTTP. SQLite
                    // connection strings carry no credentials — just a file path
                    // — so it's safe (and simpler) for the server to activate
                    // itself here before announcing completion. The client now
                    // treats the Complete! event as "ready to switch views" and
                    // doesn't need a follow-up bind request.
                    // Profiles come from this schema's bundled <schema>.bifrost.json.
                    await state.ActivateAsync(app.Services,
                        new ActiveConnection(sqliteConnectionString, BifrostDbProvider.Sqlite,
                            SavedObjectScopes.Quickstart(request.Schema)), request.Schema, ct);

                    yield return SseWriter.Event("Complete!", 100, "Quickstart database created successfully",
                        connectionString: sqliteConnectionString, provider: "sqlite");
                }

                return SseWriter.WriteStream(StreamProgress());
            });
        }
    }
}
