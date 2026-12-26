using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Recording;
using BifrostQL.Dba.Session;
using BifrostQL.TestDb;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace BifrostQL.Dba.Test;

/// <summary>
/// The standard DBA fixture every slice's integration tests use (spec 4, Step 0):
/// <c>customers</c>, <c>orders</c> (FK, ~20k rows) and <c>order_lines</c> (FK); the index cases
/// (an exact duplicate <c>ix_orders_customer</c>/<c>ix_orders_customer_dup</c>, the left-prefix
/// redundant pair <c>ix_orders_customer</c> under <c>ix_orders_customer_status</c>, the
/// include-overlap pair <c>ix_lines_order_qty</c>/<c>ix_lines_order_price</c>, and
/// <c>ix_customers_email</c>, written but never read); a GUID/random-keyed <c>fragmented</c> table
/// loaded row by row (SQL Server, MySQL); and <c>events</c>, range-partitioned three ways
/// (not SQLite). Server engines come from <see cref="TestDatabases.CreateAsync"/>; SQLite is a temp
/// file deleted on dispose.
/// </summary>
public sealed class DbaTestDb : IAsyncDisposable
{
    public static readonly IReadOnlyList<string> Tables = ["customers", "orders", "order_lines"];
    public const int OrderRows = 20_000;
    public const int CustomerRows = 500;

    private readonly TestDatabase? _server;
    private readonly string? _sqliteFile;

    private DbaTestDb(BifrostDbProvider engine, string connectionString, string name, TestDatabase? server, string? sqliteFile)
    {
        Engine = engine;
        ConnectionString = connectionString;
        Name = name;
        _server = server;
        _sqliteFile = sqliteFile;
    }

    public BifrostDbProvider Engine { get; }
    public string ConnectionString { get; }
    public string Name { get; }

    /// <summary>The engines a theory runs over; server engines need their BIFROST_TEST_* variable.</summary>
    public static IEnumerable<object[]> Engines() =>
        [[BifrostDbProvider.Sqlite], [BifrostDbProvider.SqlServer], [BifrostDbProvider.PostgreSql], [BifrostDbProvider.MySql]];

    public static bool IsConfigured(BifrostDbProvider engine) =>
        engine == BifrostDbProvider.Sqlite || TestDatabases.IsConfigured(ToTestEngine(engine));

    public static string NotConfiguredReason(BifrostDbProvider engine) =>
        TestDatabases.NotConfiguredReason(ToTestEngine(engine));

    public static async Task<DbaTestDb> CreateAsync(BifrostDbProvider engine, string purpose)
    {
        if (engine == BifrostDbProvider.Sqlite)
        {
            var file = Path.Combine(Path.GetTempPath(), $"bifrost-dba-{Guid.NewGuid():N}.db");
            var cs = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString;
            var lite = new DbaTestDb(engine, cs, Path.GetFileName(file), null, file);
            await lite.SeedAsync();
            return lite;
        }

        var server = await TestDatabases.CreateAsync(ToTestEngine(engine), purpose);
        var db = new DbaTestDb(engine, server.ConnectionString, server.Name, server, null);
        await db.SeedAsync();
        return db;
    }

    /// <summary>A session factory and an identity for this database, as the bridge builds them.</summary>
    public async Task<DbaSession> SessionAsync(int timeoutSeconds = 60, object? connectionKey = null)
    {
        var factory = new DbaSessionFactory(new DbaRecorderRegistry());
        return await factory.CreateAsync(connectionKey ?? this, ConnectionString, Engine, timeoutSeconds, false, CancellationToken.None);
    }

    public DbConnection CreateConnection() => Engine switch
    {
        BifrostDbProvider.Sqlite => new SqliteConnection(ConnectionString),
        _ => _server!.CreateConnection(),
    };

    public async Task ExecuteAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 300;
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Runs a seed over one connection. SQLite commits it once: by itself each statement opens the
    /// file, writes a journal and waits for the disk.
    /// </summary>
    public async Task ExecuteAllAsync(IEnumerable<string> statements)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        async Task RunAsync(string sql)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.CommandTimeout = 300;
            await cmd.ExecuteNonQueryAsync();
        }

        if (Engine == BifrostDbProvider.Sqlite)
            await RunAsync("BEGIN");
        foreach (var sql in statements)
            await RunAsync(sql);
        if (Engine == BifrostDbProvider.Sqlite)
            await RunAsync("COMMIT");
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var conn = CreateConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private Task SeedAsync() => ExecuteAllAsync(SeedSql(Engine));

    public async ValueTask DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
        if (_sqliteFile is not null)
        {
            SqliteConnection.ClearAllPools();
            foreach (var path in new[] { _sqliteFile, _sqliteFile + "-wal", _sqliteFile + "-shm" })
            {
                try { File.Delete(path); }
                catch (IOException) { /* a reader still holds it; the temp dir is swept by the OS */ }
            }
        }
    }

    private static TestEngine ToTestEngine(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer => TestEngine.SqlServer,
        BifrostDbProvider.PostgreSql => TestEngine.Postgres,
        BifrostDbProvider.MySql => TestEngine.MySql,
        _ => throw new ArgumentOutOfRangeException(nameof(engine), engine, "SQLite needs no server."),
    };

    /// <summary>The seed statements, one per command (test-authored text only).</summary>
    public static IReadOnlyList<string> SeedSql(BifrostDbProvider engine) => engine switch
    {
        BifrostDbProvider.SqlServer =>
        [
            "CREATE TABLE customers (id int IDENTITY PRIMARY KEY, name nvarchar(100) NOT NULL, email nvarchar(200) NULL, region nvarchar(20) NOT NULL)",
            "CREATE TABLE orders (id int IDENTITY PRIMARY KEY, customer_id int NOT NULL REFERENCES customers(id), status nvarchar(20) NOT NULL, total decimal(12,2) NOT NULL, created_at datetime2 NOT NULL)",
            "CREATE TABLE order_lines (id int IDENTITY PRIMARY KEY, order_id int NOT NULL REFERENCES orders(id), sku nvarchar(40) NOT NULL, qty int NOT NULL, price decimal(12,2) NOT NULL)",
            "CREATE INDEX ix_orders_customer ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_dup ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_status ON orders (customer_id, status)",
            "CREATE INDEX ix_lines_order_qty ON order_lines (order_id) INCLUDE (qty)",
            "CREATE INDEX ix_lines_order_price ON order_lines (order_id) INCLUDE (price)",
            "CREATE INDEX ix_customers_email ON customers (email)",
            "CREATE TABLE fragmented (id uniqueidentifier NOT NULL PRIMARY KEY DEFAULT NEWID(), payload char(200) NOT NULL)",
            "CREATE PARTITION FUNCTION pf_events (int) AS RANGE RIGHT FOR VALUES (1000, 2000)",
            "CREATE PARTITION SCHEME ps_events AS PARTITION pf_events ALL TO ([PRIMARY])",
            "CREATE TABLE events (id int NOT NULL, kind nvarchar(20) NOT NULL, CONSTRAINT pk_events PRIMARY KEY (id)) ON ps_events (id)",
            """
            WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO customers (name, email, region)
            SELECT CONCAT('Customer ', n), CONCAT('c', n, '@example.test'),
                   CASE n % 4 WHEN 0 THEN 'north' WHEN 1 THEN 'south' WHEN 2 THEN 'east' ELSE 'west' END
              FROM n WHERE n <= 500
            """,
            """
            WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO orders (customer_id, status, total, created_at)
            SELECT n % 500 + 1, CASE n % 3 WHEN 0 THEN 'open' WHEN 1 THEN 'paid' ELSE 'shipped' END, n % 1000 + 0.5, DATEADD(minute, -n, '2026-01-01')
              FROM n
            """,
            """
            WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO order_lines (order_id, sku, qty, price) SELECT n, CONCAT('SKU-', n % 200), n % 5 + 1, n % 90 + 0.99 FROM n
            """,
            """
            WITH n AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO events (id, kind) SELECT n, CASE n % 2 WHEN 0 THEN 'click' ELSE 'view' END FROM n
            """,
            // Row by row, so random keys split pages instead of arriving sorted.
            "DECLARE @i int = 0; WHILE @i < 5000 BEGIN INSERT INTO fragmented (payload) VALUES ('x'); SET @i += 1; END",
            "UPDATE STATISTICS customers; UPDATE STATISTICS orders; UPDATE STATISTICS order_lines",
        ],
        BifrostDbProvider.PostgreSql =>
        [
            "CREATE TABLE customers (id serial PRIMARY KEY, name text NOT NULL, email text NULL, region text NOT NULL)",
            "CREATE TABLE orders (id serial PRIMARY KEY, customer_id int NOT NULL REFERENCES customers(id), status text NOT NULL, total numeric(12,2) NOT NULL, created_at timestamp NOT NULL)",
            "CREATE TABLE order_lines (id serial PRIMARY KEY, order_id int NOT NULL REFERENCES orders(id), sku text NOT NULL, qty int NOT NULL, price numeric(12,2) NOT NULL)",
            "CREATE INDEX ix_orders_customer ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_dup ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_status ON orders (customer_id, status)",
            "CREATE INDEX ix_lines_order_qty ON order_lines (order_id) INCLUDE (qty)",
            "CREATE INDEX ix_lines_order_price ON order_lines (order_id) INCLUDE (price)",
            "CREATE INDEX ix_customers_email ON customers (email)",
            "CREATE TABLE events (id int NOT NULL, kind text NOT NULL, PRIMARY KEY (id)) PARTITION BY RANGE (id)",
            "CREATE TABLE events_p1 PARTITION OF events FOR VALUES FROM (MINVALUE) TO (1000)",
            "CREATE TABLE events_p2 PARTITION OF events FOR VALUES FROM (1000) TO (2000)",
            "CREATE TABLE events_p3 PARTITION OF events FOR VALUES FROM (2000) TO (MAXVALUE)",
            """
            INSERT INTO customers (name, email, region)
            SELECT 'Customer ' || n, 'c' || n || '@example.test', (ARRAY['north','south','east','west'])[n % 4 + 1]
              FROM generate_series(1, 500) n
            """,
            """
            INSERT INTO orders (customer_id, status, total, created_at)
            SELECT n % 500 + 1, (ARRAY['open','paid','shipped'])[n % 3 + 1], n % 1000 + 0.5, timestamp '2026-01-01' - n * interval '1 minute'
              FROM generate_series(1, 20000) n
            """,
            "INSERT INTO order_lines (order_id, sku, qty, price) SELECT n, 'SKU-' || (n % 200), n % 5 + 1, n % 90 + 0.99 FROM generate_series(1, 20000) n",
            "INSERT INTO events (id, kind) SELECT n, CASE WHEN n % 2 = 0 THEN 'click' ELSE 'view' END FROM generate_series(1, 3000) n",
            // The extension objects; querying them works only where the server preloads the library
            // (docker-compose.test.yml does; the probe tells the two apart).
            "CREATE EXTENSION IF NOT EXISTS pg_stat_statements",
            "ANALYZE",
        ],
        BifrostDbProvider.MySql =>
        [
            "CREATE TABLE customers (id int AUTO_INCREMENT PRIMARY KEY, name varchar(100) NOT NULL, email varchar(200) NULL, region varchar(20) NOT NULL)",
            "CREATE TABLE orders (id int AUTO_INCREMENT PRIMARY KEY, customer_id int NOT NULL, status varchar(20) NOT NULL, total decimal(12,2) NOT NULL, created_at datetime NOT NULL, CONSTRAINT fk_orders_customer FOREIGN KEY (customer_id) REFERENCES customers(id))",
            "CREATE TABLE order_lines (id int AUTO_INCREMENT PRIMARY KEY, order_id int NOT NULL, sku varchar(40) NOT NULL, qty int NOT NULL, price decimal(12,2) NOT NULL, CONSTRAINT fk_lines_order FOREIGN KEY (order_id) REFERENCES orders(id))",
            "CREATE INDEX ix_orders_customer ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_dup ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_status ON orders (customer_id, status)",
            // MySQL has no INCLUDE: the include-overlap pair is the same leading key with different tails.
            "CREATE INDEX ix_lines_order_qty ON order_lines (order_id, qty)",
            "CREATE INDEX ix_lines_order_price ON order_lines (order_id, price)",
            "CREATE INDEX ix_customers_email ON customers (email)",
            "CREATE TABLE fragmented (id char(32) NOT NULL PRIMARY KEY, payload char(200) NOT NULL)",
            "CREATE TABLE events (id int NOT NULL, kind varchar(20) NOT NULL, PRIMARY KEY (id)) PARTITION BY RANGE (id) (PARTITION p1 VALUES LESS THAN (1000), PARTITION p2 VALUES LESS THAN (2000), PARTITION p3 VALUES LESS THAN MAXVALUE)",
            """
            SET SESSION cte_max_recursion_depth = 30000;
            INSERT INTO customers (name, email, region)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 500)
            SELECT CONCAT('Customer ', n), CONCAT('c', n, '@example.test'), ELT(n % 4 + 1, 'north', 'south', 'east', 'west') FROM seq;
            INSERT INTO orders (customer_id, status, total, created_at)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 20000)
            SELECT n % 500 + 1, ELT(n % 3 + 1, 'open', 'paid', 'shipped'), n % 1000 + 0.5, TIMESTAMP '2026-01-01 00:00:00' - INTERVAL n MINUTE FROM seq;
            INSERT INTO order_lines (order_id, sku, qty, price)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 20000)
            SELECT n, CONCAT('SKU-', n % 200), n % 5 + 1, n % 90 + 0.99 FROM seq;
            INSERT INTO events (id, kind)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 3000)
            SELECT n, IF(n % 2 = 0, 'click', 'view') FROM seq;
            INSERT INTO fragmented (id, payload)
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 5000)
            SELECT MD5(CONCAT(n, RAND())), 'x' FROM seq
            """,
            "ANALYZE TABLE customers, orders, order_lines",
        ],
        _ =>
        [
            "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT NOT NULL, email TEXT NULL, region TEXT NOT NULL)",
            "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers(id), status TEXT NOT NULL, total NUMERIC NOT NULL, created_at TEXT NOT NULL)",
            "CREATE TABLE order_lines (id INTEGER PRIMARY KEY, order_id INTEGER NOT NULL REFERENCES orders(id), sku TEXT NOT NULL, qty INTEGER NOT NULL, price NUMERIC NOT NULL)",
            "CREATE INDEX ix_orders_customer ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_dup ON orders (customer_id)",
            "CREATE INDEX ix_orders_customer_status ON orders (customer_id, status)",
            "CREATE INDEX ix_lines_order_qty ON order_lines (order_id, qty)",
            "CREATE INDEX ix_lines_order_price ON order_lines (order_id, price)",
            "CREATE INDEX ix_customers_email ON customers (email)",
            """
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 500)
            INSERT INTO customers (name, email, region)
            SELECT 'Customer ' || n, 'c' || n || '@example.test', CASE n % 4 WHEN 0 THEN 'north' WHEN 1 THEN 'south' WHEN 2 THEN 'east' ELSE 'west' END FROM seq
            """,
            """
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 20000)
            INSERT INTO orders (customer_id, status, total, created_at)
            SELECT n % 500 + 1, CASE n % 3 WHEN 0 THEN 'open' WHEN 1 THEN 'paid' ELSE 'shipped' END, n % 1000 + 0.5, datetime('2026-01-01', '-' || n || ' minutes') FROM seq
            """,
            """
            WITH RECURSIVE seq (n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM seq WHERE n < 20000)
            INSERT INTO order_lines (order_id, sku, qty, price) SELECT n, 'SKU-' || (n % 200), n % 5 + 1, n % 90 + 0.99 FROM seq
            """,
            "ANALYZE",
        ],
    };
}
