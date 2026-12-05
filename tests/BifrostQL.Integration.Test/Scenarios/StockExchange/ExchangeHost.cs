using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Cdc;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.OData;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

/// <summary>One delivered CDC event, in the order the sinks of both hosts saw them.</summary>
internal sealed record Delivery(string Host, long OutboxId, string Aggregate, string Subject, JsonObject Data, long Sequence);

/// <summary>
/// The sink every host delivers into. It records each delivery with a global sequence number and
/// completes <see cref="Drained"/> once <see cref="Expected"/> events have arrived, so the test
/// waits on the deliveries themselves instead of polling.
/// </summary>
internal sealed class DeliveryLog
{
    private long _sequence;
    private readonly ConcurrentQueue<Delivery> _all = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _expected = long.MaxValue;

    public IReadOnlyList<Delivery> All => _all.ToList();
    public Task Drained => _drained.Task;

    public void Expect(long count)
    {
        Interlocked.Exchange(ref _expected, count);
        Check();
    }

    public void Record(string host, JsonObject envelope)
    {
        var id = long.Parse(envelope["id"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture);
        _all.Enqueue(new Delivery(host, id, envelope["source"]!.ToString(), envelope["subject"]!.ToString(),
            (JsonObject)envelope["data"]!.DeepClone(), Interlocked.Increment(ref _sequence)));
        Check();
    }

    private void Check()
    {
        if (_all.Count >= Interlocked.Read(ref _expected))
            _drained.TrySetResult();
    }

    public sealed class Sink(string host, DeliveryLog log) : IEventSink
    {
        public ValueTask<EventDeliveryResult> DeliverAsync(JsonObject envelope, string idempotencyKey, CancellationToken cancellationToken)
        {
            log.Record(host, envelope);
            return ValueTask.FromResult(EventDeliveryResult.Delivered);
        }
    }
}

/// <summary>
/// One exchange host: the production registrar (<c>AddBifrostQL</c>) on a test server, with the
/// GraphQL endpoint, the schema-reload trigger, the OData front door and the CDC dispatcher
/// draining into the shared <see cref="DeliveryLog"/>. Every request carries an authenticated
/// trader identity, set by middleware the way an authentication handler would.
/// </summary>
internal sealed class ExchangeHost : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly HttpClient _client;

    private ExchangeHost(string name, IHost host, CapturingLoggerProvider logs)
    {
        Name = name;
        _host = host;
        _client = host.GetTestClient();
        Logs = logs;
    }

    public string Name { get; }
    public CapturingLoggerProvider Logs { get; }
    public IServiceProvider Services => _host.Services;

    public static IReadOnlyList<string> Metadata(ExchangeDatabase db, bool withReloadChannel)
    {
        var codes = ExchangeSchema.OverdraftCode(db.Engine);
        var root = $":root {{ policy-admin-role: admin; db-error-passthrough: {codes}; max-query-rows: {ExchangeOracle.Ceiling}; outbox-table: {db.Schema}.__outbox"
            + (withReloadChannel ? $"; schema-reload-channel: {ExchangeSchema.ReloadChannel}" : "") + " }";
        return new[]
        {
            root,
            $"{db.Schema}.fills {{ emit-events: insert }}",
            $"{db.Schema}.positions {{ emit-events: insert,update }}",
            $"{db.Schema}.orders {{ bulk-batch-threshold: 50 }}",
            $"{db.Schema}.ledger_entries {{ bulk-batch-threshold: 50 }}",
        };
    }

    public static async Task<ExchangeHost> StartAsync(string name, ExchangeDatabase db, DeliveryLog deliveries, IReadOnlyList<string> metadata)
    {
        var settings = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < metadata.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        RegisterFactories();
        var logs = new CapturingLoggerProvider();

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddSingleton<IEventSink>(new DeliveryLog.Sink(name, deliveries));
                services.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(db.ConnectionString)
                    .BindProvider(db.Provider)
                    .AddODataEndpoint(odata => odata.RoutePrefix = "/odata"));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    var user = context.Request.Headers.TryGetValue("X-Test-User", out var u) ? u.ToString() : "trader";
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                    {
                        new Claim(ClaimTypes.NameIdentifier, user),
                        new Claim(ClaimTypes.Role, "admin"),
                    }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
                app.UseBifrostSchemaReload();
                app.UseBifrostOData();
            });
        }).StartAsync();
        return new ExchangeHost(name, host, logs);
    }

    public static void RegisterFactories()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    public async Task<JsonDocument> GraphQlAsync(string query)
    {
        using var response = await _client.PostAsync("/graphql",
            new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"));
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new Xunit.Sdk.XunitException($"{Name}: non-JSON GraphQL answer {(int)response.StatusCode}: {text}");
        }
    }

    /// <summary>Runs a query that must succeed and returns its <c>data</c>.</summary>
    public async Task<JsonElement> DataAsync(string query)
    {
        var doc = await GraphQlAsync(query);
        if (doc.RootElement.TryGetProperty("errors", out var errors))
            throw new Xunit.Sdk.XunitException($"{Name}: expected no errors for {query}\n{errors.GetRawText()}");
        return doc.RootElement.GetProperty("data").Clone();
    }

    public async Task<(HttpStatusCode Status, JsonDocument Body)> ODataAsync(string pathAndQuery)
    {
        using var response = await _client.GetAsync(pathAndQuery);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text));
    }

    public async Task<(HttpStatusCode Status, JsonDocument Body)> ReloadAsync()
    {
        using var response = await _client.PostAsync("/_schema-reload",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        return (response.StatusCode, JsonDocument.Parse(await response.Content.ReadAsStringAsync()));
    }

    public async Task<IReadOnlyList<string>> OrderColumnsAsync()
    {
        var data = await DataAsync("{ _dbSchema(graphQlName: \"orders\") { columns { dbName } } }");
        return data.GetProperty("_dbSchema")[0].GetProperty("columns").EnumerateArray()
            .Select(c => c.GetProperty("dbName").GetString()!).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }
}
