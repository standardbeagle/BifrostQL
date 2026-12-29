using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using BifrostQL.UI.NativeBridge;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// H-04: the editor's "Copy DDL" (<c>get-table-ddl</c>) printed a sketch of the loaded model,
/// columns and the key only, with no defaults, indexes or foreign keys, and nothing saying so.
/// It now reads the table's definition from the engine's catalog, the same text the DBA pane's
/// table detail shows. Real host over a SQLite file: AddBifrostQL, an activated connection.
/// </summary>
public sealed class SchemaDdlBridgeTests : IAsyncLifetime
{
    static SchemaDdlBridgeTests()
    {
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("h04-ddl-").FullName;
    private readonly ConnectionState _state = new();
    private readonly Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> _kinds = new();
    private WebApplication _app = null!;

    private sealed class CapturingRegistry(Dictionary<string, Func<JsonElement, CancellationToken, Task<object?>>> kinds) : IBridgeRegistry
    {
        public void Register(string kind, Func<JsonElement, CancellationToken, Task<object?>> handler) => kinds[kind] = handler;
    }

    public async ValueTask InitializeAsync()
    {
        var connectionString = $"Data Source={Path.Combine(_dir, "shop.db")}";
        await using (var conn = new SqliteConnection(connectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE customer (id INTEGER PRIMARY KEY, name TEXT NOT NULL);" +
                "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customer(id), status TEXT NOT NULL DEFAULT 'new');" +
                "CREATE INDEX ix_orders_status ON orders (status);";
            await cmd.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();

        _state.VaultPath = Path.Combine(_dir, "vault.json");
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BifrostQL:DisableAuth"] = "true",
            ["BifrostQL:Path"] = "/graphql",
        });
        builder.Services.AddBifrostQL(options =>
        {
            _state.Options = options;
            options.BindConnectionString(connectionString)
                .BindConfiguration(builder.Configuration.GetSection("BifrostQL"));
        });
        _app = builder.Build();
        await _state.ActivateAsync(_app.Services, new ActiveConnection(connectionString, BifrostDbProvider.Sqlite), profileSchema: null, CancellationToken.None);
        new SchemaDdlBridgeHandler(_state, _app.Services, DbaServices.Create(_state)).Register(new CapturingRegistry(_kinds));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public async Task Copy_DDL_reads_the_catalog_with_the_default_foreign_key_and_index()
    {
        var result = await _kinds["get-table-ddl"](JsonSerializer.SerializeToElement(new { table = "main.orders" }), CancellationToken.None);
        var ddl = JsonSerializer.SerializeToElement(result, BridgeDispatcher.JsonOptions).GetProperty("ddl").GetString()!;

        ddl.Should().NotStartWith(SchemaDdlBridgeHandler.ModelSketchNote, "the catalog answered, so this is not the model sketch");
        ddl.Should().Contain("DEFAULT 'new'");
        ddl.Should().MatchRegex(@"REFERENCES\s+""?customer""?");
        ddl.Should().Contain("ix_orders_status");
    }
}
