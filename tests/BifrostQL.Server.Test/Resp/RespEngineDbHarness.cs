using System.Security.Claims;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server.Resp;
using BifrostQL.SqlServer;
using BifrostQL.TestDb;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// <see cref="RespRealDbHarness"/> on a typed engine: a scratch SQL Server, Postgres or MySQL database
    /// from <see cref="TestDatabases.CreateAsync"/>, seeded, behind the full BifrostQL endpoint stack,
    /// with a loopback RESP front door on that stack's real executors. For bugs that only show where
    /// the driver hands back typed values (datetime, uniqueidentifier/uuid, decimal) and the engine
    /// compares them with its own rules, which in-memory SQLite (text everywhere) cannot reproduce.
    /// </summary>
    internal sealed class RespEngineDbHarness : IAsyncDisposable
    {
        private const string EndpointPath = "/graphql";
        private const string LoginUser = "u";
        private const string LoginSecret = "pw";

        private TestDatabase _database = null!;
        private IHost _host = null!;
        private readonly RespWireOptions _options = new()
        {
            RequireAuthentication = true,
            Endpoint = EndpointPath,
            AllowCleartextAuth = true,
        };

        private readonly StatementCounter _statements = new();

        public TestEngine Engine { get; private init; }

        /// <summary>The host's real read executor, for driving another front door (OData, gRPC) over the same database.</summary>
        public IQueryIntentExecutor Reads => _host.Services.GetRequiredService<IQueryIntentExecutor>();

        public string EndpointPathValue => EndpointPath;

        public string ConnectionString => _database.ConnectionString;

        /// <summary>How many read statements the pipeline has run against <paramref name="table"/>.</summary>
        public int ReadStatements(string table) => _statements.Count(table);

        public static async Task<RespEngineDbHarness> StartAsync(
            TestEngine engine, string purpose, IEnumerable<string> seedSql,
            string[]? metadataRules = null, bool enableWrites = false)
        {
            var harness = new RespEngineDbHarness { Engine = engine };
            harness._options.EnableWrites = enableWrites;
            harness._database = await TestDatabases.CreateAsync(engine, purpose);
            foreach (var sql in seedSql)
                await harness._database.ExecuteAsync(sql);

            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
            DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
            harness._host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddBifrostEndpoints(o =>
                {
                    o.AddQueryObservers(new IQueryObserver[] { harness._statements });
                    o.AddEndpoint(e =>
                    {
                        e.ConnectionString = harness._database.ConnectionString;
                        e.Provider = engine switch
                        {
                            TestEngine.Postgres => "postgres",
                            TestEngine.MySql => "mysql",
                            _ => "sqlserver",
                        };
                        e.Path = EndpointPath;
                        e.Metadata = metadataRules ?? Array.Empty<string>();
                        e.DisableAuth = true;
                    });
                }));
                web.Configure(_ => { });
            }).StartAsync();
            return harness;
        }

        /// <summary>Opens an authenticated loopback RESP session as <paramref name="principal"/> and runs one script.</summary>
        public async Task<T> RunAsync<T>(ClaimsPrincipal principal, Func<RespTestClient, Task<T>> script)
        {
            var store = new FakeRespCredentialStore().Add(LoginUser, LoginSecret, principal);
            var options = _options;
            var handlerServices = new ServiceCollection()
                .AddSingleton(_host.Services.GetRequiredService<IQueryIntentExecutor>())
                .AddSingleton(_host.Services.GetRequiredService<IMutationIntentExecutor>())
                .AddSingleton(options)
                .AddSingleton(new RespScanCursorPolicy(options.ScanCursorTtl))
                .BuildServiceProvider();

            await using var fixture = await RespFixture.StartAsync(store, handlerServices, options, RespDataHandlers.All());
            await RespWire.AuthenticateAsync(fixture.Client, LoginUser, LoginSecret);
            return await script(fixture.Client);
        }

        private sealed class StatementCounter : IQueryObserver
        {
            private readonly System.Collections.Concurrent.ConcurrentQueue<string> _tables = new();

            public QueryPhase[] Phases { get; } = { QueryPhase.AfterExecute };

            public ValueTask OnQueryPhaseAsync(QueryPhase phase, QueryObserverContext context)
            {
                _tables.Enqueue(context.Table.DbName);
                return ValueTask.CompletedTask;
            }

            public int Count(string table) => _tables.Count(t => string.Equals(t, table, StringComparison.OrdinalIgnoreCase));
        }

        public async ValueTask DisposeAsync()
        {
            if (_host is not null)
            {
                await _host.StopAsync();
                _host.Dispose();
            }
            if (_database is not null)
                await _database.DisposeAsync();
        }
    }
}
