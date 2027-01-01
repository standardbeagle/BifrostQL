using System.Data.Common;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// A row may hold another spelling of a lookup value than the lookup table does: under a
/// case-insensitive collation the foreign key accepts <c>OPEN</c> for <c>open</c>, and SQL Server
/// ignores trailing spaces too. The database says they are the same value, so the row is read with
/// the member and found by it; it used to read null.
/// </summary>
public abstract class EnumCaseInsensitiveSpellingTests : FullIntegrationTestBase, IAsyncLifetime
{
    private TestDatabase? _db;

    protected abstract TestEngine Engine { get; }
    protected abstract IDbConnFactory Factory(string connectionString);

    protected virtual string TextType => "VARCHAR(20)";
    protected virtual string[] Preamble => Array.Empty<string>();

    /// <summary>The spellings stored in <c>orders</c> 1..n, each with the member it names.</summary>
    protected abstract (string Stored, string Member)[] Rows { get; }

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(Engine)) return;
        _db = await TestDatabases.CreateAsync(Engine, "enum spelling");
        await InitializeAsync(Factory(_db.ConnectionString), CreateAsync, SeedAsync, new[]
        {
            "*.status { enum: code }",
            // No foreign key: enum-ref alone names the lookup table.
            "*.notes.state { enum-ref: status }",
        });
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync();
        if (_db is not null) await _db.DisposeAsync();
    }

    private async Task CreateAsync(DbConnection connection)
    {
        await RunAsync(connection, Preamble);
        // The driver read its type list before the extension added citext.
        if (connection is Npgsql.NpgsqlConnection npgsql)
            await npgsql.ReloadTypesAsync();
        await RunAsync(connection,
            $"CREATE TABLE status (code {TextType} NOT NULL PRIMARY KEY)",
            "INSERT INTO status (code) VALUES ('open'), ('on-hold')",
            $"CREATE TABLE orders (id INT NOT NULL PRIMARY KEY, status {TextType} NOT NULL, FOREIGN KEY (status) REFERENCES status(code))",
            $"CREATE TABLE notes (id INT NOT NULL PRIMARY KEY, state {TextType} NOT NULL)",
            "INSERT INTO notes (id, state) VALUES (1, 'On-Hold')");
    }

    private async Task SeedAsync(DbConnection connection)
        => await RunAsync(connection, Rows
            .Select((row, i) => $"INSERT INTO orders (id, status) VALUES ({i + 1}, '{row.Stored}')")
            .ToArray());

    private static async Task RunAsync(DbConnection connection, params string[] statements)
    {
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Each_stored_spelling_reads_as_its_member()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));

        var rows = await DataAsync("query { orders(sort: [id_asc]) { data { status } } }", "orders");

        rows.Select(r => r.GetProperty("status").GetString()).Should().Equal(Rows.Select(r => r.Member));
    }

    [Theory]
    [InlineData("_eq: OPEN", "OPEN")]
    [InlineData("_eq: ON_HOLD", "ON_HOLD")]
    [InlineData("_in: [ON_HOLD]", "ON_HOLD")]
    [InlineData("_neq: OPEN", "ON_HOLD")]
    public async Task A_filter_by_member_finds_every_spelling_and_reads_it(string filter, string member)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));

        var rows = await DataAsync($"query {{ orders(filter: {{ status: {{ {filter} }} }}, sort: [id_asc]) {{ data {{ id status }} }} }}", "orders");

        rows.Select(r => (r.GetProperty("id").GetInt32(), r.GetProperty("status").GetString()!))
            .Should().Equal(Rows.Select((r, i) => (i + 1, r.Member)).Where(r => r.Member == member));
    }

    [Fact]
    public async Task A_column_named_by_enum_ref_reads_the_member_too()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(Engine), TestDatabases.NotConfiguredReason(Engine));

        var rows = await DataAsync("query { notes(filter: { state: { _eq: ON_HOLD } }) { data { state } } }", "notes");

        rows.Select(r => r.GetProperty("state").GetString()).Should().Equal("ON_HOLD");
    }

    private async Task<List<JsonElement>> DataAsync(string query, string field)
    {
        var result = await ExecuteQueryAsync(query);
        result.Errors.Should().BeNullOrEmpty();
        using var document = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        return document.RootElement.GetProperty("data").GetProperty(field).GetProperty("data")
            .EnumerateArray().Select(e => e.Clone()).ToList();
    }
}

public sealed class SqlServerEnumSpellingTests : EnumCaseInsensitiveSpellingTests
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override IDbConnFactory Factory(string connectionString) => new SqlServerDbConnFactory(connectionString);

    protected override (string Stored, string Member)[] Rows =>
        new[] { ("OPEN", "OPEN"), ("open", "OPEN"), ("On-Hold", "ON_HOLD"), ("open  ", "OPEN") };
}

public sealed class MySqlEnumSpellingTests : EnumCaseInsensitiveSpellingTests
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override IDbConnFactory Factory(string connectionString) => new MySqlDbConnFactory(connectionString);

    protected override (string Stored, string Member)[] Rows =>
        new[] { ("OPEN", "OPEN"), ("open", "OPEN"), ("On-Hold", "ON_HOLD") };
}

public sealed class PostgresCitextEnumSpellingTests : EnumCaseInsensitiveSpellingTests
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override IDbConnFactory Factory(string connectionString) => new PostgresDbConnFactory(connectionString);
    protected override string TextType => "citext";
    protected override string[] Preamble => new[] { "CREATE EXTENSION IF NOT EXISTS citext" };

    protected override (string Stored, string Member)[] Rows =>
        new[] { ("OPEN", "OPEN"), ("open", "OPEN"), ("On-Hold", "ON_HOLD") };
}

/// <summary>
/// A filter reached through a relationship names the same enum column, so its member is translated
/// to the stored value there too. SQLite compares text exactly, so a member left untranslated
/// finds nothing.
/// </summary>
public sealed class SqliteEnumRelationFilterTests : FullIntegrationTestBase, IAsyncLifetime
{
    private readonly string _connectionString = $"Data Source=bifrost_enum_link_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection? _keepAlive;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        await InitializeAsync(new SqliteDbConnFactory(_connectionString), async connection =>
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE status (code TEXT NOT NULL PRIMARY KEY);
                INSERT INTO status VALUES ('open'), ('on-hold');
                CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL REFERENCES status(code));
                CREATE TABLE lines (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL REFERENCES orders(id));
                INSERT INTO orders VALUES (1, 'open'), (2, 'on-hold');
                INSERT INTO lines VALUES (10, 1), (20, 2);
                """;
            await command.ExecuteNonQueryAsync();
        }, _ => Task.CompletedTask, new[] { "*.status { enum: code }" });
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync();
        if (_keepAlive is not null) await _keepAlive.DisposeAsync();
    }

    [Theory]
    [InlineData("_eq: ON_HOLD")]
    [InlineData("_in: [ON_HOLD]")]
    public async Task A_member_in_a_relationship_filter_is_translated(string filter)
    {
        var result = await ExecuteQueryAsync($"query {{ lines(filter: {{ orders: {{ status: {{ {filter} }} }} }}) {{ data {{ id }} }} }}");

        result.Errors.Should().BeNullOrEmpty();
        using var document = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
        document.RootElement.GetProperty("data").GetProperty("lines").GetProperty("data")
            .EnumerateArray().Select(e => e.GetProperty("id").GetInt32()).Should().Equal(20);
    }
}

/// <summary>The <c>where</c> of a filtered update names members as a read filter does.</summary>
public sealed class SqliteEnumFilteredUpdateTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bifrost-enum-update-{Guid.NewGuid():N}.db");
    private IHost _host = null!;

    private string ConnectionString => $"Data Source={_path};Pooling=False";

    public async ValueTask InitializeAsync()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        await ScalarAsync("""
            CREATE TABLE status (code TEXT NOT NULL PRIMARY KEY);
            INSERT INTO status VALUES ('open'), ('on-hold');
            CREATE TABLE orders (id INTEGER PRIMARY KEY, status TEXT NOT NULL REFERENCES status(code), note TEXT NULL);
            INSERT INTO orders (id, status) VALUES (1, 'open'), (2, 'on-hold');
            """);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = "*.status { enum: code }",
            ["Bifrost:Metadata:1"] = "*.orders { filtered-update: enabled }",
        }).Build();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(ConnectionString)
                    .BindProvider("sqlite"));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        File.Delete(_path);
    }

    [Fact]
    public async Task A_member_in_the_where_of_a_filtered_update_is_translated()
    {
        using var client = _host.GetTestClient();
        using var content = new StringContent(JsonSerializer.Serialize(new
        {
            query = "mutation { orders(updateWhere: { set: { note: \"seen\" }, where: { status: { _eq: ON_HOLD } } }) }",
        }), Encoding.UTF8, "application/json");

        using var response = await client.PostAsync("/graphql", content);

        (await response.Content.ReadAsStringAsync()).Should().NotContain("\"errors\"");
        (await ScalarAsync("SELECT group_concat(id) FROM orders WHERE note = 'seen'")).Should().Be("2");
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
