using System.Net.Http.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// With auth off every caller is anonymous, so every caller could be a link caller, and a link
/// caller's error is logged without its message: the message may quote the link value, a bearer
/// secret. On a host where nothing is marked <c>link-read</c> there is no such value, and the
/// message was withheld all the same, so an operator could not see why a write was refused.
/// </summary>
public sealed class AuthOffErrorLoggingTests : IAsyncLifetime
{
    private const string Token = "tok_A1b2C3d4E5f6G7h8I9j0K1l2M3n4O5p6";
    private const string TokenStart = "tok_A1b2C3d4E5f6G7h8";
    private const string RefusedWrite = "mutation { invoices(insert: { number: \"INV-2\", token: \"t\" }) }";
    private const string Withheld = "message withheld";
    private const string Refusal = "Access denied by authorization policy.";
    private const string ReadOnlyTable = "main.invoices { policy-actions: read }";
    private const string LinkView = "main.invoice_link { link-read: token }";

    private readonly CapturedLogs _logs = new();
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"auth-off-log-{Guid.NewGuid():N}.db");

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using var conn = new SqliteConnection($"Data Source={_dbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE invoices (id INTEGER PRIMARY KEY, number TEXT NOT NULL, token TEXT NOT NULL);" +
            "CREATE VIEW invoice_link AS SELECT id, number, token FROM invoices;" +
            $"INSERT INTO invoices VALUES (1, 'INV-1', '{Token}');";
        await cmd.ExecuteNonQueryAsync();
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task WithNoLinkObjectOnTheHost_ARefusedWrite_LogsWhy()
    {
        using var host = await StartAsync(services => services.AddBifrostQL(o => Bind(o, ReadOnlyTable)));

        await PostAsync(host, RefusedWrite);

        ErrorLines().Should().Contain(m => m.Contains(Refusal, StringComparison.Ordinal))
            .And.NotContain(m => m.Contains(Withheld, StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNoLinkObjectOnAnyOfSeveralEndpoints_ARefusedWrite_LogsWhy()
    {
        using var host = await StartEndpointsAsync(otherRules: [], otherSources: []);

        await PostAsync(host, RefusedWrite);

        ErrorLines().Should().Contain(m => m.Contains(Refusal, StringComparison.Ordinal))
            .And.NotContain(m => m.Contains(Withheld, StringComparison.Ordinal));
    }

    /// <summary>Each way a host can hold a link object the request may have been meant for.</summary>
    [Theory]
    [InlineData("the endpoint's rules")]
    [InlineData("the endpoint's metadata source")]
    [InlineData("a profile the request did not name")]
    [InlineData("the rules of an endpoint not loaded yet")]
    [InlineData("the metadata source of an endpoint not loaded yet")]
    public async Task WithALinkObjectOnTheHost_NoLogLineHoldsTheLinkValue(string markedBy)
    {
        using var host = await (markedBy switch
        {
            "the endpoint's rules" => StartAsync(s => s.AddBifrostQL(o => Bind(o, ReadOnlyTable, LinkView))),
            "the endpoint's metadata source" => StartAsync(s => s.AddBifrostQL(o => Bind(o, ReadOnlyTable)
                .AddMetadataSources([new FileMetadataSource([LinkView])]))),
            "a profile the request did not name" => StartAsync(s => s.AddBifrostQL(o => Bind(o, ReadOnlyTable)
                .AddProfile(new BifrostProfile { Name = "links", Metadata = [LinkView], AllowWidening = true }))),
            "the rules of an endpoint not loaded yet" => StartEndpointsAsync([LinkView], []),
            "the metadata source of an endpoint not loaded yet" => StartEndpointsAsync([], [new FileMetadataSource([LinkView])]),
            _ => throw new ArgumentOutOfRangeException(nameof(markedBy)),
        });

        // Each error's message quotes the literal it rejects.
        await PostAsync(host, $$"""{ invoice_link(filter: { token: { _eq: {{Token}} } }) { data { number } } }""");
        await PostAsync(host, $$"""{ invoice_link(filter: { id: { _eq: "{{Token}}" } }) { data { number } } }""");
        await PostAsync(host, $$"""{ invoice_link(filter: { token: { {{Token}}: "x" } }) { data { number } } }""");

        ErrorLines().Should().HaveCountGreaterThanOrEqualTo(3, "each request fails")
            .And.OnlyContain(m => m.Contains(Withheld, StringComparison.Ordinal));
        _logs.Messages.Should().NotContain(m => m.Contains(TokenStart, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Control for the theory above: those messages do quote the value they reject.</summary>
    [Fact]
    public async Task TheRejectedLiteral_IsInTheMessageItself()
    {
        using var host = await StartAsync(s => s.AddBifrostQL(o => Bind(o, ReadOnlyTable)));

        var body = await PostAsync(host, $$"""{ invoice_link(filter: { token: { {{Token}}: "x" } }) { data { number } } }""");

        body.Should().Contain(Token);
    }

    private IEnumerable<string> ErrorLines()
        => _logs.Messages.Where(m => m.Contains(": GraphQL Error", StringComparison.Ordinal)).ToList();

    private BifrostSetupOptions Bind(BifrostSetupOptions options, params string[] rules)
    {
        var values = new Dictionary<string, string?> { ["Bifrost:DisableAuth"] = "true", ["Bifrost:Path"] = "/graphql" };
        for (var i = 0; i < rules.Length; i++)
            values[$"Bifrost:Metadata:{i}"] = rules[i];
        return options
            .BindConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Bifrost"))
            .BindConnectionString($"Data Source={_dbPath}")
            .BindProvider("sqlite");
    }

    /// <summary>Two endpoints on one host; only <c>/graphql</c> is ever asked.</summary>
    private Task<IHost> StartEndpointsAsync(string[] otherRules, IMetadataSource[] otherSources)
        => StartAsync(services => services.AddBifrostEndpoints(o => o
            .AddEndpoint(e => Endpoint(e, "/graphql", [ReadOnlyTable], []))
            .AddEndpoint(e => Endpoint(e, "/links", otherRules, otherSources))),
            app => app.UseBifrostEndpoints());

    private void Endpoint(BifrostEndpointConfig endpoint, string path, string[] rules, IMetadataSource[] sources)
    {
        endpoint.ConnectionString = $"Data Source={_dbPath}";
        endpoint.Provider = "sqlite";
        endpoint.Path = path;
        endpoint.PlaygroundPath = path + "-play";
        endpoint.DisableAuth = true;
        endpoint.Metadata = rules;
        endpoint.MetadataSources = sources;
    }

    private Task<IHost> StartAsync(Action<IServiceCollection> register, Action<IApplicationBuilder>? mount = null)
        => new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddProvider(_logs));
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                register(services);
            });
            web.Configure(app =>
            {
                if (mount is null)
                    app.UseBifrostQL();
                else
                    mount(app);
            });
        }).StartAsync();

    private static async Task<string> PostAsync(IHost host, string query)
    {
        using var reply = await host.GetTestClient().PostAsync("/graphql", JsonContent.Create(new { query }));
        var body = await reply.Content.ReadAsStringAsync();
        body.Should().Contain("\"errors\"");
        return body;
    }
}
