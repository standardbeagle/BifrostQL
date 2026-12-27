using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Server;
using BifrostQL.SqlServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// A scratch SQL Server database behind the production registrar (<c>AddBifrostQL</c>) on a
/// test server, the SQL Server twin of <see cref="PostgresGraphQlHost"/> for facts that must
/// cross the whole HTTP request path. Anonymous callers only (<c>DisableAuth</c>).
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
    /// <paramref name="metadata"/> rules.
    /// </summary>
    public static async Task<SqlServerGraphQlHost> StartAsync(
        string purpose, IReadOnlyList<string> batches, IReadOnlyList<string> metadata, bool noCount = false)
    {
        var database = await TestDatabases.CreateAsync(TestEngine.SqlServer, purpose);
        foreach (var batch in batches)
            await database.ExecuteAsync(batch);

        if (noCount)
            NoCountSqlServerFactory.Mark(database.ConnectionString);

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        for (var i = 0; i < metadata.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => NoCountSqlServerFactory.For(cs));
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(collection =>
            {
                collection.AddRouting();
                collection.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(database.ConnectionString)
                    .BindProvider("sqlserver"));
            });
            web.Configure(app => app.UseBifrostQL());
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

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        await _database.DisposeAsync();
    }
}
