using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Server.Test.SchemaReload
{
    /// <summary>
    /// The real read executor with a reload forced into the gap every protocol adapter has
    /// between <see cref="IQueryIntentExecutor.GetModelAsync(string?, IDictionary{string, object?}?)"/> (it builds its query against that
    /// model) and <see cref="IQueryIntentExecutor.ExecuteAsync"/>. While armed, each read first
    /// runs a real <see cref="IBifrostSchemaReloader.ReloadAsync"/>, so the real executor refuses
    /// it with the retryable <c>SCHEMA_RELOADED</c> condition, exactly as a reload landing
    /// mid-request does. Once the armed reads are spent it passes through, so a retry succeeds.
    /// </summary>
    internal sealed class ReloadBeforeReadExecutor : IQueryIntentExecutor
    {
        private readonly IQueryIntentExecutor _inner;
        private readonly Func<IBifrostSchemaReloader> _reloader;
        private int _armed;

        public ReloadBeforeReadExecutor(IQueryIntentExecutor inner, Func<IBifrostSchemaReloader> reloader)
        {
            _inner = inner;
            _reloader = reloader;
        }

        /// <summary>The next <paramref name="reads"/> reads are each overtaken by a reload.</summary>
        public void Arm(int reads = 1) => Volatile.Write(ref _armed, reads);

        public int Reloads { get; private set; }

        public Task<IDbModel> GetModelAsync(string? endpoint = null) => _inner.GetModelAsync(endpoint);

        public async Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Decrement(ref _armed) >= 0)
            {
                (await _reloader().ReloadAsync(intent.Endpoint)).Succeeded.Should().BeTrue();
                Reloads++;
            }
            return await _inner.ExecuteAsync(intent, cancellationToken);
        }

        /// <summary>
        /// Replaces the registered <see cref="IQueryIntentExecutor"/> with this wrapper over it (and
        /// registers the wrapper itself, so a test can arm it). Call after AddBifrostEndpoints.
        /// </summary>
        public static void Decorate(IServiceCollection services)
        {
            var original = services.Last(d => d.ServiceType == typeof(IQueryIntentExecutor));
            services.Remove(original);
            services.AddSingleton(sp => new ReloadBeforeReadExecutor(
                original.ImplementationInstance as IQueryIntentExecutor
                    ?? (IQueryIntentExecutor?)original.ImplementationFactory?.Invoke(sp)
                    ?? (IQueryIntentExecutor)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!),
                () => sp.GetRequiredService<IBifrostSchemaReloader>()));
            services.AddSingleton<IQueryIntentExecutor>(sp => sp.GetRequiredService<ReloadBeforeReadExecutor>());
        }
    }

    /// <summary>
    /// A minimal production-registered endpoint (<c>AddBifrostEndpoints</c>) over a shared-cache
    /// SQLite database, for adapter tests that take an <see cref="IQueryIntentExecutor"/> directly.
    /// <see cref="Reads"/> is the real executor behind a <see cref="ReloadBeforeReadExecutor"/>.
    /// </summary>
    internal sealed class StaleReadHost : IAsyncDisposable
    {
        public const string EndpointPath = "/graphql";

        private readonly SqliteConnection _keepAlive;
        private readonly IHost _host;

        private StaleReadHost(SqliteConnection keepAlive, IHost host)
        {
            _keepAlive = keepAlive;
            _host = host;
            Reads = host.Services.GetRequiredService<ReloadBeforeReadExecutor>();
        }

        public ReloadBeforeReadExecutor Reads { get; }

        public IServiceProvider Services => _host.Services;

        public static async Task<StaleReadHost> StartAsync(string name, string[] metadataRules, string[] seedSql)
        {
            var connString = $"Data Source=stale_{name};Mode=Memory;Cache=Shared";
            var keepAlive = new SqliteConnection(connString);
            await keepAlive.OpenAsync();
            foreach (var sql in seedSql)
            {
                await using var cmd = new SqliteCommand(sql, keepAlive);
                await cmd.ExecuteNonQueryAsync();
            }

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddBifrostEndpoints(o => o.AddEndpoint(e =>
                    {
                        e.ConnectionString = connString;
                        e.Provider = "sqlite";
                        e.Path = EndpointPath;
                        e.Metadata = metadataRules;
                        e.DisableAuth = true;
                    }));
                    ReloadBeforeReadExecutor.Decorate(services);
                });
                web.Configure(_ => { });
            }).StartAsync();
            return new StaleReadHost(keepAlive, host);
        }

        /// <summary>Runs SQL on the database directly, bypassing the host (a migration the model has not seen).</summary>
        public async Task ExecuteSqlAsync(string sql)
        {
            await using var cmd = new SqliteCommand(sql, _keepAlive);
            await cmd.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _host.StopAsync();
            _host.Dispose();
            await _keepAlive.DisposeAsync();
        }
    }
}
