using BifrostQL.Core.Model;
using BifrostQL.Model;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The record label a foreign key shows (`_dbSchema.labelColumn`, picked by
/// <see cref="LookupTableDetector.DetectColumnRoles"/>) falls back to the first text column when no
/// column is named name/title/label. "Text column" has to mean every engine's spelling as its own
/// schema reader reports it: PostgreSQL reports VARCHAR as <c>character varying</c>, SQLite keeps
/// the declared <c>VARCHAR(100)</c>, MySQL has <c>tinytext</c>. Missing those, the UI labelled
/// Postgres orders by <c>customers.notes</c> instead of <c>full_name</c> (UI-005).
/// </summary>
public sealed class LabelColumnTypeNameTests
{
    private static async Task<string?> LabelOf(IDbConnFactory factory, string schema)
    {
        var model = await new DbModelLoader(factory, new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var table = model.GetTableFromDbName(schema, "people");
        return LookupTableDetector.DetectColumnRoles(table).LabelColumn;
    }

    private static async Task Exec(IDbConnFactory factory, string sql)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static string Ddl(string labelType, string notesType) =>
        $"CREATE TABLE people (id INT PRIMARY KEY, full_name {labelType} NULL, notes {notesType} NULL)";

    [SkippableTheory]
    [InlineData("VARCHAR(100)")]
    [InlineData("CHAR(20)")]
    public async Task Postgres_label_is_the_first_text_column_in_its_reported_spelling(string labelType)
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "label type names");
        var factory = new BifrostQL.Ngsql.PostgresDbConnFactory(db.ConnectionString);
        await Exec(factory, Ddl(labelType, "TEXT"));
        (await LabelOf(factory, "public")).Should().Be("full_name");
    }

    [SkippableTheory]
    [InlineData("VARCHAR(100)")]
    [InlineData("TINYTEXT")]
    public async Task MySql_label_is_the_first_text_column_in_its_reported_spelling(string labelType)
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "label type names");
        var factory = new BifrostQL.MySql.MySqlDbConnFactory(db.ConnectionString);
        // LONGTEXT notes: before the fix neither column counted, so the label was null.
        await Exec(factory, Ddl(labelType, "LONGTEXT"));
        var schema = await DatabaseName(factory);
        (await LabelOf(factory, schema)).Should().Be("full_name");
    }

    [SkippableTheory]
    [InlineData("NVARCHAR(100)")]
    [InlineData("VARCHAR(100)")]
    [InlineData("NCHAR(20)")]
    public async Task SqlServer_label_is_the_first_text_column_in_its_reported_spelling(string labelType)
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "label type names");
        var factory = new BifrostQL.SqlServer.SqlServerDbConnFactory(db.ConnectionString);
        await Exec(factory, Ddl(labelType, "NVARCHAR(MAX)"));
        (await LabelOf(factory, "dbo")).Should().Be("full_name");
    }

    [Theory]
    [InlineData("VARCHAR(100)")]
    [InlineData("NVARCHAR(50)")]
    [InlineData("CHARACTER VARYING(40)")]
    public async Task Sqlite_label_is_the_first_text_column_in_its_declared_spelling(string labelType)
    {
        var connectionString = $"Data Source=bifrost_label_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var factory = new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString);
        await Exec(factory, Ddl(labelType, "TEXT"));
        (await LabelOf(factory, "main")).Should().Be("full_name");
    }

    private static async Task<string> DatabaseName(IDbConnFactory factory)
    {
        await using var connection = factory.GetConnection();
        await connection.OpenAsync();
        return connection.Database;
    }
}
