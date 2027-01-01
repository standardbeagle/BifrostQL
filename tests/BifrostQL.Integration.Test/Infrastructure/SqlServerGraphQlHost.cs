using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using GraphQL;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// A scratch SQL Server database behind the production registrar (<c>AddBifrostQL</c>) on a
/// test server, the SQL Server twin of <see cref="PostgresGraphQlHost"/> for facts that must
/// cross the whole HTTP request path. Callers are anonymous (<c>DisableAuth</c>) unless
/// <c>StartAsync</c> is given a user.
/// </summary>
public sealed class SqlServerGraphQlHost : IAsyncDisposable
{
    public const string SkipReason = "BIFROST_TEST_SQLSERVER environment variable not set";

    public static bool IsConfigured => TestDatabases.IsConfigured(TestEngine.SqlServer);

    private readonly TestDatabase _database;
    private readonly IHost _host;
    private readonly HttpClient _client;

    public string ConnectionString { get; }

    private SqlServerGraphQlHost(TestDatabase database, IHost host)
    {
        _database = database;
        ConnectionString = database.ConnectionString;
        _host = host;
        _client = host.GetTestClient();
    }

    /// <summary>
    /// Creates a database (<see cref="TestDatabases.CreateAsync"/>) for <paramref name="purpose"/>,
    /// runs each of <paramref name="batches"/> in it (one batch per <c>CREATE SCHEMA</c> or
    /// other statement SQL Server wants alone), and starts a server over it with
    /// <paramref name="metadata"/> rules. With <paramref name="noCount"/> its connections
    /// open with <c>SET NOCOUNT ON</c>. Every caller is <paramref name="user"/> when given.
    /// </summary>
    public static async Task<SqlServerGraphQlHost> StartAsync(
        string purpose, IReadOnlyList<string> batches, IReadOnlyList<string> metadata, bool noCount = false,
        Action<IServiceCollection>? services = null, string? user = null)
    {
        var database = await TestDatabases.CreateAsync(TestEngine.SqlServer, purpose);
        foreach (var batch in batches)
            await database.ExecuteAsync(batch);

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        for (var i = 0; i < metadata.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(collection =>
            {
                collection.AddRouting();
                services?.Invoke(collection);
                collection.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(database.ConnectionString)
                    .BindProvider("sqlserver"));
                if (!noCount)
                    return;
                // The endpoint as it was built, with its connection factory replaced.
                var registered = collection.Last(d => d.ServiceType == typeof(PathCache<Inputs>));
                collection.AddSingleton(provider =>
                {
                    var built = (PathCache<Inputs>)registered.ImplementationFactory!(provider);
                    var replaced = new PathCache<Inputs>();
                    replaced.AddLoader("/graphql", async () => new Inputs(new Dictionary<string, object?>(await built.GetValueAsync("/graphql"))
                    {
                        ["connFactory"] = new NoCountSqlServerFactory(database.ConnectionString),
                    }));
                    return replaced;
                });
            });
            web.Configure(app =>
            {
                if (user is not null)
                    app.Use((context, next) =>
                    {
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user) }, "test"));
                        return next(context);
                    });
                app.UseBifrostQL();
            });
        }).StartAsync();

        return new SqlServerGraphQlHost(database, host);
    }

    public async Task<JsonDocument> PostAsync(string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
        request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <summary>Posts <paramref name="query"/> with <paramref name="variables"/> as an anonymous caller.</summary>
    public async Task<JsonDocument> PostWithVariablesAsync(string query, object variables)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
        request.Content = new StringContent(JsonSerializer.Serialize(new { query, variables }), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The one value <paramref name="sql"/> returns, read past the server.</summary>
    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await _database.DisposeAsync();
    }
}
