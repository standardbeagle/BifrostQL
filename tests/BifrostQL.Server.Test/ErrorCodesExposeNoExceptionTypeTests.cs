using System.Net.Http.Json;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BifrostQL.Server.Test;

/// <summary>
/// An error's <c>extensions</c> name conditions, never the .NET exceptions behind them. GraphQL.NET
/// writes a code for every exception in the chain into <c>extensions.codes</c>, so a failed
/// operation answered <c>FORMAT</c> and a unique violation the driver's name.
/// </summary>
public sealed class ErrorCodesExposeNoExceptionTypeTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"error-codes-{Guid.NewGuid():N}.db");
    private IHost _host = null!;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE tags (id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);" +
                "INSERT INTO tags (id, name) VALUES (1, 'taken');";
            await cmd.ExecuteNonQueryAsync();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = ":root { operations: badWrite, badRead, slowRead, refusedRead }",
        }).Build();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString($"Data Source={_dbPath}")
                    .BindProvider("sqlite")
                    .AddOperation<BadWrite>().AddOperation<BadRead>().AddOperation<SlowRead>().AddOperation<RefusedRead>());
                services.AddBifrostEngine();
            });
            web.Configure(app =>
            {
                app.UseBifrostGraphQL("/frontend");
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        _host.Dispose();
        SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
        return ValueTask.CompletedTask;
    }

    [Theory]
    // An operation's own code threw a FormatException, in a mutation (wrapped) and a query (not).
    [InlineData("mutation { badWrite }", "OPERATION_FAILED", "BIFROST_EXECUTION_ERROR")]
    [InlineData("{ badRead }", "BIFROST_EXECUTION_ERROR")]
    // The driver's exception behind a constraint refusal, and a refusal that wraps another exception.
    [InlineData("mutation { tags(insert: { name: \"taken\" }) }", "CONFLICT", "BIFROST_EXECUTION_ERROR")]
    [InlineData("{ refusedRead }", "NOT_TODAY", "BIFROST_EXECUTION_ERROR")]
    // The mount itself words a statement timeout.
    [InlineData("{ slowRead }", "STATEMENT_TIMEOUT")]
    public async Task ExtensionsNameTheCondition_AndNoExceptionType(string query, params string[] codes)
    {
        var (extensions, body) = await ExtensionsAsync("/graphql", query);

        extensions.GetProperty("code").GetString().Should().Be(codes[0], body);
        extensions.GetProperty("codes").EnumerateArray().Select(c => c.GetString()).Should().Equal(codes, body);
    }

    /// <summary>A validation error keeps GraphQL.NET's own code and drops what lies behind it.</summary>
    [Theory]
    [InlineData("{ tags(limit: \"many\") { data { id } } }")]
    [InlineData("{ tags(limit: 99999999999999999999) { data { id } } }")]
    [InlineData("{ tags { data { id } }")]
    public async Task ARequestThatDoesNotValidate_CarriesOneCode(string query)
    {
        var (extensions, body) = await ExtensionsAsync("/graphql", query);

        extensions.GetProperty("codes").EnumerateArray().Select(c => c.GetString())
            .Should().Equal([extensions.GetProperty("code").GetString()], body);
    }

    /// <summary>The engine's own mounts map the code by hand, so they need the same rule.</summary>
    [Theory]
    [InlineData("mutation { badWrite }", "OPERATION_FAILED")]
    [InlineData("{ badRead }", "BIFROST_EXECUTION_ERROR")]
    public async Task TheFrontendMount_NamesTheSameCode(string query, string code)
    {
        var (extensions, body) = await ExtensionsAsync("/frontend", query);

        extensions.GetProperty("code").GetString().Should().Be(code, body);
        body.Should().NotContain("FORMAT");
    }

    private async Task<(JsonElement Extensions, string Body)> ExtensionsAsync(string path, string query)
    {
        using var reply = await _client.PostAsync(path, JsonContent.Create(new { query }));
        var body = await reply.Content.ReadAsStringAsync();
        using var json = JsonDocument.Parse(body);
        json.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(body);
        return (errors[0].GetProperty("extensions").Clone(), body);
    }

    private sealed class BadWrite : IBifrostOperation
    {
        public string Name => "badWrite";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";
        public ValueTask<object?> ExecuteAsync(BifrostOperationContext context) => throw new FormatException("line 3 is not a number");
    }

    private sealed class BadRead : IBifrostOperation
    {
        public string Name => "badRead";
        public BifrostOperationKind Kind => BifrostOperationKind.Query;
        public string Signature => ": Int";
        public ValueTask<object?> ExecuteAsync(BifrostOperationContext context) => throw new FormatException("line 3 is not a number");
    }

    private sealed class SlowRead : IBifrostOperation
    {
        public string Name => "slowRead";
        public BifrostOperationKind Kind => BifrostOperationKind.Query;
        public string Signature => ": Int";
        public ValueTask<object?> ExecuteAsync(BifrostOperationContext context) => throw new TimeoutException("the command timed out");
    }

    private sealed class RefusedRead : IBifrostOperation
    {
        public string Name => "refusedRead";
        public BifrostOperationKind Kind => BifrostOperationKind.Query;
        public string Signature => ": Int";
        public ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
            => throw new BifrostExecutionError("Not today.", new KeyNotFoundException("calendar")) { ErrorCode = "NOT_TODAY" };
    }
}
