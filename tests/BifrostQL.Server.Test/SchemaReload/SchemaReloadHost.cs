using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Server.SchemaReload;
using BifrostQL.Sqlite;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Server.Test.SchemaReload;

/// <summary>
/// A SQLite file database behind the production registrar (<c>AddBifrostQL</c>) with the
/// reload trigger mounted (<c>UseBifrostSchemaReload</c>). The caller's identity comes from the
/// <c>X-Test-User</c> / <c>X-Test-Role</c> headers, the way an authentication handler would leave it.
/// </summary>
internal sealed class SchemaReloadHost : IAsyncDisposable
{
    private readonly string _dbPath;
    private readonly IHost _host;
    private readonly HttpClient _client;

    private SchemaReloadHost(string dbPath, IHost host)
    {
        _dbPath = dbPath;
        _host = host;
        _client = host.GetTestClient();
    }

    public IServiceProvider Services => _host.Services;

    public static async Task<SchemaReloadHost> StartAsync(
        string seedSql, IReadOnlyList<string> metadata,
        Action<BifrostSetupOptions>? bifrost = null, Action<IServiceCollection>? services = null)
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"schema-reload-{Guid.NewGuid():N}.db");
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ExecAsync(dbPath, seedSql);

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        };
        for (var i = 0; i < metadata.Count; i++)
            settings[$"Bifrost:Metadata:{i}"] = metadata[i];
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(collection =>
            {
                collection.AddRouting();
                // Bursts in these facts are deliberate; the interval has its own fact.
                collection.AddSingleton(new BifrostSchemaReloadOptions { MinInterval = TimeSpan.Zero });
                services?.Invoke(collection);
                collection.AddBifrostQL(options =>
                {
                    options.BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString($"Data Source={dbPath}")
                        .BindProvider("sqlite");
                    bifrost?.Invoke(options);
                });
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user))
                    {
                        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, user.ToString()) };
                        foreach (var role in context.Request.Headers["X-Test-Role"])
                            claims.Add(new Claim(ClaimTypes.Role, role!));
                        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    }
                    return next(context);
                });
                app.UseBifrostQL();
                app.UseBifrostSchemaReload();
            });
        }).StartAsync();
        return new SchemaReloadHost(dbPath, host);
    }

    public Task ExecAsync(string sql) => ExecAsync(_dbPath, sql);

    private static async Task ExecAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<JsonDocument> QueryAsync(string query, string? profile = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
        };
        if (profile is not null)
            request.Headers.Add("X-BifrostQL-Profile", profile);
        using var response = await _client.SendAsync(request);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    public Task<HttpResponseMessage> StartQueryAsync(string query)
        => _client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json"),
        });

    /// <summary>Calls the reload trigger as <paramref name="user"/> holding <paramref name="roles"/>.</summary>
    public async Task<(HttpStatusCode Status, JsonDocument Body)> ReloadAsync(
        string? user, string[]? roles = null, string method = "POST", string? contentType = "application/json")
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "/_schema-reload");
        if (method != "GET")
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes("{}"));
            if (contentType is not null)
                request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        }
        if (user is not null)
        {
            request.Headers.Add("X-Test-User", user);
            foreach (var role in roles ?? Array.Empty<string>())
                request.Headers.Add("X-Test-Role", role);
        }
        using var response = await _client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, JsonDocument.Parse(text.Length == 0 ? "{}" : text));
    }

    /// <summary>The column names <c>_dbSchema</c> lists for <paramref name="table"/>.</summary>
    public async Task<IReadOnlyList<string>> DbSchemaColumnsAsync(string table)
    {
        using var reply = await QueryAsync($"{{ _dbSchema(graphQlName: \"{table}\") {{ columns {{ dbName }} }} }}");
        AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("_dbSchema")[0].GetProperty("columns")
            .EnumerateArray().Select(c => c.GetProperty("dbName").GetString()!).ToList();
    }

    public static void AssertNoErrors(JsonDocument reply)
    {
        if (reply.RootElement.TryGetProperty("errors", out _))
            throw new Xunit.Sdk.XunitException("Expected no errors: " + reply.RootElement.GetRawText());
    }

    public static bool HasErrors(JsonDocument reply) => reply.RootElement.TryGetProperty("errors", out _);

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }
}
