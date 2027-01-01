using System;
using System.Data.Common;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// Pins the redaction seam <see cref="BifrostExecutionError.FromDatabaseException"/>
/// and its conflict check <see cref="BifrostExecutionError.IsUniqueViolation"/>, which reads
/// each driver's duplicate-key code and never the message: drivers echo the caller's values,
/// so any phrase test misclassifies an unrelated failure as a 409-class conflict. The real
/// engines are pinned by <c>ConstraintViolationClassificationTests</c>.
/// </summary>
public class FromDatabaseExceptionTests
{
    private sealed class FakeDbException : DbException
    {
        private readonly string? _sqlState;

        public FakeDbException(string message, string? sqlState = null, Exception? inner = null)
            : base(message, inner) => _sqlState = sqlState;

        public override string? SqlState => _sqlState;
    }

    [Theory]
    [InlineData("22P02")] // invalid_text_representation: "not-a-uuid" for a uuid, "x" for an int
    [InlineData("22007")] // invalid_datetime_format
    [InlineData("22008")] // datetime_field_overflow
    [InlineData("22003")] // numeric_value_out_of_range
    public void FromDatabaseException_ReadsABadValue_AsTheCallersMistake(string sqlState)
    {
        var driverText = $"{sqlState}: invalid input syntax for type uuid: \"secret-value\"";

        var error = BifrostExecutionError.FromDatabaseException(
            new InvalidOperationException("wrapper", new FakeDbException(driverText, sqlState)));

        error.ErrorCode.Should().Be(BifrostExecutionError.InvalidValueCode);
        error.Message.Should().NotContain("secret-value").And.NotContain(sqlState);
    }

    /// <summary>
    /// SQL Server reports no SQLSTATE and MySQL files some of these under a general one, so both are
    /// read from the server's error number.
    /// </summary>
    [Theory]
    [InlineData("HelpLink.EvtID", "220")] // overflow for tinyint or smallint
    [InlineData("HelpLink.EvtID", "232")] // overflow, a float value
    [InlineData("HelpLink.EvtID", "235")] // text to money
    [InlineData("HelpLink.EvtID", "241")] // text to a date or time
    [InlineData("HelpLink.EvtID", "242")] // date out of range for datetime
    [InlineData("HelpLink.EvtID", "244")] // text overflows tinyint or smallint
    [InlineData("HelpLink.EvtID", "245")] // text to int
    [InlineData("HelpLink.EvtID", "248")] // text overflows int
    [InlineData("HelpLink.EvtID", "295")] // text to smalldatetime
    [InlineData("HelpLink.EvtID", "8114")] // text to numeric, float or bigint
    [InlineData("HelpLink.EvtID", "8115")] // arithmetic overflow
    [InlineData("HelpLink.EvtID", "8169")] // text to uniqueidentifier
    [InlineData("Server Error Code", 1366)] // MySQL: incorrect value for a column
    [InlineData("Server Error Code", 1525)] // MySQL: incorrect DATE or DATETIME in a comparison
    public void FromDatabaseException_ReadsABadValue_FromTheServersErrorNumber(string key, object number)
    {
        var driver = new FakeDbException("Conversion failed when converting the nvarchar value 'secret-value' to data type int.", "HY000");
        driver.Data[key] = number;

        var error = BifrostExecutionError.FromDatabaseException(new InvalidOperationException("wrapper", driver));

        error.ErrorCode.Should().Be(BifrostExecutionError.InvalidValueCode);
        error.Message.Should().NotContain("secret-value").And.NotContain("Conversion failed");
    }

    /// <summary>One engine's number says nothing about another's, and a fault that is not the value's stays one.</summary>
    [Theory]
    [InlineData("Server Error Code", 245)]
    [InlineData("HelpLink.EvtID", "1366")]
    [InlineData("HelpLink.EvtID", "208")] // no such table
    [InlineData("HelpLink.EvtID", "8152")] // a write's text is too long: the column's type can read it
    public void FromDatabaseException_KeepsOtherErrorNumbers_AsADatabaseError(string key, object number)
    {
        var driver = new FakeDbException("failed", "HY000");
        driver.Data[key] = number;

        BifrostExecutionError.FromDatabaseException(driver).ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    [Theory]
    [InlineData("HelpLink.EvtID", "7601")] // SQL Server: CONTAINS on a table that is not full-text indexed
    [InlineData("Server Error Code", 1191)] // MySQL: no FULLTEXT index matching the column list
    public void FromDatabaseException_SaysAMissingFullTextIndexIsMissing(string key, object number)
    {
        var driver = new FakeDbException("table 'secret_table' is not full-text indexed", "HY000");
        driver.Data[key] = number;

        var error = BifrostExecutionError.FromDatabaseException(driver);

        error.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
        error.Message.Should().Be(
            "The database has no full-text index on the columns this search reads. An operator has to create one.");
    }

    [Theory]
    [InlineData("23505", DatabaseConstraintKind.Unique)]
    [InlineData("23503", DatabaseConstraintKind.ForeignKey)]
    [InlineData("23P01", DatabaseConstraintKind.Exclusion)]
    [InlineData("23514", DatabaseConstraintKind.Check)]
    public void FromDatabaseException_RecordsTheViolation_ForAHostMapper(string sqlState, DatabaseConstraintKind kind)
    {
        var driver = new FakeDbException($"{sqlState}: violates rule Key (email)=(secret@x.io)", sqlState);
        driver.Data["ConstraintName"] = "orders_rule";
        driver.Data["SchemaName"] = "sales";
        driver.Data["TableName"] = "orders";

        var error = BifrostExecutionError.FromDatabaseException(new InvalidOperationException("wrapper", driver));

        error.ConstraintViolation.Should().Be(new DatabaseConstraintViolation(kind, "orders_rule", "sales", "orders"));
    }

    [Theory]
    [InlineData("42883")]
    [InlineData("57014")]
    [InlineData(null)]
    public void FromDatabaseException_RecordsNoViolation_ForOtherFailures(string? sqlState)
    {
        BifrostExecutionError.FromDatabaseException(new FakeDbException("failed", sqlState))
            .ConstraintViolation.Should().BeNull();
    }

    public static TheoryData<Exception> DeadlockVictims()
    {
        // PostgreSQL deadlock_detected, wrapped as a caller sees it.
        var postgres = new InvalidOperationException("wrapper",
            new FakeDbException("40P01: deadlock detected. Process 7 waits for ShareLock on transaction 9 (relation estimate_lines)", "40P01"));
        // SQL Server error 1205: no SqlState, the number in Data.
        var sqlServer = new FakeDbException("Transaction (Process ID 61) was deadlocked on lock resources ... (relation estimates)");
        sqlServer.Data["HelpLink.EvtID"] = "1205";
        // MySQL error 1213 ER_LOCK_DEADLOCK, SqlState 40001.
        var mySql = new FakeDbException("Deadlock found when trying to get lock; try restarting transaction", "40001");
        mySql.Data["Server Error Code"] = 1213;
        return new() { postgres, sqlServer, mySql };
    }

    [Theory]
    [MemberData(nameof(DeadlockVictims))]
    public void FromDatabaseException_DeadlockVictim_SaysNothingWasSaved_WithNoDriverText(Exception deadlock)
    {
        BifrostExecutionError.IsDeadlockVictim(deadlock).Should().BeTrue();

        var error = BifrostExecutionError.FromDatabaseException(deadlock);

        error.ErrorCode.Should().Be(BifrostExecutionError.SaveConflictCode);
        error.Message.Should().Be(
            "Another save conflicted with yours. Nothing was saved. Reload the document, review the changes and try again.");
        error.InnerException.Should().BeSameAs(deadlock);
    }

    /// <summary>
    /// A listed code is answered with the database's text, except a deadlock victim's: it names
    /// relations, and nothing a row holds is wrong.
    /// </summary>
    [Theory]
    [MemberData(nameof(DeadlockVictims))]
    public void FromListedDatabaseError_NeverAnswersADeadlockVictim(Exception deadlock)
    {
        BifrostExecutionError.FromListedDatabaseError(
            BifrostExecutionError.FromDatabaseException(deadlock), new[] { "40P01", "40001", "1205", "1213" }).Should().BeNull();
    }

    /// <summary>Only the driver's code says so: text that mentions a deadlock does not.</summary>
    [Fact]
    public void IsDeadlockVictim_IsFalse_ForTextThatMentionsADeadlock()
    {
        BifrostExecutionError.IsDeadlockVictim(new InvalidOperationException("deadlock detected")).Should().BeFalse();
        BifrostExecutionError.IsDeadlockVictim(new FakeDbException("deadlock in a unique key", "23505")).Should().BeFalse();
        BifrostExecutionError.IsDeadlockVictim(new FakeDbException("deadlock")).Should().BeFalse();
    }

    [Fact]
    public void IsDeadlockVictim_IsFalse_ForASerializationFailureOrALockTimeout()
    {
        // PostgreSQL serialization_failure and MySQL 1205 ER_LOCK_WAIT_TIMEOUT are not deadlocks.
        var serialization = new FakeDbException("could not serialize access", "40001");
        var lockWait = new FakeDbException("Lock wait timeout exceeded", "HY000");
        lockWait.Data["Server Error Code"] = 1205;
        var sqlServerOther = new FakeDbException("something else");
        sqlServerOther.Data["HelpLink.EvtID"] = "1222";

        foreach (var ex in new Exception[] { serialization, lockWait, sqlServerOther })
        {
            BifrostExecutionError.IsDeadlockVictim(ex).Should().BeFalse();
            BifrostExecutionError.FromDatabaseException(ex).ErrorCode.Should().NotBe(BifrostExecutionError.SaveConflictCode);
        }
    }

    /// <summary>MySQL's 1205 is a lock wait; SQL Server's 1205 is a deadlock.</summary>
    [Theory]
    [InlineData("55P03", null, null, true)]
    [InlineData("HY000", "Server Error Code", 1205, true)]
    [InlineData(null, "HelpLink.EvtID", "1222", true)]
    [InlineData(null, "HelpLink.EvtID", "1205", false)]
    [InlineData("40001", "Server Error Code", 1213, false)]
    [InlineData("23505", null, null, false)]
    public void IsLockWaitTimeout_ReadsTheDriversCode(string? sqlState, string? key, object? code, bool expected)
    {
        var error = new FakeDbException("driver text", sqlState);
        if (key is not null) error.Data[key] = code;

        BatchMutationPipeline.IsLockWaitTimeout(new InvalidOperationException("wrapper", error)).Should().Be(expected);
    }

    public static TheoryData<Exception> StatementTimeouts => new()
    {
        // PostgreSQL statement_timeout: query_canceled, wrapped as the driver's caller sees it.
        new InvalidOperationException("wrapper", new FakeDbException("57014: canceling statement due to statement timeout", "57014")),
        // Npgsql and MySqlConnector command timeouts carry a TimeoutException.
        new FakeDbException("Exception while reading from stream", null, new TimeoutException("Timeout during reading attempt")),
        // SQL Server's client command timeout carries Win32 WAIT_TIMEOUT (258).
        new FakeDbException("Execution Timeout Expired.", null, new System.ComponentModel.Win32Exception(258)),
    };

    [Theory]
    [MemberData(nameof(StatementTimeouts))]
    public void FromDatabaseException_StatementTimeout_IsItsOwnCode_WithNoDriverText(Exception timeout)
    {
        BifrostExecutionError.IsStatementTimeout(timeout).Should().BeTrue();

        var error = BifrostExecutionError.FromDatabaseException(timeout);

        error.ErrorCode.Should().Be(BifrostExecutionError.StatementTimeoutCode);
        error.Message.Should().Be(BifrostExecutionError.StatementTimeoutMessage);
        error.InnerException.Should().BeSameAs(timeout);
    }

    [Theory]
    [InlineData("57P01")] // admin_shutdown: a neighbour of 57014 in class 57
    [InlineData("40001")] // serialization_failure
    public void IsStatementTimeout_IsFalse_ForOtherCancellationsAndFailures(string sqlState)
    {
        BifrostExecutionError.IsStatementTimeout(new FakeDbException("failed", sqlState)).Should().BeFalse();
        BifrostExecutionError.IsStatementTimeout(
            new FakeDbException("failed", null, new System.ComponentModel.Win32Exception(5))).Should().BeFalse();
    }

    /// <summary>Not a value the type cannot read, so the code stays; a front door that words bad input can tell.</summary>
    [Theory]
    [InlineData("HelpLink.EvtID", "515", null)] // null for a required column
    [InlineData("HelpLink.EvtID", "2628", null)] // text too long
    [InlineData("HelpLink.EvtID", "8152", null)] // text too long, before SQL Server 2019
    [InlineData("Server Error Code", 1048, "23000")]
    [InlineData("Server Error Code", 1364, "HY000")]
    [InlineData("Server Error Code", 1406, "22001")]
    [InlineData("unused", null, "23502")]
    [InlineData("unused", null, "22001")]
    public void AValueItsColumnCannotStore_KeepsTheDatabaseErrorCode_AndIsTold(string key, object? number, string? sqlState)
    {
        var driver = new FakeDbException("failed", sqlState);
        if (number is not null) driver.Data[key] = number;

        var error = BifrostExecutionError.FromDatabaseException(driver);

        error.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
        BifrostExecutionError.IsUnstorableValue(error).Should().BeTrue();
        BifrostExecutionError.IsUnstorableValue(new FakeDbException("failed", "22003")).Should().BeFalse();
    }

    [Theory]
    [InlineData("23502")] // not_null_violation: an integrity failure the classifier does not name
    [InlineData("P0001")] // raise_exception: a trigger's own text, unlisted
    [InlineData("42883")] // undefined_function, which is how an uncast uuid = text fails
    [InlineData(null)]
    public void FromDatabaseException_LeavesOtherFailures_AsDatabaseErrors(string? sqlState)
    {
        BifrostExecutionError.FromDatabaseException(new FakeDbException("failed", sqlState))
            .ErrorCode.Should().Be("DATABASE_ERROR");
    }

    [Theory]
    [InlineData("23505", BifrostExecutionError.ConflictCode, BifrostExecutionError.ConflictMessage)]
    [InlineData("23P01", BifrostExecutionError.ExclusionViolationCode, BifrostExecutionError.ExclusionViolationMessage)]
    [InlineData("23503", BifrostExecutionError.ForeignKeyViolationCode, BifrostExecutionError.ForeignKeyViolationMessage)]
    public void FromDatabaseException_ConstraintViolation_IsCodedBySqlState_AndNamesTheConstraint(
        string sqlState, string code, string message)
    {
        var driver = new FakeDbException($"{sqlState}: violates \"orders_rule\" Key (email)=(secret@x.io)", sqlState);
        driver.Data["ConstraintName"] = "orders_rule";

        var error = BifrostExecutionError.FromDatabaseException(new InvalidOperationException("wrapper", driver));

        error.ErrorCode.Should().Be(code);
        error.Message.Should().Be(message);
        error.ConstraintName.Should().Be("orders_rule");
    }

    [Fact]
    public void FromDatabaseException_ConstraintViolation_WithNoReportedName_HasNoConstraint()
    {
        var error = BifrostExecutionError.FromDatabaseException(new FakeDbException("failed", "23P01"));

        error.ErrorCode.Should().Be(BifrostExecutionError.ExclusionViolationCode);
        error.ConstraintName.Should().BeNull();
    }

    private const string CheckFixedMessage = "The change does not satisfy a rule the database checks.";

    public static TheoryData<string, Exception> CheckViolations()
    {
        var postgres = new FakeDbException("23514: new row for relation \"orders\" violates check constraint \"orders_qty_positive\" Failing row contains (secret-7)", "23514");
        postgres.Data["ConstraintName"] = "orders_qty_positive";
        var mySql = new FakeDbException("Check constraint 'orders_qty_positive' is violated.", "HY000");
        mySql.Data["Server Error Code"] = 3819;
        // MariaDB's own number for a check, 4025 ER_CONSTRAINT_FAILED, under the shared SQLSTATE 23000.
        var mariaDb = new FakeDbException("CONSTRAINT `orders_qty_positive` failed for `shop`.`orders`", "23000");
        mariaDb.Data["Server Error Code"] = 4025;
        return new TheoryData<string, Exception>
        {
            { "postgres", new InvalidOperationException("wrapper", postgres) },
            { "mysql", mySql },
            { "mariadb", mariaDb },
            { "sqlserver", SqlServerError("547",
                "The INSERT statement conflicted with the CHECK constraint \"orders_qty_positive\". The conflict occurred in database \"shop\", table \"dbo.orders\", column 'qty'.\nThe statement has been terminated.") },
            { "sqlite", new Microsoft.Data.Sqlite.SqliteException("SQLite Error 19: 'CHECK constraint failed: orders_qty_positive'.", 19, 275) },
        };
    }

    [Theory]
    [MemberData(nameof(CheckViolations))]
    public void FromDatabaseException_CheckViolation_IsItsOwnCode_NamingTheConstraint_WithFixedText(string dialect, Exception driver)
    {
        var error = BifrostExecutionError.FromDatabaseException(driver);

        error.ErrorCode.Should().Be(BifrostExecutionError.CheckViolationCode, dialect);
        error.Message.Should().Be(CheckFixedMessage, dialect);
        error.ConstraintName.Should().Be("orders_qty_positive", dialect);
        error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.Check, dialect);
        error.ConstraintViolation.ConstraintName.Should().Be("orders_qty_positive", dialect);
    }

    // SQL Server error 547 covers a CHECK and a foreign key; the engine's wording decides, and
    // a foreign key refuses both ways (INSERT names a missing parent, DELETE removes a referenced one).
    [Theory]
    [InlineData("The INSERT statement conflicted with the FOREIGN KEY constraint \"FK_orders_customer\". The conflict occurred in database \"shop\", table \"dbo.customers\", column 'id'.", false)]
    [InlineData("The DELETE statement conflicted with the REFERENCE constraint \"FK_orders_customer\". The conflict occurred in database \"shop\", table \"dbo.orders\", column 'customer_id'.", true)]
    // A self-referencing key (a manager column pointing at the same table) words both directions
    // with SAME TABLE, measured on SQL Server 2022.
    [InlineData("The INSERT statement conflicted with the FOREIGN KEY SAME TABLE constraint \"FK_orders_customer\". The conflict occurred in database \"shop\", table \"dbo.orders\", column 'id'.", false)]
    [InlineData("The DELETE statement conflicted with the SAME TABLE REFERENCE constraint \"FK_orders_customer\". The conflict occurred in database \"shop\", table \"dbo.orders\", column 'parent_id'.", true)]
    public void FromDatabaseException_SqlServerForeignKeyConflict_SharesError547_AndIsAForeignKey(string message, bool stillReferenced)
    {
        var error = BifrostExecutionError.FromDatabaseException(SqlServerError("547", message));

        error.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode);
        error.Message.Should().Be(BifrostExecutionError.ForeignKeyViolationMessage);
        error.ConstraintName.Should().Be("FK_orders_customer");
        error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.ForeignKey);
        error.ConstraintViolation.RowStillReferenced.Should().Be(stillReferenced, "REFERENCE is a delete of a referenced row (R1-21)");
    }

    [Fact]
    public void FromDatabaseException_SqlServer547_InAnotherLanguage_StaysADatabaseError()
    {
        var error = BifrostExecutionError.FromDatabaseException(SqlServerError("547",
            "Die INSERT-Anweisung steht in Konflikt mit der FOREIGN KEY-Einschränkung 'FK_orders_customer'."));

        error.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    [Theory]
    [InlineData(1451, "Cannot delete or update a parent row: a foreign key constraint fails (`shop`.`orders`, CONSTRAINT `fk_orders_customer` FOREIGN KEY (`customer_id`) REFERENCES `customers` (`id`))", true)]
    [InlineData(1452, "Cannot add or update a child row: a foreign key constraint fails (`shop`.`orders`, CONSTRAINT `fk_orders_customer` FOREIGN KEY (`customer_id`) REFERENCES `customers` (`id`))", false)]
    [InlineData(1217, "Cannot delete or update a parent row: a foreign key constraint fails", true)]
    [InlineData(1216, "Cannot add or update a child row: a foreign key constraint fails", false)]
    public void FromDatabaseException_MySqlForeignKey_IsAForeignKeyViolation_NamingTheConstraint(int number, string message, bool stillReferenced)
    {
        var error = BifrostExecutionError.FromDatabaseException(MySqlError(number, message));

        error.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode);
        if (message.Contains("CONSTRAINT"))
            error.ConstraintName.Should().Be("fk_orders_customer");
        error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.ForeignKey);
        error.ConstraintViolation.RowStillReferenced.Should().Be(stillReferenced, "1451/1217 refuse removing a referenced row (R1-21)");
    }

    // PostgreSQL reports the referencing table for both sides of a 23503: only the message text
    // (identifiers, never values) tells a delete of a referenced row from a missing parent. A
    // server whose messages are not English leaves the side unknown.
    [Theory]
    [InlineData("update or delete on table \"customers\" violates foreign key constraint \"orders_customer_fk\" on table \"orders\"", true)]
    [InlineData("insert or update on table \"orders\" violates foreign key constraint \"orders_customer_fk\"", false)]
    [InlineData("UPDATE o DELETE en la tabla \u00abcustomers\u00bb viola la llave for\u00e1nea", null)]
    public void FromDatabaseException_PostgresForeignKey_RecordsTheSide_FromItsMessageText(string text, bool? stillReferenced)
    {
        var driver = new FakeDbException("23503: " + text, "23503");
        driver.Data["MessageText"] = text;
        driver.Data["ConstraintName"] = "orders_customer_fk";
        driver.Data["TableName"] = "orders";

        var error = BifrostExecutionError.FromDatabaseException(driver);

        error.ConstraintViolation!.Kind.Should().Be(DatabaseConstraintKind.ForeignKey);
        error.ConstraintViolation.RowStillReferenced.Should().Be(stillReferenced);
    }

    [Fact]
    public void FromDatabaseException_MySqlNotNull_SharesSqlState23000_AndIsNotAForeignKey()
    {
        BifrostExecutionError.FromDatabaseException(MySqlError(1048, "Column 'name' cannot be null"))
            .ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    [Fact]
    public void FromDatabaseException_SqliteForeignKey_IsAForeignKeyViolation_AndATriggerQuotingIt_IsNot()
    {
        // SQLITE_CONSTRAINT_FOREIGNKEY (787) names no constraint.
        var foreignKey = new Microsoft.Data.Sqlite.SqliteException("SQLite Error 19: 'FOREIGN KEY constraint failed'.", 19, 787);
        var error = BifrostExecutionError.FromDatabaseException(foreignKey);
        error.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode);
        error.ConstraintName.Should().BeNull();

        // SQLITE_CONSTRAINT_TRIGGER (1811): the same words are the trigger's, so the code decides.
        var raised = new Microsoft.Data.Sqlite.SqliteException("SQLite Error 19: 'FOREIGN KEY constraint failed'.", 19, 1811);
        BifrostExecutionError.FromDatabaseException(raised).ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    [Fact]
    public void FromDatabaseException_SqliteTriggerRaise_QuotingTheCheckPhrase_IsNotACheck()
    {
        // SQLITE_CONSTRAINT_TRIGGER (1811): the text is the trigger's, so it never names a check.
        var raised = new Microsoft.Data.Sqlite.SqliteException("SQLite Error 19: 'CHECK constraint failed: by policy'.", 19, 1811);

        BifrostExecutionError.FromDatabaseException(raised).ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode);
    }

    private const string Refusal = "This week is locked. Ask an administrator to unlock it.";

    private static FakeDbException PostgresRaise(string sqlState = "P0001")
    {
        var driver = new FakeDbException($"{sqlState}: {Refusal}\n\nDETAIL: secret-detail", sqlState);
        driver.Data["MessageText"] = Refusal;
        driver.Data["ConstraintName"] = "week_lock";
        return driver;
    }

    [Fact]
    public void FromListedDatabaseError_AListedSqlState_AnswersTheMessageTheSqlWrote_AndItsConstraint()
    {
        var generic = BifrostExecutionError.FromDatabaseException(new InvalidOperationException("wrapper", PostgresRaise()));
        generic.ErrorCode.Should().Be(BifrostExecutionError.DatabaseErrorCode, "control: unlisted, the raise is a generic error");

        var passed = BifrostExecutionError.FromListedDatabaseError(generic, new[] { "p0001" });

        passed!.ErrorCode.Should().Be(BifrostExecutionError.ValidationFailedCode);
        passed.Message.Should().Be(Refusal, "the message text alone: no SQLSTATE prefix, no DETAIL");
        passed.ConstraintName.Should().Be("week_lock");
        passed.InnerException.Should().BeSameAs(generic);
    }

    [Fact]
    public void FromListedDatabaseError_AnUnlistedCode_IsNotAnswered()
    {
        var generic = BifrostExecutionError.FromDatabaseException(PostgresRaise("P0002"));

        BifrostExecutionError.FromListedDatabaseError(generic, new[] { "P0001", "23514" }).Should().BeNull();
        BifrostExecutionError.FromListedDatabaseError(generic, Array.Empty<string>()).Should().BeNull();
        BifrostExecutionError.FromListedDatabaseError(new InvalidOperationException(Refusal), new[] { "P0001" })
            .Should().BeNull("no driver error, nothing to pass through");
    }

    [Fact]
    public void FromListedDatabaseError_ADialectErrorNumber_MatchesSqlServerMySqlAndSqlite()
    {
        BifrostExecutionError.FromListedDatabaseError(SqlServerError("51000", Refusal), new[] { "51000" })!
            .Message.Should().Be(Refusal);
        BifrostExecutionError.FromListedDatabaseError(SqlServerError("51001", Refusal), new[] { "51000" })
            .Should().BeNull("a THROW number is matched exactly, never as a range");

        var signal = new FakeDbException(Refusal, "45000");
        signal.Data["Server Error Code"] = 1644;
        BifrostExecutionError.FromListedDatabaseError(signal, new[] { "45000" })!.Message.Should().Be(Refusal);
        BifrostExecutionError.FromListedDatabaseError(signal, new[] { "1644" })!.Message.Should().Be(Refusal);

        var sqlite = new Microsoft.Data.Sqlite.SqliteException($"SQLite Error 19: '{Refusal}'.", 19, 1811);
        BifrostExecutionError.FromListedDatabaseError(sqlite, new[] { "1811" })!.Message.Should().Be(Refusal);
        BifrostExecutionError.FromListedDatabaseError(sqlite, new[] { "19" })
            .Should().BeNull("SQLite's primary code 19 covers every constraint, so only the extended code lists");
    }

    private static FakeDbException MySqlError(int serverErrorCode, string message = "failed")
    {
        var error = new FakeDbException(message, "23000");
        error.Data["Server Error Code"] = serverErrorCode;
        return error;
    }

    private static FakeDbException SqlServerError(string errorNumber, string message = "failed")
    {
        var error = new FakeDbException(message, sqlState: null);
        error.Data["HelpLink.EvtID"] = errorNumber;
        return error;
    }

    [Fact]
    public void IsUniqueViolation_ReadsEachDriversDuplicateKeyCode_WithoutItsText()
    {
        BifrostExecutionError.IsUniqueViolation(new FakeDbException("failed", "23505")).Should().BeTrue("PostgreSQL 23505");
        BifrostExecutionError.IsUniqueViolation(MySqlError(1062)).Should().BeTrue("MySQL 23000 with error 1062");
        BifrostExecutionError.IsUniqueViolation(SqlServerError("2627")).Should().BeTrue("SQL Server 2627, a constraint");
        BifrostExecutionError.IsUniqueViolation(SqlServerError("2601")).Should().BeTrue("SQL Server 2601, a unique index");
    }

    [Fact]
    public void IsUniqueViolation_RefusesOtherCodesThatShareTheState()
    {
        BifrostExecutionError.IsUniqueViolation(MySqlError(1452, "Duplicate entry")).Should().BeFalse(
            "MySQL reports a foreign-key failure (1452) under the same 23000");
        BifrostExecutionError.IsUniqueViolation(MySqlError(1048)).Should().BeFalse("1048 is a not-null failure");
        BifrostExecutionError.IsUniqueViolation(SqlServerError("547", "Cannot insert duplicate key")).Should().BeFalse(
            "SQL Server 547 is a foreign-key or check failure");
        BifrostExecutionError.IsUniqueViolation(new FakeDbException("23505", "23503")).Should().BeFalse(
            "a foreign-key SqlState is not a conflict, whatever the text says");
    }

    [Theory]
    [InlineData("SQLite Error 19: 'UNIQUE constraint failed: users.email'")]
    [InlineData("Violation of UNIQUE KEY constraint 'IX'. Cannot insert duplicate key in object 'dbo.users'.")]
    [InlineData("Duplicate entry 'a@b.com' for key 'users.email'")]
    [InlineData("duplicate key value violates unique constraint \"users_email_key\"")]
    [InlineData("ERROR: 23505: duplicate key")]
    public void IsUniqueViolation_IgnoresTheDriverPhrases_WithoutTheCode(string message)
    {
        BifrostExecutionError.IsUniqueViolation(new FakeDbException(message)).Should().BeFalse(
            "drivers echo the caller's values, so the text alone never marks a conflict");
        BifrostExecutionError.IsUniqueViolation(new InvalidOperationException(message)).Should().BeFalse(
            "a non-driver error is never a conflict");
    }

    [Fact]
    public void IsUniqueViolation_WalksTheInnerExceptionChain()
    {
        var outer = new InvalidOperationException("write failed", MySqlError(1062));

        BifrostExecutionError.IsUniqueViolation(outer).Should().BeTrue();
    }

    [Fact]
    public void FromDatabaseException_UniqueViolation_MapsToStableConflict()
    {
        var ex = SqlServerError("2627", "Violation of UNIQUE KEY constraint 'UQ_users_email'.");

        var result = BifrostExecutionError.FromDatabaseException(ex);

        result.ErrorCode.Should().Be("CONFLICT");
        result.Message.Should().Be(BifrostExecutionError.ConflictMessage);
        result.Message.Should().NotContain("UQ_users_email", "the conflict message carries no schema detail");
        result.InnerException.Should().BeSameAs(ex);
    }

    [Fact]
    public void FromDatabaseException_AnEchoedPhrase_StaysTheErrorItIs()
    {
        var echo = new FakeDbException("invalid input syntax for type integer: \"duplicate key\"", "22P02");

        BifrostExecutionError.FromDatabaseException(echo).ErrorCode.Should().Be(BifrostExecutionError.InvalidValueCode,
            "the phrase is the caller's value, so the bad value, not a conflict, is the error");
    }

    [Fact]
    public void FromDatabaseException_GenericDbError_IsRedacted_ByDefault()
    {
        var ex = new FakeDbException("connection to server at 10.0.0.5 failed: password authentication failed for user 'svc'");

        var result = BifrostExecutionError.FromDatabaseException(ex);

        result.ErrorCode.Should().Be("DATABASE_ERROR");
        result.Message.Should().NotContain("10.0.0.5").And.NotContain("svc",
            "raw driver detail (host, login) must not reach the client by default");
        result.InnerException.Should().BeSameAs(ex, "the original is retained for server-side logging");
    }

    [Fact]
    public void FromDatabaseException_AlreadyBifrostError_PassesThroughUnchanged()
    {
        var authored = new BifrostExecutionError("Tenant scope denied") { ErrorCode = BifrostExecutionError.AccessDeniedCode };

        BifrostExecutionError.FromDatabaseException(authored).Should().BeSameAs(authored);
    }

    [Fact]
    public void FromDatabaseException_RevealsRawText_WhenExposeEnvVarSet()
    {
        // The documented local-debugging escape hatch: BIFROST_EXPOSE_DB_ERRORS=1 puts
        // the raw driver text on the wire. Re-homed here after the dead
        // BifrostErrorHandler (and its test file, which held the only coverage of this
        // path) was deleted — a regression that silently broke the diagnostic reveal
        // would otherwise stay green.
        var previous = Environment.GetEnvironmentVariable(BifrostExecutionError.ExposeDbErrorsEnvVar);
        Environment.SetEnvironmentVariable(BifrostExecutionError.ExposeDbErrorsEnvVar, "1");
        try
        {
            var ex = new FakeDbException("no such table: ghost_42");

            var result = BifrostExecutionError.FromDatabaseException(ex);

            result.Message.Should().Contain("no such table: ghost_42",
                "the opt-in env var reveals the raw driver text for local debugging");
        }
        finally
        {
            Environment.SetEnvironmentVariable(BifrostExecutionError.ExposeDbErrorsEnvVar, previous);
        }
    }
}
