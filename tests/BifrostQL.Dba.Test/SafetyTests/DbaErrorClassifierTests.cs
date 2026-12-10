using System.Reflection;
using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using Xunit;

namespace BifrostQL.Dba.Test.SafetyTests;

/// <summary>
/// A missing permission, extension or feature is data, not a 500 (spec 3.2): each listed engine
/// code maps to its reason, the sentence never quotes the driver's text (it names objects and
/// logins), and anything unlisted, or a cancellation, propagates.
/// </summary>
public sealed class DbaErrorClassifierTests
{
    private const string Secret = "denied on object 'payroll' for login 'alice'";

    [Theory]
    [InlineData(229, DbaReasonCode.Permission)]
    [InlineData(230, DbaReasonCode.Permission)]
    // 262: "VIEW DATABASE PERFORMANCE STATE permission denied in database" (dm_db_partition_stats on 2022+).
    [InlineData(262, DbaReasonCode.Permission)]
    [InlineData(297, DbaReasonCode.Permission)]
    [InlineData(300, DbaReasonCode.Permission)]
    [InlineData(916, DbaReasonCode.Permission)]
    [InlineData(15247, DbaReasonCode.Permission)]
    [InlineData(-2, DbaReasonCode.Timeout)]
    public void Sql_server_codes_map(int number, DbaReasonCode code)
    {
        Map(SqlError(number), BifrostDbProvider.SqlServer).Code.Should().Be(code);
    }

    [Fact]
    public void Sql_server_300_names_the_grant_with_a_placeholder_not_the_login()
    {
        var why = Map(SqlError(300), BifrostDbProvider.SqlServer);
        why.Remedy.Should().Be("GRANT VIEW SERVER STATE TO <your login>;");
        why.Sentence.Should().NotContain("alice").And.NotContain("payroll");
    }

    [Theory]
    [InlineData("42501", "permission denied", DbaReasonCode.Permission)]
    [InlineData("42883", "function pgstatindex(oid) does not exist", DbaReasonCode.ExtensionMissing)]
    [InlineData("55000", "pg_stat_statements must be loaded via shared_preload_libraries", DbaReasonCode.ExtensionMissing)]
    [InlineData("55000", "object not in prerequisite state", DbaReasonCode.FeatureOff)]
    public void Postgres_states_map(string sqlState, string message, DbaReasonCode code)
    {
        var why = Map(new PostgresException(message + " " + Secret, "ERROR", "ERROR", sqlState), BifrostDbProvider.PostgreSql);
        why.Code.Should().Be(code);
        why.Sentence.Should().NotContain("alice");
    }

    [Theory]
    [InlineData("could not identify an ordering operator for type json")]
    [InlineData("could not identify an equality operator for type json")]
    public void A_type_postgres_cannot_compare_is_not_a_missing_extension(string message)
    {
        // Both are 42883, as a missing extension function is; the finder words them itself.
        DbaErrorClassifier.TryUnavailable(new PostgresException(message, "ERROR", "ERROR", "42883"), BifrostDbProvider.PostgreSql, "data-finders", out _)
            .Should().BeFalse();
    }

    [Fact]
    public void Postgres_preload_refusal_carries_the_two_step_remedy()
    {
        Map(new PostgresException("pg_stat_statements must be loaded via shared_preload_libraries", "ERROR", "ERROR", "55000"), BifrostDbProvider.PostgreSql)
            .Remedy.Should().Contain("shared_preload_libraries").And.Contain("CREATE EXTENSION pg_stat_statements");
    }

    [Theory]
    [InlineData(1044)]
    [InlineData(1142)]
    [InlineData(1143)]
    [InlineData(1227)]
    [InlineData(1370)]
    public void MySql_codes_map_to_permission(int code)
    {
        Map(MySqlError((MySqlErrorCode)code), BifrostDbProvider.MySql).Code.Should().Be(DbaReasonCode.Permission);
    }

    [Fact]
    public void An_unlisted_error_propagates()
    {
        DbaErrorClassifier.TryUnavailable(SqlError(208), BifrostDbProvider.SqlServer, "tree", out _).Should().BeFalse();
        DbaErrorClassifier.TryUnavailable(new PostgresException("syntax", "ERROR", "ERROR", "42601"), BifrostDbProvider.PostgreSql, "tree", out _).Should().BeFalse();
        DbaErrorClassifier.TryUnavailable(MySqlError((MySqlErrorCode)1064), BifrostDbProvider.MySql, "tree", out _).Should().BeFalse();
        DbaErrorClassifier.TryUnavailable(new InvalidOperationException(), BifrostDbProvider.Sqlite, "tree", out _).Should().BeFalse();
    }

    [Fact]
    public void A_cancellation_is_never_mapped_even_around_a_mapped_code()
    {
        var cancelled = new OperationCanceledException("cancelled", SqlError(300));
        DbaErrorClassifier.TryUnavailable(cancelled, BifrostDbProvider.SqlServer, "tree", out _).Should().BeFalse();
    }

    [Fact]
    public void Another_engines_error_is_not_mapped()
    {
        DbaErrorClassifier.TryUnavailable(SqlError(300), BifrostDbProvider.PostgreSql, "tree", out _).Should().BeFalse();
    }

    [Fact]
    public void A_wrapped_error_is_found_and_tagged_with_the_feature()
    {
        var why = Map(new InvalidOperationException("outer", new PostgresException("denied", "ERROR", "ERROR", "42501")), BifrostDbProvider.PostgreSql);
        why.Feature.Should().Be("topQueries");
    }

    private static DbaUnavailable Map(Exception ex, BifrostDbProvider engine)
    {
        DbaErrorClassifier.TryUnavailable(ex, engine, "topQueries", out var why).Should().BeTrue();
        return why;
    }

    public static TheoryData<string> Transient => ["mssql-1205", "mssql-952", "pg-40P01", "mysql-1213"];

    private static Exception Error(string kind) => kind switch
    {
        "mssql-1205" => SqlError(1205),
        "mssql-952" => SqlError(952),
        "pg-40P01" => new PostgresException("deadlock detected", "ERROR", "ERROR", "40P01"),
        "mysql-1213" => MySqlError(MySqlErrorCode.LockDeadlock),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>
    /// A read the server ended for a passing reason (a deadlock with another session's DDL, a
    /// database in transition under a server-wide view) is run again; the first answer is the
    /// result. Seen on the shared test server: the tree's database list chosen as deadlock
    /// victim beside CREATE/DROP DATABASE, the plan cache failing with 952.
    /// </summary>
    [Theory]
    [MemberData(nameof(Transient))]
    public async Task A_read_ended_for_a_passing_reason_is_run_again(string kind)
    {
        var calls = 0;
        var result = await DbaErrorClassifier.ReadAgainAsync(() =>
            ++calls < DbaErrorClassifier.TransientAttempts ? Task.FromException<int>(new InvalidOperationException("wrapped", Error(kind))) : Task.FromResult(42), CancellationToken.None);
        result.Should().Be(42);
        calls.Should().Be(DbaErrorClassifier.TransientAttempts);
    }

    [Fact]
    public async Task The_last_passing_failure_propagates_and_another_error_is_never_rerun()
    {
        var calls = 0;
        var always = () => DbaErrorClassifier.ReadAgainAsync<int>(() => { calls++; throw SqlError(1205); }, CancellationToken.None);
        await always.Should().ThrowAsync<SqlException>();
        calls.Should().Be(DbaErrorClassifier.TransientAttempts, "a bounded number of tries, not a loop");

        calls = 0;
        var denied = () => DbaErrorClassifier.ReadAgainAsync<int>(() => { calls++; throw SqlError(229); }, CancellationToken.None);
        await denied.Should().ThrowAsync<SqlException>();
        calls.Should().Be(1, "a refusal is not passing");
        DbaErrorClassifier.IsTransient(SqlError(1204)).Should().BeFalse();
    }

    /// <summary>A real <see cref="SqlException"/> through the driver's own internal factory.</summary>
    internal static SqlException SqlError(int number)
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var errorCtor = typeof(SqlError).GetConstructors(any).OrderByDescending(c => c.GetParameters().Length).First();
        var args = errorCtor.GetParameters().Select(p => p.Name switch
        {
            "infoNumber" => (object?)number,
            "errorClass" => (byte)16,
            _ when p.ParameterType == typeof(string) => Secret,
            _ when p.ParameterType.IsValueType => Activator.CreateInstance(p.ParameterType),
            _ => null,
        }).ToArray();
        var error = (SqlError)errorCtor.Invoke(args);
        var collection = (SqlErrorCollection)typeof(SqlErrorCollection).GetConstructors(any).First(c => c.GetParameters().Length == 0).Invoke(null);
        typeof(SqlErrorCollection).GetMethod("Add", any)!.Invoke(collection, [error]);
        var create = typeof(SqlException).GetMethods(BindingFlags.Static | BindingFlags.NonPublic)
            .First(m => m.Name == "CreateException" && m.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(SqlErrorCollection), typeof(string)]));
        return (SqlException)create.Invoke(null, [collection, "16.0"])!;
    }

    /// <summary>A real <see cref="MySqlException"/> through its internal constructor.</summary>
    internal static MySqlException MySqlError(MySqlErrorCode code)
    {
        var ctor = typeof(MySqlException).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(c => c.GetParameters().FirstOrDefault()?.ParameterType == typeof(MySqlErrorCode))
            .OrderBy(c => c.GetParameters().Length)
            .First();
        var args = ctor.GetParameters().Select((p, i) => i == 0 ? code
            : p.ParameterType == typeof(string) ? (object?)Secret
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType)
            : null).ToArray();
        return (MySqlException)ctor.Invoke(args);
    }
}
