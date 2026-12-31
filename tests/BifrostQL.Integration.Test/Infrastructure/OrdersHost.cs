using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// One GraphQL server over an orders database with the same rows on every engine, for a fact that
/// must hold on all of them. Order 1 has lines 1 and 2, order 2 lines 3 and 4, order 0 line 0; notes and
/// shipments hang under lines, a composite-key bin holds slots, and <c>guarded_lines</c> hides rows by
/// tenant, row scope and soft delete.
/// </summary>
public sealed class OrdersHost : IAsyncDisposable
{
    private static readonly string[] Tables =
        { "orders", "order_items", "item_notes", "shipments", "allocations", "bins", "slots", "guarded_lines", "guarded_notes" };

    private readonly TestDatabase? _database;
    private readonly string? _sqliteFile;
    private readonly string _connectionString;
    private readonly IHost _host;
    private readonly HttpClient _client;

    private OrdersHost(TestDatabase? database, string? sqliteFile, string connectionString, IHost host)
    {
        (_database, _sqliteFile, _connectionString, _host) = (database, sqliteFile, connectionString, host);
        _client = host.GetTestClient();
    }

    public string DatabaseName => _database?.Name ?? "main";

    /// <summary>Starts the server; <paramref name="engine"/> null is SQLite.</summary>
    public static async Task<OrdersHost> StartAsync(TestEngine? engine, string purpose)
    {
        var database = engine is { } server ? await TestDatabases.CreateAsync(server, purpose) : null;
        var file = database is null ? Path.Combine(Path.GetTempPath(), $"orders-{Guid.NewGuid():N}.db") : null;
        var connectionString = database?.ConnectionString ?? $"Data Source={file};Foreign Keys=True";

        await using (var connection = Open(database, connectionString))
        {
            await connection.OpenAsync();
            foreach (var statement in Ddl(engine).Concat(Rows(engine)))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = statement;
                await command.ExecuteNonQueryAsync();
            }
        }

        var schema = engine switch
        {
            TestEngine.SqlServer => "dbo",
            TestEngine.Postgres => "public",
            TestEngine.MySql => database!.Name,
            _ => "main",
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] =
                $"{schema}.guarded_lines {{ tenant-filter: tenant_id; soft-delete: deleted_at; concurrency-token: version; " +
                "policy-actions: read,create,update[writer],delete[writer]; policy-row-scope: owner_id = {user_id}; " +
                "state-column: status; initial-state: open; states: open,closed; transitions: open->closed }",
        }).Build();

        DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(options => options
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(connectionString)
                    .BindProvider(engine switch
                    {
                        TestEngine.SqlServer => "sqlserver",
                        TestEngine.Postgres => "postgres",
                        TestEngine.MySql => "mysql",
                        _ => "sqlite",
                    }));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "ann"), new(LocalAuthClaims.Tenant, "a") };
                    foreach (var role in context.Request.Headers["X-Test-Role"])
                        claims.Add(new Claim(ClaimTypes.Role, role!));
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        return new OrdersHost(database, file, connectionString, host);
    }

    /// <summary>The raw answer to <paramref name="mutation"/>, asked by ann of tenant a.</summary>
    public async Task<string> AnswerAsync(string mutation, string role = "writer")
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { query = $"mutation {{ {mutation} }}" }), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Test-Role", role);
        using var response = await _client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    /// <summary>Every row of every table, as text.</summary>
    public async Task<string> StoredAsync()
    {
        var text = new StringBuilder();
        foreach (var table in Tables)
            text.Append(table).Append(": ").AppendLine(string.Join("; ", await RowsAsync($"SELECT * FROM {table} ORDER BY 1, 2, 3")));
        return text.ToString();
    }

    /// <summary>The rows <paramref name="sql"/> reads past the server, each as comma-separated text.</summary>
    public async Task<List<string>> RowsAsync(string sql)
    {
        await using var connection = Open(_database, _connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount)
                .Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        return rows;
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _host.StopAsync();
        _host.Dispose();
        if (_database is not null)
            await _database.DisposeAsync();
        if (_sqliteFile is null)
            return;
        SqliteConnection.ClearAllPools();
        File.Delete(_sqliteFile);
    }

    private static DbConnection Open(TestDatabase? database, string connectionString)
        => database?.CreateConnection() ?? new SqliteConnection(connectionString);

    private static IEnumerable<string> Ddl(TestEngine? engine)
    {
        var id = engine switch
        {
            TestEngine.SqlServer => "INT IDENTITY(1,1) PRIMARY KEY",
            TestEngine.Postgres => "INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY",
            TestEngine.MySql => "INT AUTO_INCREMENT PRIMARY KEY",
            _ => "INTEGER PRIMARY KEY",
        };
        var time = engine switch
        {
            TestEngine.SqlServer => "DATETIMEOFFSET",
            TestEngine.Postgres => "TIMESTAMPTZ",
            TestEngine.MySql => "DATETIME",
            _ => "TEXT",
        };
        yield return $"CREATE TABLE orders (id {id}, customer_id INT NOT NULL, region VARCHAR(20) NOT NULL, status VARCHAR(20) NOT NULL, code VARCHAR(20) NOT NULL, CONSTRAINT uq_orders_code UNIQUE (code))";
        yield return $"CREATE TABLE order_items (id {id}, order_id INT NOT NULL, product_id INT NOT NULL, quantity INT NOT NULL, CONSTRAINT fk_items_orders FOREIGN KEY (order_id) REFERENCES orders(id))";
        yield return $"CREATE TABLE item_notes (id {id}, item_id INT NOT NULL, body VARCHAR(50) NOT NULL, CONSTRAINT fk_notes_items FOREIGN KEY (item_id) REFERENCES order_items(id) ON DELETE CASCADE)";
        // Sent after the lines when an order is saved, and taken along by the delete of its line.
        yield return $"CREATE TABLE shipments (id {id}, order_id INT NOT NULL, item_id INT NOT NULL, carrier VARCHAR(20) NOT NULL, " +
                     "CONSTRAINT fk_shipments_orders FOREIGN KEY (order_id) REFERENCES orders(id), CONSTRAINT fk_shipments_items FOREIGN KEY (item_id) REFERENCES order_items(id) ON DELETE CASCADE)";
        // Linked by the order's unique code, not by its key.
        yield return $"CREATE TABLE allocations (id {id}, order_code VARCHAR(20) NOT NULL, amount INT NOT NULL, CONSTRAINT fk_allocations_orders FOREIGN KEY (order_code) REFERENCES orders(code))";
        yield return "CREATE TABLE bins (site VARCHAR(10) NOT NULL, bin INT NOT NULL, label VARCHAR(20) NOT NULL, PRIMARY KEY (site, bin))";
        yield return "CREATE TABLE slots (site VARCHAR(10) NOT NULL, bin INT NOT NULL, slot INT NOT NULL, quantity INT NOT NULL, PRIMARY KEY (site, bin, slot), CONSTRAINT fk_slots_bins FOREIGN KEY (site, bin) REFERENCES bins(site, bin))";
        yield return $"CREATE TABLE guarded_lines (id {id}, order_id INT NOT NULL, tenant_id VARCHAR(10) NOT NULL, owner_id VARCHAR(10) NOT NULL, quantity INT NOT NULL, status VARCHAR(10) NOT NULL, version INT NOT NULL, deleted_at {time} NULL, CONSTRAINT fk_guarded_orders FOREIGN KEY (order_id) REFERENCES orders(id))";
        yield return $"CREATE TABLE guarded_notes (id {id}, line_id INT NOT NULL, body VARCHAR(50) NOT NULL, CONSTRAINT fk_gnotes_lines FOREIGN KEY (line_id) REFERENCES guarded_lines(id))";
    }

    private static IEnumerable<string> Rows(TestEngine? engine)
    {
        if (engine == TestEngine.MySql)
            yield return "SET SESSION sql_mode = CONCAT(@@sql_mode, ',NO_AUTO_VALUE_ON_ZERO')";
        yield return Insert("orders", "id, customer_id, region, status, code",
            "(1, 7, 'north', 'open', 'A'), (2, 8, 'south', 'open', 'B'), (0, 9, 'west', 'open', 'Z')");
        yield return Insert("order_items", "id, order_id, product_id, quantity",
            "(1, 1, 10, 1), (2, 1, 11, 2), (3, 2, 12, 3), (4, 2, 13, 4), (0, 0, 14, 5)");
        yield return Insert("item_notes", "id, item_id, body", "(1, 1, 'n1'), (2, 1, 'n2'), (3, 3, 'n3'), (4, 2, 'n4')");
        yield return Insert("shipments", "id, order_id, item_id, carrier", "(1, 1, 1, 'ups'), (2, 1, 2, 'dhl'), (3, 2, 3, 'ups')");
        yield return Insert("allocations", "id, order_code, amount", "(1, 'A', 5), (2, 'A', 6), (3, 'B', 7)");
        yield return "INSERT INTO bins VALUES ('us', 1, 'one'), ('us', 0, 'zero'), ('eu', 1, 'three')";
        yield return "INSERT INTO slots VALUES ('us', 1, 1, 10), ('us', 1, 0, 11), ('us', 0, 1, 12), ('eu', 1, 1, 13), ('eu', 1, 2, 14)";
        // 1 and 2 are ann's; 3 is under order 2; 4 another tenant's; 5 another owner's; 6 deleted.
        yield return Insert("guarded_lines", "id, order_id, tenant_id, owner_id, quantity, status, version, deleted_at",
            "(1, 1, 'a', 'ann', 1, 'open', 1, NULL), (2, 1, 'a', 'ann', 2, 'open', 1, NULL), (3, 2, 'a', 'ann', 3, 'open', 1, NULL), " +
            "(4, 1, 'b', 'ann', 4, 'open', 1, NULL), (5, 1, 'a', 'bob', 5, 'open', 1, NULL), (6, 1, 'a', 'ann', 6, 'open', 1, '2026-01-01')");

        string Insert(string table, string columns, string values) => engine switch
        {
            TestEngine.SqlServer => $"SET IDENTITY_INSERT {table} ON; INSERT INTO {table} ({columns}) VALUES {values}; SET IDENTITY_INSERT {table} OFF",
            TestEngine.Postgres => $"INSERT INTO {table} ({columns}) OVERRIDING SYSTEM VALUE VALUES {values}; ALTER TABLE {table} ALTER COLUMN id RESTART WITH 100",
            _ => $"INSERT INTO {table} ({columns}) VALUES {values}",
        };
    }
}
