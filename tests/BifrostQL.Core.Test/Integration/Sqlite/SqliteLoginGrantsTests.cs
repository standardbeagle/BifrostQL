using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// G-05: a login that cannot write was offered Add, Edit and Delete and learned otherwise only
/// on Save. The model load now reads what the connection may write, and <c>_dbSchema</c>
/// leaves the missing writes out of <c>allowedActions</c>. SQLite has no grants: a database
/// opened read-only, or with <c>PRAGMA query_only</c>, writes nothing.
/// </summary>
public sealed class SqliteLoginGrantsTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bifrost-grants-{Guid.NewGuid():N}.db");

    public SqliteLoginGrantsTests()
    {
        using var setup = new SqliteConnection($"Data Source={_path};Pooling=False");
        setup.Open();
        using var cmd = setup.CreateCommand();
        cmd.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT); CREATE TABLE tags (id INTEGER PRIMARY KEY, name TEXT);";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private static Task<IDbModel> LoadAsync(string connectionString) =>
        new DbModelLoader(new SqliteDbConnFactory(connectionString), new MetadataLoader(Array.Empty<string>())).LoadAsync();

    private static string?[] AllowedActions(IDbModel model, string table)
    {
        var result = new MetaSchemaResolver(model).ResolveAsync(new SchemaContext()).AsTask().GetAwaiter().GetResult();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        return doc.RootElement.EnumerateArray()
            .First(t => t.GetProperty("dbName").GetString() == table)
            .GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()).ToArray();
    }

    [Fact]
    public async Task A_writable_database_offers_every_write()
    {
        var model = await LoadAsync($"Data Source={_path};Pooling=False");

        model.Tables.Select(t => t.LoginGrants).Should().OnlyContain(g => g == TableWriteGrants.All);
        AllowedActions(model, "notes").Should().Equal("read", "create", "update", "delete");
    }

    [Fact]
    public async Task A_database_opened_read_only_offers_reads_only()
    {
        var model = await LoadAsync($"Data Source={_path};Mode=ReadOnly;Pooling=False");

        model.Tables.Select(t => t.DbName).Should().BeEquivalentTo("notes", "tags");
        model.Tables.Select(t => t.LoginGrants).Should().OnlyContain(g => g == TableWriteGrants.None);
        AllowedActions(model, "notes").Should().Equal("read");
        AllowedActions(model, "tags").Should().Equal("read");
    }

    [Fact]
    public async Task A_query_only_connection_offers_reads_only()
    {
        var factory = new QueryOnlyConnFactory($"Data Source={_path};Pooling=False");
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();

        model.Tables.Select(t => t.LoginGrants).Should().OnlyContain(g => g == TableWriteGrants.None);
        AllowedActions(model, "notes").Should().Equal("read");
    }

    [Fact]
    public async Task A_probe_the_engine_refuses_leaves_the_grants_unknown()
    {
        var factory = new FailingProbeConnFactory($"Data Source={_path};Pooling=False", closeFirst: false);
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();

        factory.Probed.Should().BeTrue();
        model.Tables.Select(t => t.LoginGrants).Should().OnlyContain(g => g == null);
        AllowedActions(model, "notes").Should().Equal("read", "create", "update", "delete");
    }

    [Fact]
    public async Task A_connection_that_dies_under_the_probe_fails_the_load()
    {
        // A KILL of the reading session (ReloadChaosEngineTests) lands here: publishing a model
        // read from a session the server ended would answer a failed reload with 200.
        var factory = new FailingProbeConnFactory($"Data Source={_path};Pooling=False", closeFirst: true);
        var load = () => new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();

        await load.Should().ThrowAsync<SqliteException>().WithMessage("*probe failed*");
        factory.Probed.Should().BeTrue();
    }

    /// <summary>A SQLite factory whose grant probe throws, optionally after closing its connection.</summary>
    private sealed class FailingProbeConnFactory : IDbConnFactory, ISchemaReader, ITableGrantReader
    {
        private readonly SqliteDbConnFactory _inner;
        private readonly bool _closeFirst;
        public bool Probed { get; private set; }
        public FailingProbeConnFactory(string connectionString, bool closeFirst)
        {
            _inner = new SqliteDbConnFactory(connectionString);
            _closeFirst = closeFirst;
        }
        public System.Data.Common.DbConnection GetConnection() => _inner.GetConnection();
        public BifrostQL.Core.QueryModel.ISqlDialect Dialect => _inner.Dialect;
        public ISchemaReader SchemaReader => this;
        public ITypeMapper TypeMapper => _inner.TypeMapper;
        public Task<SchemaData> ReadSchemaAsync(System.Data.Common.DbConnection connection) =>
            _inner.SchemaReader.ReadSchemaAsync(connection);
        public async Task<IReadOnlyList<DbTableGrant>> ReadTableGrantsAsync(System.Data.Common.DbConnection connection, IReadOnlyList<IDbTable> tables)
        {
            Probed = true;
            if (_closeFirst)
                await connection.CloseAsync();
            throw new SqliteException("probe failed", 1);
        }
    }

    /// <summary>A SQLite factory whose connections switch <c>query_only</c> on as they open.</summary>
    private sealed class QueryOnlyConnFactory : IDbConnFactory
    {
        private readonly SqliteDbConnFactory _inner;
        public QueryOnlyConnFactory(string connectionString) => _inner = new SqliteDbConnFactory(connectionString);
        public System.Data.Common.DbConnection GetConnection()
        {
            var connection = (SqliteConnection)_inner.GetConnection();
            connection.StateChange += (_, e) =>
            {
                if (e.CurrentState != System.Data.ConnectionState.Open) return;
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA query_only = ON";
                cmd.ExecuteNonQuery();
            };
            return connection;
        }
        public BifrostQL.Core.QueryModel.ISqlDialect Dialect => _inner.Dialect;
        public ISchemaReader SchemaReader => _inner.SchemaReader;
        public ITypeMapper TypeMapper => _inner.TypeMapper;
    }

    private sealed class SchemaContext : IBifrostFieldContext
    {
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext { get; } = new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public bool HasSubFields => true;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public IDictionary<string, object?> InputExtensions => new Dictionary<string, object?>();
        public CancellationToken CancellationToken => CancellationToken.None;
        public bool HasArgument(string name) => false;
        public T? GetArgument<T>(string name) => default;
    }
}
