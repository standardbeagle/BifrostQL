using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using BifrostQL.Sqlite;
using BifrostQL.Ngsql;
using BifrostQL.MySql;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// A real, transformer-pipeline gRPC fixture: a seeded in-memory SQLite database behind the full
    /// BifrostQL endpoint stack plus the opt-in gRPC front door, hosted in-process on a
    /// <see cref="TestServer"/> and driven by a real <see cref="GrpcChannel"/> over the test HTTP/2
    /// handler. RPCs travel the ACTUAL dynamic dispatch + reflection path into the real read pipeline,
    /// so tenant isolation, visibility filtering, and the generated SQL are exercised end to end —
    /// nothing is mocked. Mirrors <c>RespRealDbHarness</c>.
    ///
    /// <para>Identity arrives as gRPC metadata (<c>x-bifrost-test-identity</c> = <c>user|tenant|roles|profile</c>)
    /// projected by <see cref="HeaderTestAuthContextFactory"/>, standing in for slice-4 bearer identity.
    /// A call with NO such metadata resolves to an EMPTY user context — the real fail-closed path.</para>
    /// </summary>
    internal sealed class GrpcRealDbHarness : IAsyncDisposable
    {
        public const string EndpointPath = "/graphql";
        public const string IdentityHeader = "x-bifrost-test-identity";

        private readonly string _connString;
        private readonly string[] _metadataRules;
        private readonly string[] _seedSql;
        private readonly GrpcWireOptions _grpcOptions;
        private readonly IReadOnlyList<IMetadataSource> _metadataSources;
        private readonly IReadOnlyList<BifrostProfile> _profiles;
        private readonly Action<IServiceCollection>? _configureServices;
        private readonly SqlCaptureObserver _sqlCapture = new();
        private SqliteConnection _keepAlive = null!;
        // Set by StartOnEngineAsync: a scratch typed-engine database instead of in-memory SQLite.
        private TestEngine? _engine;
        private string _purpose = string.Empty;
        private TestDatabase? _database;
        private IHost _host = null!;
        private GrpcChannel _channel = null!;

        public GrpcContract Contract { get; private set; } = null!;

        private GrpcRealDbHarness(
            string connName, string[] metadataRules, string[] seedSql, GrpcWireOptions grpcOptions,
            IReadOnlyList<IMetadataSource>? metadataSources, Action<IServiceCollection>? configureServices = null,
            IReadOnlyList<BifrostProfile>? profiles = null)
        {
            _profiles = profiles ?? Array.Empty<BifrostProfile>();
            _configureServices = configureServices;
            _metadataSources = metadataSources ?? Array.Empty<IMetadataSource>();
            _connString = $"Data Source=grpc_{connName};Mode=Memory;Cache=Shared";
            _metadataRules = metadataRules;
            _seedSql = seedSql;
            _grpcOptions = grpcOptions;
        }

        public static async Task<GrpcRealDbHarness> StartAsync(
            string connName, string[] metadataRules, string[] seedSql, GrpcWireOptions? grpcOptions = null,
            IReadOnlyList<IMetadataSource>? metadataSources = null,
            Action<IServiceCollection>? configureServices = null)
        {
            var options = grpcOptions ?? new GrpcWireOptions();
            options.Endpoint = EndpointPath;
            var harness = new GrpcRealDbHarness(connName, metadataRules, seedSql, options, metadataSources, configureServices);
            await harness.InitializeAsync();
            return harness;
        }

        /// <summary>
        /// The same fixture on a typed engine: a scratch SQL Server, PostgreSQL or MySQL database from
        /// <see cref="TestDatabases.CreateAsync"/>, for wire types only the engine's own driver values
        /// show (PostgreSQL <c>integer</c>, <c>boolean</c>, <c>timestamptz</c>, <c>bytea</c>).
        /// </summary>
        public static async Task<GrpcRealDbHarness> StartOnEngineAsync(
            TestEngine engine, string purpose, string[] metadataRules, string[] seedSql, GrpcWireOptions? grpcOptions = null,
            IReadOnlyList<IMetadataSource>? metadataSources = null, IReadOnlyList<BifrostProfile>? profiles = null)
        {
            var options = grpcOptions ?? new GrpcWireOptions();
            options.Endpoint = EndpointPath;
            var harness = new GrpcRealDbHarness(purpose, metadataRules, seedSql, options, metadataSources, profiles: profiles)
            {
                _engine = engine,
                _purpose = purpose,
            };
            await harness.InitializeAsync();
            return harness;
        }

        private async Task InitializeAsync()
        {
            var provider = "sqlite";
            var connString = _connString;
            if (_engine is { } engine)
            {
                _database = await TestDatabases.CreateAsync(engine, _purpose);
                foreach (var sql in _seedSql)
                    await _database.ExecuteAsync(sql);
                connString = _database.ConnectionString;
                DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
                DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
                DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
                provider = engine switch
                {
                    TestEngine.Postgres => "postgres",
                    TestEngine.MySql => "mysql",
                    _ => "sqlserver",
                };
            }
            else
            {
                _keepAlive = new SqliteConnection(_connString);
                await _keepAlive.OpenAsync();
                foreach (var sql in _seedSql)
                    await Exec(sql);
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddBifrostEndpoints(o =>
            {
                o.AddEndpoint(e =>
                {
                    e.ConnectionString = connString;
                    e.Provider = provider;
                    e.Path = EndpointPath;
                    e.Metadata = _metadataRules;
                    e.MetadataSources = _metadataSources;
                    e.DisableAuth = true;
                });
                foreach (var profile in _profiles)
                    o.AddProfile(profile);
                o.AddQueryObservers(new IQueryObserver[] { _sqlCapture });
            });
            // Optional test-specific services (e.g. a decorated executor), after the endpoint registration.
            _configureServices?.Invoke(builder.Services);
            // Test identity projection (stands in for slice-4 bearer). Registered before
            // AddBifrostGrpc so it wins the TryAdd of the default factory.
            builder.Services.AddSingleton<IBifrostAuthContextFactory, HeaderTestAuthContextFactory>();
            // TestServer has no listener port; stamp the gRPC one (see the shim).
            builder.Services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, GrpcTestServerListenerShim>();
            builder.Services.AddBifrostGrpc(o =>
            {
                o.Endpoint = _grpcOptions.Endpoint;
                o.Port = _grpcOptions.Port;
                o.MaxStreamRows = _grpcOptions.MaxStreamRows;
                o.ListPageSize = _grpcOptions.ListPageSize;
                o.RequireTls = _grpcOptions.RequireTls;
                o.TlsCertificatePath = _grpcOptions.TlsCertificatePath;
                o.EnableWrites = _grpcOptions.EnableWrites;
            });
            var app = builder.Build();
            app.UseRouting();
            await app.MapBifrostGrpcAsync();
            await app.StartAsync();
            _host = app;

            var handler = _host.GetTestServer().CreateHandler();
            _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });

            // Build the client-side contract exactly as the server provider does (full projection,
            // empty manifest) so encode/decode uses the identical field numbers.
            var executor = _host.Services.GetRequiredService<IQueryIntentExecutor>();
            var model = await executor.GetModelAsync(EndpointPath);
            var visible = GrpcSchemaVisibility.ProjectAll(model);
            var manifest = GrpcFieldNumberManifest.Empty().Reconcile(visible);
            // Match the server's write posture so the client contract carries the mutation messages
            // (and their pinned field numbers) exactly when the server exposes them.
            Contract = GrpcSchemaGenerator.BuildContract(visible, manifest, _grpcOptions.EnableWrites);
        }

        public CallInvoker Invoker => _channel.CreateCallInvoker();
        public IServiceProvider Services => _host.Services;
        public GrpcChannel Channel => _channel;

        public static Metadata Identity(string? user, string? tenant = null, string? roles = null, string? profile = null)
        {
            var metadata = new Metadata();
            if (user is not null)
                metadata.Add(IdentityHeader, $"{user}|{tenant ?? string.Empty}|{roles ?? string.Empty}|{profile ?? string.Empty}");
            return metadata;
        }

        public string CapturedSql(string table) => string.Join("\n---\n", _sqlCapture.SqlFor(table));

        /// <summary>Reads one scalar straight from the fixture database, bypassing the adapter.</summary>
        public async Task<T> ScalarAsync<T>(string sql)
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            return (T)Convert.ChangeType((await cmd.ExecuteScalarAsync())!, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Runs SQL on the SQLite fixture database directly, as a migration would.</summary>
        public async Task Exec(string sql)
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            _channel?.Dispose();
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            if (_keepAlive is not null)
                await _keepAlive.DisposeAsync();
            if (_database is not null)
                await _database.DisposeAsync();
        }

        private sealed class SqlCaptureObserver : IQueryObserver
        {
            private readonly object _gate = new();
            private readonly List<(string Table, string Sql)> _captured = new();

            public QueryPhase[] Phases { get; } = { QueryPhase.AfterExecute };

            public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
            {
                lock (_gate)
                    _captured.Add((context.Table.DbName, context.Sql ?? string.Empty));
                return ValueTask.CompletedTask;
            }

            public IReadOnlyList<string> SqlFor(string table)
            {
                lock (_gate)
                    return _captured
                        .Where(c => string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase))
                        .Select(c => c.Sql)
                        .ToArray();
            }
        }
    }

    /// <summary>
    /// A test <see cref="IBifrostAuthContextFactory"/> that projects a <c>user|tenant|roles|profile</c>
    /// gRPC metadata header into the same user-context keys the pipeline reads (<c>user_id</c>,
    /// <c>tenant_id</c>, <c>roles</c>, and the registered profile of that name). No header → an EMPTY context, exercising the real fail-closed
    /// path exactly as the production factory does for an unauthenticated principal.
    /// </summary>
    internal sealed class HeaderTestAuthContextFactory : IBifrostAuthContextFactory
    {
        /// <summary>Identity value that simulates a bearer from an OIDC issuer with no registered claim
        /// mapper — the production factory throws <c>UnmappedOidcIssuerException</c> here.</summary>
        public const string UnmappedIssuerSentinel = "__unmapped_issuer__";

        private readonly BifrostProfileRegistry? _profiles;

        public HeaderTestAuthContextFactory(BifrostProfileRegistry? profiles = null) => _profiles = profiles;

        public IDictionary<string, object?> CreateUserContext(HttpContext context)
        {
            var raw = context.Request.Headers[GrpcRealDbHarness.IdentityHeader].ToString();
            if (string.IsNullOrEmpty(raw))
                return new Dictionary<string, object?>(); // fail-closed: no/malformed identity → empty

            if (raw == UnmappedIssuerSentinel)
                // Mirror the shared factory: an unmapped OIDC issuer fails closed by THROWING, never
                // degrading to an anonymous identity.
                throw new InvalidOperationException("Simulated unmapped OIDC issuer; rejecting.");

            var parts = raw.Split('|');
            var subject = parts[0];
            if (string.IsNullOrEmpty(subject))
                // Mirror BifrostContext.BuildAppIdentity: an authenticated principal with no subject
                // claim throws rather than collapse to anonymous.
                throw new InvalidOperationException("Authenticated principal has no subject claim.");

            var ctx = new Dictionary<string, object?> { ["user_id"] = subject };
            if (parts.Length > 1 && parts[1].Length > 0)
                ctx["tenant_id"] = parts[1];
            if (parts.Length > 2 && parts[2].Length > 0)
                ctx["roles"] = parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 3 && parts[3].Length > 0)
                ctx[BifrostProfile.UserContextKey] = _profiles?.Get(parts[3])
                    ?? throw new InvalidOperationException($"Test profile '{parts[3]}' is not registered.");
            return ctx;
        }

        public IDictionary<string, object?> CreateUserContext(HttpContext context, IDictionary<string, object?> existing)
            => CreateUserContext(context);
    }
}
