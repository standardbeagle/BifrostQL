using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// A scratch MySQL database behind the production registrar (<c>AddBifrostQL</c>) on a test
/// server, the MySQL twin of <see cref="PostgresGraphQlHost"/> for facts that must cross the
/// whole HTTP request path. Callers are anonymous (<c>DisableAuth</c>).
/// </summary>
public sealed class MySqlGraphQlHost : IAsyncDisposable
{
    public const string SkipReason = "BIFROST_TEST_MYSQL environment variable not set";

    public static bool IsConfigured => TestDatabases.IsConfigured(TestEngine.MySql);

    private readonly TestDatabase _database;
    private readonly IHost _host;
    private readonly HttpClient _client;

    private MySqlGraphQlHost(TestDatabase database, IHost host)
    {
        _database = database;
        _host = host;
        _client = host.GetTestClient();
    }

    /// <summary>
    /// Creates a database (<see cref="TestDatabases.CreateAsync"/>) for <paramref name="purpose"/>,
    /// runs each of <paramref name="statements"/> in it, and starts a server over it with the rules
    /// <paramref name="metadata"/> gives for its schema, which on MySQL is the database's name.
    /// </summary>
    public static async Task<MySqlGraphQlHost> StartAsync(
        string purpose, IReadOnlyList<string> statements, Func<string, IReadOnlyList<string>> metadata,
        Action<IServiceCollection>? services = null)
    {
        var database = await TestDatabases.CreateAsync(TestEngine.MySql, purpose);
        foreach (var statement in statements)
            await database.ExecuteAsync(statement);

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        var rules = metadata(database.Name);
        for (var i = 0; i < rules.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = rules[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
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
                    .BindProvider("mysql"));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();

        return new MySqlGraphQlHost(database, host);
    }

    public async Task<JsonDocument> PostAsync(string query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
        request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    /// <summary>The one value <paramref name="sql"/> returns, read past the server.</summary>
    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new MySqlConnection(_database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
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
