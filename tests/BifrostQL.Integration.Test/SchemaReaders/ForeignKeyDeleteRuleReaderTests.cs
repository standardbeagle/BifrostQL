using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test.SchemaReaders;

/// <summary>
/// UI review R1-22: the delete confirm presented cascade, SET NULL and refuse as equally likely
/// for every linked table, though each foreign key's ON DELETE rule is in the catalog. Each
/// reader now reports it (<see cref="DbForeignKey.OnDelete"/>) in one spelling. One child table
/// per rule, so every rule binds on its own key, on each engine's live catalog.
/// </summary>
public sealed class ForeignKeyDeleteRuleReaderTests
{
    private static readonly Dictionary<string, string?> Expected = new()
    {
        ["fk_cascade"] = ForeignKeyDeleteRule.Cascade,
        ["fk_set_null"] = ForeignKeyDeleteRule.SetNull,
        ["fk_set_default"] = ForeignKeyDeleteRule.SetDefault,
        ["fk_no_action"] = ForeignKeyDeleteRule.NoAction,
    };

    private static string Ddl(string intType, bool restrict, Func<string, string> constraint) => $"""
        CREATE TABLE parents (id {intType} PRIMARY KEY);
        CREATE TABLE c_cascade (id {intType} PRIMARY KEY, parent_id {intType} NULL, {constraint("fk_cascade")} FOREIGN KEY (parent_id) REFERENCES parents (id) ON DELETE CASCADE);
        CREATE TABLE c_set_null (id {intType} PRIMARY KEY, parent_id {intType} NULL, {constraint("fk_set_null")} FOREIGN KEY (parent_id) REFERENCES parents (id) ON DELETE SET NULL);
        CREATE TABLE c_set_default (id {intType} PRIMARY KEY, parent_id {intType} NULL DEFAULT NULL, {constraint("fk_set_default")} FOREIGN KEY (parent_id) REFERENCES parents (id) ON DELETE SET DEFAULT);
        CREATE TABLE c_no_action (id {intType} PRIMARY KEY, parent_id {intType} NULL, {constraint("fk_no_action")} FOREIGN KEY (parent_id) REFERENCES parents (id));
        {(restrict ? $"CREATE TABLE c_restrict (id {intType} PRIMARY KEY, parent_id {intType} NULL, {constraint("fk_restrict")} FOREIGN KEY (parent_id) REFERENCES parents (id) ON DELETE RESTRICT);" : "")}
        """;

    private static void AssertRules(SchemaData data, bool restrict, Func<DbForeignKey, string> key)
    {
        var rules = data.ForeignKeys.Where(fk => fk.ParentTableName == "parents").ToDictionary(key, fk => fk.OnDelete);
        var expected = new Dictionary<string, string?>(Expected);
        if (restrict)
            expected["fk_restrict"] = ForeignKeyDeleteRule.Restrict;
        rules.Should().BeEquivalentTo(expected);
    }

    private static async Task ExecAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [SkippableFact]
    public async Task Postgres_reader_reports_each_delete_rule()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "fkrule");
        await using var conn = new NpgsqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        await ExecAsync(conn, Ddl("integer", restrict: true, name => $"CONSTRAINT {name}"));

        AssertRules(await new PostgresSchemaReader().ReadSchemaAsync(conn), restrict: true, fk => fk.ConstraintName);
    }

    [SkippableFact]
    public async Task SqlServer_reader_reports_each_delete_rule()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "fkrule");
        await using var conn = new SqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        // SQL Server has no ON DELETE RESTRICT (NO ACTION refuses the same way).
        await ExecAsync(conn, Ddl("INT", restrict: false, name => $"CONSTRAINT {name}"));

        AssertRules(await new SqlServerSchemaReader().ReadSchemaAsync(conn), restrict: false, fk => fk.ConstraintName);
    }

    [SkippableFact]
    public async Task MySql_reader_reports_each_delete_rule()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "fkrule");
        await using var conn = new MySqlConnection(db.ConnectionString);
        await conn.OpenAsync();
        // InnoDB refuses SET DEFAULT at CREATE, so MySQL covers the other four.
        foreach (var statement in Ddl("INT", restrict: true, name => $"CONSTRAINT {name}")
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                     .Where(s => !s.Contains("fk_set_default")))
            await ExecAsync(conn, statement);

        var rules = (await new MySqlSchemaReader().ReadSchemaAsync(conn)).ForeignKeys
            .Where(fk => fk.ParentTableName == "parents").ToDictionary(fk => fk.ConstraintName, fk => fk.OnDelete);
        rules.Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["fk_cascade"] = ForeignKeyDeleteRule.Cascade,
            ["fk_set_null"] = ForeignKeyDeleteRule.SetNull,
            ["fk_no_action"] = ForeignKeyDeleteRule.NoAction,
            ["fk_restrict"] = ForeignKeyDeleteRule.Restrict,
        });
    }

    [Fact]
    public async Task Sqlite_reader_reports_each_delete_rule()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bifrost-fkrule-{Guid.NewGuid():N}.db");
        try
        {
            await using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
            await conn.OpenAsync();
            // SQLite names its keys FK_<child>_<id>, so the child table identifies the rule.
            await ExecAsync(conn, Ddl("INTEGER", restrict: true, _ => string.Empty));

            var rules = (await new SqliteSchemaReader().ReadSchemaAsync(conn)).ForeignKeys
                .Where(fk => fk.ParentTableName == "parents").ToDictionary(fk => fk.ChildTableName, fk => fk.OnDelete);
            rules.Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["c_cascade"] = ForeignKeyDeleteRule.Cascade,
                ["c_set_null"] = ForeignKeyDeleteRule.SetNull,
                ["c_set_default"] = ForeignKeyDeleteRule.SetDefault,
                ["c_no_action"] = ForeignKeyDeleteRule.NoAction,
                ["c_restrict"] = ForeignKeyDeleteRule.Restrict,
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
