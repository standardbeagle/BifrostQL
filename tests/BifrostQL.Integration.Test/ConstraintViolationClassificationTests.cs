using System.Data.Common;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// Real violations from every supported engine, classified by
/// <see cref="BifrostExecutionError.IsUniqueViolation"/> and
/// <see cref="BifrostExecutionError.FromDatabaseException"/>. A unique or primary-key violation is a
/// conflict; a foreign-key, not-null or check violation is not; and an error whose text merely
/// carries a uniqueness phrase (an echoed value, a trigger's own message) is not either.
///
/// <para>What the pinned drivers report, measured on the test containers:</para>
/// <list type="bullet">
/// <item>MySqlConnector: SqlState <c>23000</c> for duplicate key, foreign key and not-null alike;
/// only <c>Data["Server Error Code"]</c> = 1062 marks a duplicate key.</item>
/// <item>Npgsql: SqlState <c>23505</c>.</item>
/// <item>Microsoft.Data.SqlClient: no SqlState; <c>Data["HelpLink.EvtID"]</c> = 2627 (constraint) or
/// 2601 (unique index).</item>
/// <item>Microsoft.Data.Sqlite: no SqlState and nothing in <c>Data</c>; the extended code
/// (2067 unique, 1555 primary key) is only on <c>SqliteException.SqliteExtendedErrorCode</c>. A
/// trigger's RAISE text gets the same "SQLite Error 19: '...'" wrapper, so the text cannot tell
/// them apart.</item>
/// </list>
/// </summary>
public sealed class ConstraintViolationClassificationTests
{
    private static readonly string Suffix = Guid.NewGuid().ToString("N")[..8];
    private static readonly string Parent = $"uv_p_{Suffix}";
    private static readonly string Child = $"uv_c_{Suffix}";
    private static readonly string ForeignKeyName = $"fk_c_{Suffix}";

    private static string[] Ddl(string textType) =>
    [
        $"CREATE TABLE {Parent} (id INT PRIMARY KEY, code {textType} NOT NULL UNIQUE, n INT NOT NULL CONSTRAINT ck_n_{Suffix} CHECK (n >= 0), tag VARCHAR(20) NULL)",
        $"CREATE UNIQUE INDEX ux_{Suffix} ON {Parent} (tag)",
        $"CREATE TABLE {Child} (id INT PRIMARY KEY, p_id INT NOT NULL, CONSTRAINT {ForeignKeyName} FOREIGN KEY (p_id) REFERENCES {Parent}(id))",
        $"INSERT INTO {Parent} (id, code, n, tag) VALUES (1, 'a', 1, 't')",
    ];

    private static readonly string PrimaryKeyDuplicate = $"INSERT INTO {Parent} (id, code, n) VALUES (1, 'b', 1)";
    private static readonly string UniqueConstraintDuplicate = $"INSERT INTO {Parent} (id, code, n) VALUES (2, 'a', 1)";
    private static readonly string UniqueIndexDuplicate = $"INSERT INTO {Parent} (id, code, n, tag) VALUES (3, 'c', 1, 't')";
    private static readonly string ForeignKeyMissing = $"INSERT INTO {Child} (id, p_id) VALUES (1, 99)";
    private static readonly string NotNullMissing = $"INSERT INTO {Parent} (id, code, n) VALUES (4, NULL, 1)";
    private static readonly string CheckFailed = $"INSERT INTO {Parent} (id, code, n) VALUES (5, 'e', -1)";

    private static async Task<DbException> Fail(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var act = async () => await command.ExecuteNonQueryAsync();
        return (await act.Should().ThrowAsync<DbException>()).Which;
    }

    private static async Task Exec(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task WithSchema(DbConnection connection, string textType, Func<Task> body)
    {
        // Server engines run in the test's own database (TestDatabases), SQLite in memory, so
        // nothing here outlives the test or shows up in a catalog another test reads.
        await connection.OpenAsync();
        foreach (var statement in Ddl(textType))
            await Exec(connection, statement);
        await body();
    }

    private static async Task AssertKinds(DbConnection connection)
    {
        foreach (var sql in new[] { PrimaryKeyDuplicate, UniqueConstraintDuplicate, UniqueIndexDuplicate })
        {
            var error = await Fail(connection, sql);
            BifrostExecutionError.IsUniqueViolation(error).Should().BeTrue(sql);
            BifrostExecutionError.FromDatabaseException(error).ErrorCode.Should().Be(BifrostExecutionError.ConflictCode, sql);
        }

        foreach (var sql in new[] { ForeignKeyMissing, NotNullMissing, CheckFailed })
        {
            var error = await Fail(connection, sql);
            BifrostExecutionError.IsUniqueViolation(error).Should().BeFalse(sql);
            BifrostExecutionError.FromDatabaseException(error).ErrorCode.Should().NotBe(BifrostExecutionError.ConflictCode, sql);
        }
    }

    private const string Refusal = "This week is locked. Ask an administrator to unlock it.";
    private static readonly string CheckName = $"ck_n_{Suffix}";

    /// <summary>
    /// The engine's own check is <c>CHECK_VIOLATION</c> naming the constraint, with fixed text. An
    /// error the SQL raised answers in its own words only when its code is listed; otherwise it
    /// keeps the generic answer.
    /// </summary>
    private static async Task AssertCheckAndRaise(DbConnection connection, string raiseSql, string listedCode, string? raisedConstraint)
    {
        var check = BifrostExecutionError.FromDatabaseException(await Fail(connection, CheckFailed));
        check.ErrorCode.Should().Be(BifrostExecutionError.CheckViolationCode);
        check.ConstraintName.Should().Be(CheckName);
        check.Message.Should().Be("The change does not satisfy a rule the database checks.");
        check.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.Check);
        BifrostExecutionError.FromListedDatabaseError(check, new[] { "P0001", "45000", "51000", "1811", "1644" })
            .Should().BeNull("a check's code is not listed, so its engine text never reaches the client");

        var raised = await Fail(connection, raiseSql);
        var generic = BifrostExecutionError.FromDatabaseException(raised);
        generic.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
        generic.Message.Should().NotContain("locked");
        BifrostExecutionError.FromListedDatabaseError(generic, new[] { "23514", "99999" }).Should().BeNull();

        var passed = BifrostExecutionError.FromListedDatabaseError(generic, new[] { "23514", listedCode.ToLowerInvariant() });
        passed.Should().NotBeNull();
        passed!.ErrorCode.Should().Be(BifrostExecutionError.ValidationFailedCode);
        passed.Message.Should().Be(Refusal);
        passed.ConstraintName.Should().Be(raisedConstraint);
    }

    [SkippableFact]
    public async Task MySql_check_is_a_check_violation_and_a_listed_signal_passes_its_message()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "constraint kinds");
        await using var connection = new MySqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await Exec(connection, $"CREATE TRIGGER uv_t_{Suffix} BEFORE INSERT ON {Parent} FOR EACH ROW BEGIN IF NEW.id = 7 THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = '{Refusal}'; END IF; END");
            var insert = $"INSERT INTO {Parent} (id, code, n) VALUES (7, 'g', 1)";
            await AssertCheckAndRaise(connection, insert, "45000", null);
            // MySQL also reports SIGNAL as server error 1644; either code lists it.
            BifrostExecutionError.FromListedDatabaseError(await Fail(connection, insert), new[] { "1644" })!
                .Message.Should().Be(Refusal);
        });
    }

    [SkippableFact]
    public async Task Postgres_check_is_a_check_violation_and_a_listed_raise_passes_its_message_and_constraint()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "constraint kinds");
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await AssertCheckAndRaise(connection,
                $"DO $$ BEGIN RAISE EXCEPTION '{Refusal}' USING CONSTRAINT = 'week_lock', DETAIL = 'secret-detail'; END $$",
                "P0001", "week_lock");
        });
    }

    [SkippableFact]
    public async Task SqlServer_check_is_a_check_violation_and_a_listed_throw_passes_its_message()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "constraint kinds");
        await using var connection = new SqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await AssertCheckAndRaise(connection, $"THROW 51000, '{Refusal}', 1;", "51000", null);
        });
    }

    /// <summary>
    /// A foreign key refuses both ways: a row naming a parent that does not exist, and the delete
    /// of a parent a row still references. Each is <c>FOREIGN_KEY_VIOLATION</c> with the fixed
    /// message, never a conflict or a check; <paramref name="constraintNamed"/> says whether the
    /// engine's error names the constraint.
    /// </summary>
    private static async Task AssertForeignKey(DbConnection connection, bool constraintNamed)
    {
        await Exec(connection, $"INSERT INTO {Child} (id, p_id) VALUES (1, 1)");
        foreach (var sql in new[] { $"INSERT INTO {Child} (id, p_id) VALUES (2, 99)", $"DELETE FROM {Parent} WHERE id = 1" })
        {
            var error = BifrostExecutionError.FromDatabaseException(await Fail(connection, sql));
            error.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode, sql);
            error.Message.Should().Be(BifrostExecutionError.ForeignKeyViolationMessage, sql);
            error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.ForeignKey, sql);
            error.ConstraintName.Should().Be(constraintNamed ? ForeignKeyName : null, sql);
        }
    }

    [SkippableFact]
    public async Task SqlServer_foreign_key_is_a_foreign_key_violation_not_a_check()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "constraint kinds");
        await using var connection = new SqlConnection(db.ConnectionString);
        // Error 547 is shared with CHECK; the engine's FOREIGN KEY / REFERENCE wording decides.
        await WithSchema(connection, "VARCHAR(20)", () => AssertForeignKey(connection, constraintNamed: true));
    }

    /// <summary>
    /// A self-referencing key: SQL Server words its 547 <c>FOREIGN KEY SAME TABLE</c> on a write
    /// that names a missing row and <c>SAME TABLE REFERENCE</c> on a delete of a referenced one.
    /// Both are foreign-key refusals, not <c>DATABASE_ERROR</c>.
    /// </summary>
    [SkippableFact]
    public async Task SqlServer_self_referencing_foreign_key_is_a_foreign_key_violation()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "constraint kinds");
        await using var connection = new SqlConnection(db.ConnectionString);
        await connection.OpenAsync();
        var table = $"uv_self_{Suffix}";
        var key = $"fk_self_{Suffix}";
        await Exec(connection, $"CREATE TABLE {table} (id INT PRIMARY KEY, manager_id INT NULL, CONSTRAINT {key} FOREIGN KEY (manager_id) REFERENCES {table}(id))");
        await Exec(connection, $"INSERT INTO {table} (id, manager_id) VALUES (1, NULL), (2, 1)");
        foreach (var sql in new[] { $"INSERT INTO {table} (id, manager_id) VALUES (3, 99)", $"UPDATE {table} SET manager_id = 99 WHERE id = 2", $"DELETE FROM {table} WHERE id = 1" })
        {
            var error = BifrostExecutionError.FromDatabaseException(await Fail(connection, sql));
            error.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode, sql);
            error.Message.Should().Be(BifrostExecutionError.ForeignKeyViolationMessage, sql);
            error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.ForeignKey, sql);
            error.ConstraintName.Should().Be(key, sql);
        }
    }

    [SkippableFact]
    public async Task MySql_foreign_key_is_a_foreign_key_violation()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "constraint kinds");
        await using var connection = new MySqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", () => AssertForeignKey(connection, constraintNamed: true));
    }

    [SkippableFact]
    public async Task Postgres_foreign_key_is_a_foreign_key_violation()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "constraint kinds");
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", () => AssertForeignKey(connection, constraintNamed: true));
    }

    [Fact]
    public async Task Sqlite_foreign_key_is_a_foreign_key_violation()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await Exec(connection, "PRAGMA foreign_keys = ON");
        await WithSchema(connection, "TEXT", () => AssertForeignKey(connection, constraintNamed: false));
    }

    [Fact]
    public async Task Sqlite_check_is_a_check_violation_and_a_listed_trigger_raise_passes_its_message()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await Exec(connection, "PRAGMA foreign_keys = ON");
        await WithSchema(connection, "TEXT", async () =>
        {
            await Exec(connection, $"CREATE TRIGGER uv_r_{Suffix} BEFORE INSERT ON {Parent} WHEN NEW.id = 7 BEGIN SELECT RAISE(ABORT, '{Refusal}'); END");
            await AssertCheckAndRaise(connection, $"INSERT INTO {Parent} (id, code, n) VALUES (7, 'g', 1)", "1811", null);
        });
    }

    [SkippableFact]
    public async Task MySql_duplicate_key_is_a_conflict_and_a_value_echoing_the_phrase_is_not()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "constraint kinds");
        await using var connection = new MySqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await AssertKinds(connection);

            // Error 1366 echoes the rejected value: "Incorrect integer value: 'Duplicate entry' ...".
            var echo = await Fail(connection, $"INSERT INTO {Parent} (id, code, n) VALUES (6, 'f', 'Duplicate entry')");
            BifrostExecutionError.IsUniqueViolation(echo).Should().BeFalse("the phrase is the caller's value, not a duplicate key");
        });
    }

    [SkippableFact]
    public async Task Postgres_unique_violation_is_a_conflict_and_a_value_echoing_the_phrase_is_invalid()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.Postgres), TestDatabases.NotConfiguredReason(TestEngine.Postgres));
        await using var db = await TestDatabases.CreateAsync(TestEngine.Postgres, "constraint kinds");
        await using var connection = new NpgsqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await AssertKinds(connection);

            // 22P02 echoes the rejected value: invalid input syntax for type integer: "duplicate key".
            var echo = await Fail(connection, $"INSERT INTO {Parent} (id, code, n) VALUES (6, 'f', 'duplicate key')");
            BifrostExecutionError.IsUniqueViolation(echo).Should().BeFalse("the phrase is the caller's value, not a duplicate key");
            BifrostExecutionError.FromDatabaseException(echo).ErrorCode.Should().Be(BifrostExecutionError.InvalidValueCode);
        });
    }

    [SkippableFact]
    public async Task SqlServer_duplicate_key_is_a_conflict_and_a_value_echoing_the_phrase_is_not()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "constraint kinds");
        await using var connection = new SqlConnection(db.ConnectionString);
        await WithSchema(connection, "VARCHAR(20)", async () =>
        {
            await AssertKinds(connection);

            // Error 2628 echoes the value cut to the column width: "... Truncated value: 'duplicate key at the'".
            var echo = await Fail(connection, $"INSERT INTO {Parent} (id, code, n) VALUES (6, 'duplicate key at the front', 1)");
            BifrostExecutionError.IsUniqueViolation(echo).Should().BeFalse("the phrase is the caller's value, not a duplicate key");
        });
    }

    [Fact]
    public async Task Sqlite_unique_violation_is_a_conflict_and_a_trigger_message_with_the_phrase_is_not()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await Exec(connection, "PRAGMA foreign_keys = ON");
        await WithSchema(connection, "TEXT", async () =>
        {
            await AssertKinds(connection);

            // A trigger's RAISE text is the application's, reported as SQLITE_CONSTRAINT_TRIGGER.
            await Exec(connection, $"CREATE TRIGGER uv_t_{Suffix} BEFORE INSERT ON {Parent} WHEN NEW.id = 6 BEGIN SELECT RAISE(ABORT, 'UNIQUE constraint failed: by policy'); END");
            var echo = await Fail(connection, $"INSERT INTO {Parent} (id, code, n) VALUES (6, 'f', 1)");
            BifrostExecutionError.IsUniqueViolation(echo).Should().BeFalse("the phrase is a trigger's message, not the engine's unique check");
        });
    }
}
