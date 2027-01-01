using System.Data.Common;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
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
/// <c>_dbSchema.allowedActions</c> offered create, update and delete on every database view. What a
/// write to a view does is the engine's answer: an updatable view takes it, a view over a GROUP BY
/// does not, SQLite takes only what an INSTEAD OF trigger handles, and an update of an object with
/// no key changes nothing. Each fact here writes through GraphQL, looks at the database, and holds
/// the offered writes to the ones that took effect.
/// </summary>
public abstract class ViewAllowedActionsTests : IAsyncLifetime
{
    private IHost? _host;
    private HttpClient _client = null!;
    private string _connectionString = null!;

    protected abstract bool Configured { get; }
    protected abstract string Provider { get; }
    protected abstract Task<string> CreateDatabaseAsync();
    protected abstract DbConnection Connect(string connectionString);
    protected virtual ValueTask DropDatabaseAsync() => ValueTask.CompletedTask;

    /// <summary>Engine-specific objects beyond the shared table and views.</summary>
    protected virtual string[] ExtraStatements => Array.Empty<string>();

    public async ValueTask InitializeAsync()
    {
        if (!Configured) return;
        _connectionString = await CreateDatabaseAsync();
        await ExecuteAsync(new[]
        {
            "CREATE TABLE items (id INT PRIMARY KEY, name VARCHAR(20) NULL, qty INT NULL)",
            "CREATE TABLE loose (name VARCHAR(20) NULL, qty INT NULL)",
            "CREATE VIEW plain_view AS SELECT id, name, qty FROM items",
            "CREATE VIEW grouped_view AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name",
        }.Concat(ExtraStatements).ToArray());

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
        }).Build();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(_connectionString)
                    .BindProvider(Provider));
            });
            web.Configure(app => app.UseBifrostQL());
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
    [InlineData("plain_view")]
    [InlineData("grouped_view")]
    [InlineData("loose")]
    public Task The_offered_writes_are_the_writes_that_take_effect(string name) => AssertOfferedMatchesEffectAsync(name);

    protected async Task AssertOfferedMatchesEffectAsync(string name)
    {
        Assert.SkipUnless(Configured, $"{Provider} is not configured");
        var offered = await AllowedActionsAsync(name);
        var effective = new List<string> { "read" };
        var isView = name != "loose";
        var baseTable = isView ? "items" : "loose";
        var keyed = baseTable == "items";

        async Task ResetAsync() => await ExecuteAsync(
            $"DELETE FROM {baseTable}",
            keyed ? "INSERT INTO items (id, name, qty) VALUES (1, 'a', 1)" : "INSERT INTO loose (name, qty) VALUES ('a', 1)");

        async Task<string> StateAsync() => await ScalarAsync(
            $"SELECT COUNT(*) FROM {baseTable}") + "|" + await ScalarAsync($"SELECT COUNT(*) FROM {baseTable} WHERE name = 'a' AND qty = 1");

        // grouped_view's row is (name, count): the same three inputs fit every object here.
        var insert = name == "plain_view" ? "{ id: 2, name: \"b\", qty: 1 }" : "{ name: \"b\", qty: 1 }";
        var writes = new (string Action, string Argument)[]
        {
            ("create", $"insert: {insert}"),
            ("update", name == "plain_view" ? "update: { id: 1, name: \"z\" }" : "update: { name: \"z\" }"),
            ("delete", name == "plain_view" ? "delete: { id: 1 }" : "delete: { name: \"a\" }"),
        };
        foreach (var (action, argument) in writes)
        {
            await ResetAsync();
            var before = await StateAsync();
            using var reply = await PostAsync($"mutation {{ {name}({argument}) }}");
            if (await StateAsync() != before)
                effective.Add(action);
        }

        offered.Should().Equal(effective, name);
    }

    private async Task<string[]> AllowedActionsAsync(string name)
    {
        using var reply = await PostAsync($"{{ _dbSchema(graphQlName: \"{name}\") {{ allowedActions }} }}");
        return reply.RootElement.GetProperty("data").GetProperty("_dbSchema")[0].GetProperty("allowedActions")
            .EnumerateArray().Select(a => a.GetString()!).ToArray();
    }

    private async Task<JsonDocument> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task ExecuteAsync(params string[] statements)
    {
        await using var connection = Connect(_connectionString);
        await connection.OpenAsync();
        foreach (var sql in statements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = Connect(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)!;
    }
}

public abstract class ContainerViewAllowedActionsTests : ViewAllowedActionsTests
{
    private TestDatabase? _db;

    protected abstract TestEngine Engine { get; }
    protected override bool Configured => TestDatabases.IsConfigured(Engine);

    protected override async Task<string> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(Engine, "view writes");
        return _db.ConnectionString;
    }

    protected override DbConnection Connect(string connectionString) => _db!.CreateConnection();

    protected override async ValueTask DropDatabaseAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}

public sealed class SqlServerViewAllowedActionsTests : ContainerViewAllowedActionsTests
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override string Provider
    {
        get
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
            return "sqlserver";
        }
    }

    protected override string[] ExtraStatements => new[]
    {
        "CREATE VIEW triggered_view AS SELECT name, COUNT(*) AS qty FROM items GROUP BY name",
        "CREATE TRIGGER triggered_view_insert ON triggered_view INSTEAD OF INSERT AS INSERT INTO items (id, name, qty) SELECT 2, name, qty FROM inserted",
    };

    [Fact]
    public Task A_view_with_an_instead_of_trigger_offers_what_the_trigger_takes() => AssertOfferedMatchesEffectAsync("triggered_view");
}

public sealed class PostgresViewAllowedActionsTests : ContainerViewAllowedActionsTests
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override string Provider
    {
        get
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
            return "postgresql";
        }
    }
}

public sealed class MySqlViewAllowedActionsTests : ContainerViewAllowedActionsTests
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override string Provider
    {
        get
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
            return "mysql";
        }
    }
}

public sealed class SqliteViewAllowedActionsTests : ViewAllowedActionsTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bifrost-views-{Guid.NewGuid():N}.db");

    protected override bool Configured => true;
    protected override string Provider
    {
        get
        {
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            return "sqlite";
        }
    }

    protected override Task<string> CreateDatabaseAsync() => Task.FromResult($"Data Source={_path};Pooling=False");
    protected override DbConnection Connect(string connectionString) => new SqliteConnection(connectionString);

    protected override ValueTask DropDatabaseAsync()
    {
        File.Delete(_path);
        return ValueTask.CompletedTask;
    }

    protected override string[] ExtraStatements => new[]
    {
        "CREATE VIEW triggered_view AS SELECT name, qty FROM items",
        "CREATE TRIGGER triggered_view_insert INSTEAD OF INSERT ON triggered_view BEGIN INSERT INTO items (id, name, qty) VALUES (2, NEW.name, NEW.qty); END",
    };

    [Fact]
    public Task A_view_with_an_instead_of_trigger_offers_what_the_trigger_takes() => AssertOfferedMatchesEffectAsync("triggered_view");
}
