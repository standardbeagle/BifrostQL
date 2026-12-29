using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A tree <c>sync</c> of a row whose table has a <c>concurrency-token</c>. The sync writes only what
/// differs from the stored row, and a current token never differs, so it once dropped the token and
/// then refused the update for not carrying one. Each test reads the token as a client does and
/// sends back what it read.
/// </summary>
public abstract class TreeSyncConcurrencyTokenTestBase : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient _client = null!;

    protected abstract BifrostDbProvider Provider { get; }
    protected abstract string TimeType { get; }
    /// <summary>The seeded token, in the spelling the engine reads and BifrostQL answers with.</summary>
    protected virtual string SeedTime => "2026-01-02 03:04:05.12";
    /// <summary>
    /// The other date-time types and stored spellings a token can have, each with a seed. A plain
    /// <c>update</c> is tried on a table of each.
    /// </summary>
    protected abstract (string Type, string Seed)[] TimeTokens { get; }
    protected virtual string ExtraDdl => "";
    protected abstract void RegisterFactory();
    /// <summary>Creates the database with <paramref name="ddl"/>, or answers null when the engine is not configured.</summary>
    protected abstract Task<string?> CreateDatabaseAsync(string ddl);
    protected abstract Task DropDatabaseAsync();

    public async ValueTask InitializeAsync()
    {
        var connectionString = await CreateDatabaseAsync(
            $"""
            CREATE TABLE counted (id INT NOT NULL PRIMARY KEY, title VARCHAR(100) NOT NULL, token INT NOT NULL);
            CREATE TABLE stamped (id INT NOT NULL PRIMARY KEY, title VARCHAR(100) NOT NULL, token {TimeType} NOT NULL);
            CREATE TABLE counted_lines (id INT NOT NULL PRIMARY KEY, counted_id INT NOT NULL, title VARCHAR(100) NOT NULL, token INT NOT NULL,
                CONSTRAINT fk_lines_counted FOREIGN KEY (counted_id) REFERENCES counted(id));
            INSERT INTO counted (id, title, token) VALUES (1, 'old', 7);
            INSERT INTO stamped (id, title, token) VALUES (1, 'old', '{SeedTime}');
            INSERT INTO counted_lines (id, counted_id, title, token) VALUES (5, 1, 'old', 3);
            {string.Join("\n", TimeTokens.Select((t, i) => $"""
                CREATE TABLE timed_{i} (id INT NOT NULL PRIMARY KEY, title VARCHAR(100) NOT NULL, token {t.Type} NOT NULL);
                INSERT INTO timed_{i} (id, title, token) VALUES (1, 'old', '{t.Seed}');
                """))}
            {ExtraDdl}
            """);
        if (connectionString is null) return;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = "*.* { concurrency-token: token }",
        }).Build();
        RegisterFactory();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(connectionString)
                    .BindProvider(Provider.ToString()));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u-1") }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
        }
        await DropDatabaseAsync();
    }

    [Theory]
    [InlineData("counted")]
    [InlineData("stamped")]
    public Task A_current_token_is_applied(string table) => CurrentIsAppliedAsync(table);

    [Theory]
    [InlineData("counted")]
    [InlineData("stamped")]
    public Task A_stale_token_answers_CONFLICT(string table) => StaleConflictsAsync(table);

    [Theory]
    [InlineData("counted")]
    [InlineData("stamped")]
    public Task An_unchanged_token_alone_writes_nothing(string table) => UnchangedAloneWritesNothingAsync(table);

    [Theory]
    [InlineData("")]
    [InlineData(", token: null")]
    public async Task A_missing_token_is_still_refused(string token)
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var reply = await PostAsync($$"""mutation { counted(sync: { id: 1, title: "new"{{token}} }) }""");

        reply.GetProperty("errors")[0].GetProperty("message").GetString().Should().Contain("must include the concurrency token");
        (await RowAsync("counted")).Title.Should().Be("old");
    }

    [Fact]
    public async Task A_nested_row_carries_its_own_token()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        AssertNoErrors(await PostAsync(
            """mutation { counted(sync: { id: 1, title: "old", token: 7, counted_lines: [{ id: 5, title: "new", token: 3 }] }) }"""));

        var line = await RowAsync("counted_lines", 5);
        line.Title.Should().Be("new");
        line.Token.Should().Be("4");
        (await RowAsync("counted")).Token.Should().Be("7", "the root did not change");
    }

    /// <summary>The token a read answers with updates the row, and so does the one that update wrote.</summary>
    [Fact]
    public async Task A_date_time_token_read_back_updates_the_row_twice_and_then_is_stale()
    {
        Assert.SkipWhen(_host is null, "database not configured");
        var failures = new List<string>();
        for (var i = 0; i < TimeTokens.Length; i++)
        {
            var table = $"timed_{i}";
            var first = (await RowAsync(table)).Token;
            foreach (var title in new[] { "one", "two" })
            {
                var token = (await RowAsync(table)).Token;
                var reply = await PostAsync($$"""mutation { {{table}}(update: { id: 1, title: "{{title}}", token: {{token}} }) }""");
                if (reply.TryGetProperty("errors", out var errors))
                    failures.Add($"{TimeTokens[i]}, update {title} with {token}: {errors[0].GetProperty("message")}");
            }
            var stale = await PostAsync($$"""mutation { {{table}}(update: { id: 1, title: "lost", token: {{first}} }) }""");
            if (!stale.GetRawText().Contains("\"CONFLICT\""))
                failures.Add($"{TimeTokens[i]}, stale {first}: {stale.GetRawText()}");
            var (kept, _) = await RowAsync(table);
            if (kept != "two")
                failures.Add($"{TimeTokens[i]}: the row holds '{kept}'");
        }
        failures.Should().BeEmpty();
    }

    protected async Task CurrentIsAppliedAsync(string table)
    {
        Assert.SkipWhen(_host is null, "database not configured");
        var read = await RowAsync(table);

        AssertNoErrors(await PostAsync($$"""mutation { {{table}}(sync: { id: 1, title: "new", token: {{read.Token}} }) }"""));

        var stored = await RowAsync(table);
        stored.Title.Should().Be("new");
        stored.Token.Should().NotBe(read.Token, "the write advances the token");
    }

    protected async Task StaleConflictsAsync(string table)
    {
        Assert.SkipWhen(_host is null, "database not configured");
        var read = await RowAsync(table);
        AssertNoErrors(await PostAsync($$"""mutation { {{table}}(update: { id: 1, title: "theirs", token: {{read.Token}} }) }"""));

        foreach (var title in new[] { """title: "mine", """, "" })
        {
            var reply = await PostAsync($$"""mutation { {{table}}(sync: { id: 1, {{title}}token: {{read.Token}} }) }""");

            reply.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("CONFLICT");
        }
        (await RowAsync(table)).Title.Should().Be("theirs");
    }

    protected async Task UnchangedAloneWritesNothingAsync(string table)
    {
        Assert.SkipWhen(_host is null, "database not configured");
        var read = await RowAsync(table);

        AssertNoErrors(await PostAsync($$"""mutation { {{table}}(sync: { id: 1, token: {{read.Token}} }) }"""));
        AssertNoErrors(await PostAsync($$"""mutation { {{table}}(sync: { id: 1, title: "old", token: {{read.Token}} }) }"""));

        (await RowAsync(table)).Should().Be(read);
    }

    /// <summary>The row as a client reads it. The token is its JSON text, which is also its GraphQL literal.</summary>
    protected async Task<(string? Title, string Token)> RowAsync(string table, int id = 1)
    {
        var reply = await PostAsync($$"""{ {{table}}(filter: { id: { _eq: {{id}} } }) { data { title token } } }""");
        AssertNoErrors(reply);
        var row = reply.GetProperty("data").GetProperty(table).GetProperty("data")[0];
        return (row.GetProperty("title").GetString(), row.GetProperty("token").GetRawText());
    }

    protected async Task<JsonElement> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    protected static void AssertNoErrors(JsonElement reply)
        => reply.TryGetProperty("errors", out _).Should().BeFalse(reply.GetRawText());
}

public sealed class SqliteTreeSyncConcurrencyTokenTests : TreeSyncConcurrencyTokenTestBase
{
    private readonly string _connectionString = $"Data Source=bifrost_sync_token_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;

    protected override BifrostDbProvider Provider => BifrostDbProvider.Sqlite;
    protected override string TimeType => "DATETIME";
    protected override string SeedTime => "2026-01-02T03:04:05.12";
    // The space is what SQLite's own datetime() and Microsoft.Data.Sqlite write, the zone what
    // BifrostQL itself wrote as a new token.
    protected override (string, string)[] TimeTokens =>
    [
        ("DATETIME", "2026-01-02T03:04:05.12"),
        ("DATETIME", "2026-01-02 03:04:05"),
        ("DATETIME", "2026-01-02 03:04:05.120"),
        ("TIMESTAMP", "2026-01-02 03:04:05.1234567+00:00"),
        ("DATETIME", "2026-01-02T03:04:05+00:00"),
    ];
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));

    protected override async Task<string?> CreateDatabaseAsync(string ddl)
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText = ddl;
        await cmd.ExecuteNonQueryAsync();
        return _connectionString;
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_keepAlive is not null) await _keepAlive.DisposeAsync();
    }
}

public abstract class ServerTreeSyncConcurrencyTokenTestBase : TreeSyncConcurrencyTokenTestBase
{
    private TestDatabase? _db;

    protected abstract TestEngine Engine { get; }

    protected override async Task<string?> CreateDatabaseAsync(string ddl)
    {
        if (!TestDatabases.IsConfigured(Engine)) return null;
        _db = await TestDatabases.CreateAsync(Engine, "sync_token");
        await _db.ExecuteAsync(ddl);
        return _db.ConnectionString;
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}

public sealed class PostgresTreeSyncConcurrencyTokenTests : ServerTreeSyncConcurrencyTokenTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override BifrostDbProvider Provider => BifrostDbProvider.PostgreSql;
    protected override string TimeType => "TIMESTAMPTZ";
    protected override (string, string)[] TimeTokens =>
        [("TIMESTAMPTZ", "2026-01-02 03:04:05.123456+02"), ("TIMESTAMP", "2026-01-02 03:04:05.123456"), ("TIMESTAMP(3)", "2026-01-02 03:04:05.123")];
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
}

public sealed class MySqlTreeSyncConcurrencyTokenTests : ServerTreeSyncConcurrencyTokenTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override BifrostDbProvider Provider => BifrostDbProvider.MySql;
    protected override string TimeType => "DATETIME(6)";
    protected override (string, string)[] TimeTokens =>
        [("DATETIME(6)", "2026-01-02 03:04:05.123456"), ("DATETIME", "2026-01-02 03:04:05"), ("TIMESTAMP(6)", "2026-01-02 03:04:05.123456")];
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
}

public sealed class SqlServerTreeSyncConcurrencyTokenTests : ServerTreeSyncConcurrencyTokenTestBase
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override BifrostDbProvider Provider => BifrostDbProvider.SqlServer;
    protected override string TimeType => "DATETIME2(3)";
    protected override (string, string)[] TimeTokens =>
    [
        ("DATETIME2(3)", "2026-01-02T03:04:05.123"), ("DATETIME2", "2026-01-02T03:04:05.1234567"),
        ("DATETIME", "2026-01-02T03:04:05.123"), ("DATETIMEOFFSET", "2026-01-02T03:04:05.1234567+02:00"),
    ];
    protected override void RegisterFactory() => DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

    protected override string ExtraDdl =>
        """
        CREATE TABLE versioned (id INT NOT NULL PRIMARY KEY, title VARCHAR(100) NOT NULL, token ROWVERSION NOT NULL);
        INSERT INTO versioned (id, title) VALUES (1, 'old');
        """;

    [Fact]
    public Task A_current_row_version_is_applied() => CurrentIsAppliedAsync("versioned");

    [Fact]
    public Task A_stale_row_version_answers_CONFLICT() => StaleConflictsAsync("versioned");

    [Fact]
    public Task An_unchanged_row_version_alone_writes_nothing() => UnchangedAloneWritesNothingAsync("versioned");

    /// <summary>A save may carry the row version too, and a new row leaves it to the database.</summary>
    [Theory]
    [InlineData("save")]
    [InlineData("sync")]
    public async Task A_new_row_leaves_the_row_version_to_the_database(string form)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));
        var read = await RowAsync("versioned");
        var insert = form == "save" ? "_op: insert, " : "";

        AssertNoErrors(await PostAsync($$"""mutation { versioned({{form}}: { {{insert}}id: 2, title: "new", token: {{read.Token}} }) }"""));

        (await RowAsync("versioned", 2)).Token.Should().NotBe(read.Token);
    }
}
