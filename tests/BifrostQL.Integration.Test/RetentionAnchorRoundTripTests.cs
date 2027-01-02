using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A retention delete matches its row only while the anchor still holds the value the expiry
/// read returned (the read and the delete run in separate transactions, so a row touched in
/// between must survive). That makes the purge depend on every engine reading a temporal value
/// back in a form that compares EQUAL when bound as a parameter. A type whose round trip loses
/// or reshapes the value would leave every expired row in place, silently, so each dialect
/// sweeps one table per temporal anchor type it supports, with fractional seconds the type
/// either keeps or rounds.
/// </summary>
public abstract class RetentionAnchorRoundTripTestBase : IAsyncLifetime
{
    private const string EndpointPath = "/graphql";
    private static readonly DateTime Now = new(2050, 6, 1, 0, 0, 0, DateTimeKind.Utc);
    private const string Expired = "2000-01-02 03:04:05.1234567";
    private const string ExpiredDate = "2000-01-02";

    private bool _created;

    protected IDbConnFactory ConnFactory { get; private set; } = null!;

    protected abstract bool Available { get; }
    protected abstract string TableSchema { get; }
    protected abstract string KeyType { get; }

    /// <summary>The engine's temporal column types, each with the literal its rows are stamped with.</summary>
    protected abstract IReadOnlyList<(string Type, string Literal)> AnchorTypes { get; }

    /// <summary>Creates the scratch database and returns a factory for it.</summary>
    protected abstract Task<IDbConnFactory> CreateDatabaseAsync();
    protected abstract ValueTask DropDatabaseAsync();

    protected static string ExpiredTimestamp => Expired;
    protected static string ExpiredDay => ExpiredDate;

    public async ValueTask InitializeAsync()
    {
        if (!Available) return;
        _created = true;
        ConnFactory = await CreateDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_created) return;
        await DropDatabaseAsync();
    }

    [Fact]
    public async Task Ttl_ExpiresEveryRow_WhateverTheAnchorType()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var rules = new List<string>();
        for (var i = 0; i < AnchorTypes.Count; i++)
        {
            var (type, literal) = AnchorTypes[i];
            await ExecAsync($"CREATE TABLE ttl_{i} (id {KeyType} PRIMARY KEY, anchor {type} NOT NULL)");
            await ExecAsync($"INSERT INTO ttl_{i} (id, anchor) VALUES (1, '{literal}'), (2, '{literal}')");
            rules.Add($"{TableSchema}.ttl_{i} {{ ttl: 1d after anchor }}");
        }

        var outcome = await PurgeAsync(rules);

        for (var i = 0; i < AnchorTypes.Count; i++)
            (await CountAsync($"ttl_{i}")).Should().Be(0, $"both expired rows of the {AnchorTypes[i].Type} table are purged");
        outcome.RowsPurged.Should().Be(2 * AnchorTypes.Count);
    }

    [Fact]
    public async Task Retain_HardPurgesEveryRow_WhateverTheSoftDeleteColumnType()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var rules = new List<string>();
        for (var i = 0; i < AnchorTypes.Count; i++)
        {
            var (type, literal) = AnchorTypes[i];
            await ExecAsync($"CREATE TABLE retain_{i} (id {KeyType} PRIMARY KEY, deleted_at {type} NULL)");
            await ExecAsync($"INSERT INTO retain_{i} (id, deleted_at) VALUES (1, '{literal}'), (2, '{literal}')");
            rules.Add($"{TableSchema}.retain_{i} {{ soft-delete: deleted_at; soft-delete-hard-role: purger; retain: 30d }}");
        }

        var outcome = await PurgeAsync(rules);

        for (var i = 0; i < AnchorTypes.Count; i++)
            (await CountAsync($"retain_{i}")).Should().Be(0, $"both aged soft-deleted rows of the {AnchorTypes[i].Type} table are purged");
        outcome.RowsPurged.Should().Be(2 * AnchorTypes.Count);
    }

    [Fact]
    public async Task ClearAfter_ClearsEveryRow_WhateverTheAnchorType()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var rules = new List<string>();
        for (var i = 0; i < AnchorTypes.Count; i++)
        {
            var (type, literal) = AnchorTypes[i];
            await ExecAsync($"CREATE TABLE clear_{i} (id {KeyType} PRIMARY KEY, name VARCHAR(50) NOT NULL, age INT NULL, anchor {type} NOT NULL)");
            await ExecAsync($"INSERT INTO clear_{i} (id, name, age, anchor) VALUES (1, 'ann', 40, '{literal}'), (2, '', 50, '{literal}'), (3, '', NULL, '{literal}')");
            rules.Add($"{TableSchema}.clear_{i} {{ clear-columns: name, age; clear-after: 1d after anchor }}");
        }

        var outcome = await PurgeAsync(rules);

        for (var i = 0; i < AnchorTypes.Count; i++)
            (await CountAsync($"clear_{i} WHERE name = '' AND age IS NULL")).Should().Be(3, $"every row of the {AnchorTypes[i].Type} table stays and is cleared");
        outcome.RowsCleared.Should().Be(2 * AnchorTypes.Count, "the third row held nothing");
        outcome.RowsPurged.Should().Be(0);
    }

    protected async Task<RetentionPurgeOutcome> PurgeAsync(IReadOnlyList<string> rules)
    {
        var model = await new DbModelLoader(ConnFactory, new MetadataLoader(rules.ToArray())).LoadAsync();
        var pathCache = new PathCache<Inputs>();
        pathCache.AddLoader(EndpointPath, () => Task.FromResult(new Inputs(new Dictionary<string, object?>
        {
            ["model"] = model,
            ["dbSchema"] = DbSchema.FromModel(model),
            ["connFactory"] = ConnFactory,
        })));
        var reader = new QueryIntentExecutor(pathCache, new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = new IFilterTransformer[] { new SoftDeleteFilterTransformer() },
        }));
        var writer = new MutationIntentExecutor(pathCache, new MutationTransformersWrap
        {
            Transformers = new IMutationTransformer[] { new SoftDeleteMutationTransformer() },
        });
        var engine = new RetentionPurgeEngine(reader, writer, pathCache, clock: () => Now);
        return await engine.PurgeOnceAsync(model, ConnFactory, EndpointPath, CancellationToken.None);
    }

    protected async Task ExecAsync(string sql)
    {
        await using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    protected async Task<long> CountAsync(string table)
    {
        await using var conn = ConnFactory.GetConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}

public sealed class SqliteRetentionAnchorRoundTripTests : RetentionAnchorRoundTripTestBase
{
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string TableSchema => "main";
    protected override string KeyType => "INTEGER";

    protected override IReadOnlyList<(string Type, string Literal)> AnchorTypes => new[]
    {
        ("DATETIME", ExpiredTimestamp),
        ("TIMESTAMP", ExpiredTimestamp),
        ("DATE", ExpiredDay),
    };

    private readonly string _connectionString = $"Data Source=bifrost_ret_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _keepAlive = new SqliteConnection(_connectionString);
        await _keepAlive.OpenAsync();
        return new SqliteDbConnFactory(_connectionString);
    }

    protected override async ValueTask DropDatabaseAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }
}

public sealed class PostgresRetentionAnchorRoundTripTests : RetentionAnchorRoundTripTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.Postgres);
    protected override string TableSchema => "public";
    protected override string KeyType => "INT";

    protected override IReadOnlyList<(string Type, string Literal)> AnchorTypes => new[]
    {
        ("TIMESTAMP", ExpiredTimestamp),
        ("TIMESTAMP(0)", ExpiredTimestamp),
        ("TIMESTAMPTZ", ExpiredTimestamp + "+05:30"),
        ("DATE", ExpiredDay),
    };

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "ret_anchor");
        return new BifrostQL.Ngsql.PostgresDbConnFactory(_db.ConnectionString);
    }

    protected override async ValueTask DropDatabaseAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}

public sealed class MySqlRetentionAnchorRoundTripTests : RetentionAnchorRoundTripTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.MySql);
    protected override string TableSchema => _db!.Name;
    protected override string KeyType => "INT";

    protected override IReadOnlyList<(string Type, string Literal)> AnchorTypes => new[]
    {
        ("DATETIME", ExpiredTimestamp),
        ("DATETIME(6)", ExpiredTimestamp),
        ("TIMESTAMP(3)", ExpiredTimestamp),
        ("DATE", ExpiredDay),
    };

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "ret_anchor");
        return new BifrostQL.MySql.MySqlDbConnFactory(_db.ConnectionString);
    }

    protected override async ValueTask DropDatabaseAsync()
    {
        if (_db is null) return;
        await using (var pooled = new MySqlConnector.MySqlConnection(_db.ConnectionString))
            await MySqlConnector.MySqlConnection.ClearPoolAsync(pooled);
        await _db.DisposeAsync();
    }
}

public sealed class SqlServerRetentionAnchorRoundTripTests : RetentionAnchorRoundTripTestBase
{
    private TestDatabase? _db;

    protected override bool Available => TestDatabases.IsConfigured(TestEngine.SqlServer);
    protected override string TableSchema => "dbo";
    protected override string KeyType => "INT";

    protected override IReadOnlyList<(string Type, string Literal)> AnchorTypes => new[]
    {
        ("DATETIME", "2000-01-02 03:04:05.123"),
        ("SMALLDATETIME", "2000-01-02 03:04:05"),
        ("DATETIME2", ExpiredTimestamp),
        ("DATETIME2(0)", ExpiredTimestamp),
        ("DATETIMEOFFSET", ExpiredTimestamp + " +05:30"),
        ("DATE", ExpiredDay),
    };

    [Fact]
    public async Task ClearAfter_ClearsANullableTextColumn()
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync("CREATE TABLE letters (id INT PRIMARY KEY, body TEXT NULL, notes NTEXT NULL, anchor DATETIME2 NOT NULL)");
        await ExecAsync("INSERT INTO letters VALUES (1, 'Dear Ann', N'ann', '2000-01-02'), (2, NULL, N'ann', '2000-01-02'), (3, NULL, NULL, '2000-01-02')");

        var outcome = await PurgeAsync(["dbo.letters { clear-columns: body, notes; clear-after: 1d after anchor }"]);

        outcome.Should().BeEquivalentTo(new { RowsCleared = 2, RowsFailed = 0, SweepsFailed = 0 });
        (await CountAsync("letters WHERE body IS NULL AND notes IS NULL")).Should().Be(3);
    }

    [Theory]
    [InlineData("TEXT")]
    [InlineData("NTEXT")]
    public async Task ClearColumns_RefusesANotNullTextColumn(string type)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        await ExecAsync($"CREATE TABLE letters (id INT PRIMARY KEY, body {type} NOT NULL, anchor DATETIME2 NOT NULL)");
        await ExecAsync("INSERT INTO letters VALUES (1, 'Dear Ann', '2000-01-02')");

        var compare = () => ExecAsync("DELETE FROM letters WHERE body <> ''");
        await compare.Should().ThrowAsync<Microsoft.Data.SqlClient.SqlException>("control: the read for rows that hold a value could not run");

        var load = () => PurgeAsync(["dbo.letters { clear-columns: body; clear-after: 1d after anchor }"]);

        (await load.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("body").And.Contain("nvarchar(max)");
    }

    protected override async Task<IDbConnFactory> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "ret_anchor");
        return new BifrostQL.SqlServer.SqlServerDbConnFactory(_db.ConnectionString);
    }

    protected override async ValueTask DropDatabaseAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }
}
