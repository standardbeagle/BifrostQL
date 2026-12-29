using System.Net.Http;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// <c>bifrostui "&lt;connection&gt;"</c> binds the server at startup, but a fresh window
/// opened on the welcome screen: <c>/api/health</c> said only <c>connected</c>, which is
/// also true after any connect a previous window made, so the SPA could not tell the
/// command-line connection apart. Health now names it (<c>startupConnection</c>). The active
/// connection's database name rides beside it for the header, never the string itself.
/// </summary>
public sealed class StartupConnectionHealthTests : IAsyncLifetime
{
    private const string StartupString = "Server=127.0.0.1,1433;Database=hartwell;User Id=sa;Password=s3cret-pw;TrustServerCertificate=True";
    private readonly ConnectionState _state = new();
    private WebApplication? _app;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.MapMetadataEndpoints(_state);
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private async Task<(JsonElement Body, string Text)> Health()
    {
        var text = await _client.GetStringAsync("/api/health");
        return (JsonDocument.Parse(text).RootElement.Clone(), text);
    }

    [Fact]
    public async Task NoConnection_IsNotAStartupConnection()
    {
        var (health, _) = await Health();

        health.GetProperty("connected").GetBoolean().Should().BeFalse();
        health.GetProperty("startupConnection").GetBoolean().Should().BeFalse();
        health.GetProperty("database").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task CommandLineConnection_IsReportedWithItsDatabaseNameAndNoSecret()
    {
        _state.SetInitial(StartupString, BifrostDbProvider.SqlServer);

        var (health, text) = await Health();

        health.GetProperty("connected").GetBoolean().Should().BeTrue();
        health.GetProperty("startupConnection").GetBoolean().Should().BeTrue();
        health.GetProperty("database").GetString().Should().Be("hartwell");
        text.Should().NotContain("s3cret-pw").And.NotContain("Password");
    }

    [Fact]
    public async Task AConnectAfterStartup_IsNoLongerTheStartupConnection_EvenWithTheSameString()
    {
        _state.SetInitial(StartupString, BifrostDbProvider.SqlServer);
        var services = new ServiceCollection().BuildServiceProvider();
        await _state.ActivateAsync(services, new ActiveConnection(StartupString, BifrostDbProvider.SqlServer), profileSchema: null, CancellationToken.None);

        var (health, _) = await Health();

        health.GetProperty("connected").GetBoolean().Should().BeTrue();
        health.GetProperty("startupConnection").GetBoolean().Should().BeFalse();
        // UI-030: the name follows the active connection, not the startup flag.
        health.GetProperty("database").GetString().Should().Be("hartwell");
    }

    /// <summary>
    /// UI-030: a connection made from the UI (a SQLite file, a vault server) reported
    /// <c>"database": null</c> beside <c>connected: true</c>, because the name was filled only
    /// for the command-line connection. It names the active database, never the string.
    /// </summary>
    [Theory]
    [InlineData("Data Source=/home/u/quickstart/northwind.db;Pooling=False", BifrostDbProvider.Sqlite, "northwind.db")]
    [InlineData("Host=h;Database=crm;Username=u;Password=s3cret-pw", BifrostDbProvider.PostgreSql, "crm")]
    public async Task AConnectionMadeInTheUi_ReportsItsDatabaseName(string connectionString, BifrostDbProvider provider, string database)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        await _state.ActivateAsync(services, new ActiveConnection(connectionString, provider), profileSchema: null, CancellationToken.None);

        var (health, text) = await Health();

        health.GetProperty("connected").GetBoolean().Should().BeTrue();
        health.GetProperty("startupConnection").GetBoolean().Should().BeFalse();
        health.GetProperty("database").GetString().Should().Be(database);
        text.Should().NotContain("s3cret-pw").And.NotContain("/home/u");
    }

    [Theory]
    [InlineData("Host=h;Database=crm;Username=u;Password=p", BifrostDbProvider.PostgreSql, "crm")]
    [InlineData("Data Source=srv;Initial Catalog=ops;Integrated Security=true", BifrostDbProvider.SqlServer, "ops")]
    [InlineData("Data Source=/var/data/shop.db", BifrostDbProvider.Sqlite, "shop.db")]
    [InlineData("Data Source=srv;Integrated Security=true", BifrostDbProvider.SqlServer, null)]
    public void DatabaseNameOf_ReadsTheDatabaseKey(string connectionString, BifrostDbProvider provider, string? expected)
    {
        MetadataEndpoints.DatabaseNameOf(new ActiveConnection(connectionString, provider)).Should().Be(expected);
    }
}
