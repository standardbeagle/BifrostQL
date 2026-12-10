using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Model;
using FluentAssertions;

namespace BifrostQL.Integration.Test.SchemaLoading;

/// <summary>
/// What <c>_dbSchema</c> tells a client about each engine's binary columns, read through the
/// engine's real schema reader. The desktop grid leaves a large value (<c>isLargeValue</c>) out
/// of its page read and shows a content badge with an Expand into the image/file viewer; a short
/// binary value it reads and shows by size. SQL Server reports VARBINARY(MAX) by its bare name
/// <c>varbinary</c> with length -1, so the flag came out false and the grid printed the image's
/// base64 text in the cell with no way into the viewer (T-06, catalog.ProductMedia).
/// </summary>
public sealed class BinaryColumnSchemaTests
{
    private sealed record ColumnFacts(string DbType, bool IsLargeValue);

    private static async Task<Dictionary<string, ColumnFacts>> LoadAsync(IDbConnFactory factory, string ddl, string table)
    {
        await using (var connection = factory.GetConnection())
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = ddl;
            await command.ExecuteNonQueryAsync();
        }
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var result = await new MetaSchemaResolver(model).ResolveAsync(new SchemaContext());
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .First(t => string.Equals(t.GetProperty("dbName").GetString(), table, StringComparison.OrdinalIgnoreCase))
            .GetProperty("columns").EnumerateArray()
            .ToDictionary(
                c => c.GetProperty("dbName").GetString()!.ToLowerInvariant(),
                c => new ColumnFacts(c.GetProperty("dbType").GetString()!, c.GetProperty("isLargeValue").GetBoolean()));
    }

    [SkippableFact]
    public async Task SqlServer_max_and_legacy_binary_are_large_and_short_binary_is_not()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "binary columns");
        var columns = await LoadAsync(new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString),
            "CREATE TABLE media (id int PRIMARY KEY, content varbinary(max) NULL, legacy image NULL, " +
            "checksum varbinary(16) NULL, tag binary(8) NULL, notes nvarchar(max) NULL, title nvarchar(80) NULL)",
            "media");

        columns["content"].Should().Be(new ColumnFacts("varbinary(max)", true));
        columns["legacy"].Should().Be(new ColumnFacts("image", true));
        columns["checksum"].Should().Be(new ColumnFacts("varbinary", false));
        columns["tag"].Should().Be(new ColumnFacts("binary", false));
        columns["notes"].Should().Be(new ColumnFacts("nvarchar(max)", false));
        columns["title"].Should().Be(new ColumnFacts("nvarchar", false));
    }

    [SkippableFact]
    public async Task Postgres_bytea_is_large()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "binary columns");
        var columns = await LoadAsync(new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString),
            "CREATE TABLE media (id int PRIMARY KEY, content bytea NULL, title text NULL)", "media");

        columns["content"].Should().Be(new ColumnFacts("bytea", true));
        columns["title"].Should().Be(new ColumnFacts("text", false));
    }

    [SkippableFact]
    public async Task MySql_blob_family_is_large_and_short_binary_is_not()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "binary columns");
        var columns = await LoadAsync(new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString),
            "CREATE TABLE media (id int PRIMARY KEY, tiny TINYBLOB NULL, content BLOB NULL, medium MEDIUMBLOB NULL, " +
            "large LONGBLOB NULL, checksum VARBINARY(16) NULL, tag BINARY(8) NULL)", "media");

        columns["tiny"].IsLargeValue.Should().BeTrue();
        columns["content"].IsLargeValue.Should().BeTrue();
        columns["medium"].IsLargeValue.Should().BeTrue();
        columns["large"].Should().Be(new ColumnFacts("longblob", true));
        columns["checksum"].Should().Be(new ColumnFacts("varbinary", false));
        columns["tag"].Should().Be(new ColumnFacts("binary", false));
    }

    [Fact]
    public async Task Sqlite_blob_is_large()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-binary-{Guid.NewGuid():N}.db");
        try
        {
            var columns = await LoadAsync(new BifrostQL.Sqlite.SqliteDbConnFactory($"Data Source={path}"),
                "CREATE TABLE media (id INTEGER PRIMARY KEY, content BLOB NULL, checksum VARBINARY(16) NULL)", "media");

            columns["content"].Should().Be(new ColumnFacts("BLOB", true));
            columns["checksum"].Should().Be(new ColumnFacts("VARBINARY(16)", false));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>The resolver reads only the field name; an admin-free, empty user context.</summary>
    private sealed class SchemaContext : IBifrostFieldContext
    {
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext => new Dictionary<string, object?>();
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
