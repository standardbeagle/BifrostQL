using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.MySql;
using BifrostQL.Ngsql;
using BifrostQL.Sqlite;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Core.Test.Auth;

/// <summary>
/// <c>:root { user-context-function }</c>: the one parser (model load and runtime), the call
/// statement each dialect renders, the merge rules, and the call's transaction and result
/// contract. The call's rules run on SQLite with a row-returning statement standing in for the
/// function (SQLite has no table functions; <c>INSERT … RETURNING</c> writes like a binding
/// function does). PostgreSQL and SQL Server run the real thing in
/// <c>UserContextFunctionIntegrationTests</c>.
/// </summary>
[Collection(ErrorSinkLoggerCollection.Name)]
public sealed class UserContextFunctionTests
{
    // ---- parse ---------------------------------------------------------------------------

    [Fact]
    public void Parse_Absent_IsNotConfigured()
        => UserContextFunctionConfig.Parse(null, PostgresDialect.Instance).Should().BeNull();

    [Theory]
    [InlineData("public.sign_in_context", "public", "sign_in_context")]
    [InlineData("  dbo.SignIn_2  ", "dbo", "SignIn_2")]
    public void Parse_SchemaQualifiedName_IsKeptExactly(string raw, string schema, string name)
    {
        var config = UserContextFunctionConfig.Parse(raw, PostgresDialect.Instance)!;
        config.Schema.Should().Be(schema);
        config.Name.Should().Be(name);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("   ", "empty")]
    [InlineData("sign_in_context", "schema-qualified")]
    [InlineData("db.public.sign_in_context", "schema-qualified")]
    [InlineData("public.\"x\"", "schema-qualified")]
    [InlineData("public.f(1)", "schema-qualified")]
    [InlineData("public.f; DROP TABLE people", "schema-qualified")]
    [InlineData("public.", "schema-qualified")]
    public void Parse_NotASchemaQualifiedName_IsRefused(string raw, string reason)
    {
        var act = () => UserContextFunctionConfig.Parse(raw, PostgresDialect.Instance);
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    public static IEnumerable<object[]> NoTableFunctionDialects()
    {
        yield return new object[] { SqliteDialect.Instance };
        yield return new object[] { MySqlDialect.Instance };
    }

    [Theory]
    [MemberData(nameof(NoTableFunctionDialects))]
    public void Parse_OnADialectWithNoTableFunctions_IsRefused(ISqlDialect dialect)
    {
        var act = () => UserContextFunctionConfig.Parse("main.sign_in_context", dialect);
        act.Should().Throw<InvalidOperationException>().WithMessage("*PostgreSQL or SQL Server*");
    }

    [Fact]
    public void CommandText_Postgres_QuotesBothPartsAndBindsTwoParameters()
        => UserContextFunctionConfig.Parse("public.sign_in_context", PostgresDialect.Instance)!
            .CommandText(PostgresDialect.Instance)
            .Should().Be("SELECT * FROM \"public\".\"sign_in_context\"(@bifrost_user_id, @bifrost_email)");

    [Fact]
    public void CommandText_SqlServer_QuotesBothPartsAndBindsTwoParameters()
        => UserContextFunctionConfig.Parse("dbo.sign_in_context", SqlServerDialect.Instance)!
            .CommandText(SqlServerDialect.Instance)
            .Should().Be("SELECT * FROM [dbo].[sign_in_context](@bifrost_user_id, @bifrost_email)");

    // ---- model load ------------------------------------------------------------------------

    [Fact]
    public void ModelLoad_AcceptsAWellFormedName()
    {
        var model = ModelWith("public.sign_in_context");
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().NotThrow();
    }

    [Fact]
    public void ModelLoad_RefusesAMalformedName_UnderTheKey()
    {
        var model = ModelWith("sign_in_context");
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain($":root [{MetadataKeys.Security.UserContextFunction}]")
            .And.Contain("schema-qualified");
    }

    private static IDbModel ModelWith(string value) => DbModelTestFixture.Create()
        .WithModelMetadata(MetadataKeys.Security.UserContextFunction, value)
        .WithTable("people", t => t.WithSchema("public").WithPrimaryKey("id"))
        .Build();

    // ---- reserved keys ---------------------------------------------------------------------

    [Theory]
    [InlineData("user_id")]
    [InlineData("USER_ID")]
    [InlineData("id")]
    [InlineData("sub")]
    [InlineData("iss")]
    [InlineData("user")]
    [InlineData("email")]
    [InlineData("email_verified")]
    [InlineData("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")]
    [InlineData("operation_id")]
    [InlineData("_bifrostProfile")]
    [InlineData("bifrost:operation-id")]
    [InlineData("bifrost.policy.engine-write")]
    public void Reserved_IdentityAndEngineKeys(string key)
        => UserContextFunction.IsReserved(key).Should().BeTrue();

    [Theory]
    [InlineData("tenant_id")]
    [InlineData("tenant_ids")]
    [InlineData("person_id")]
    [InlineData("roles")]
    [InlineData("permissions")]
    [InlineData("visible_person_ids")]
    public void NotReserved_ContextKeysTheFunctionOwns(string key)
        => UserContextFunction.IsReserved(key).Should().BeFalse();

    // ---- merge -----------------------------------------------------------------------------

    private static Dictionary<string, object?> ProviderContext() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["user_id"] = "google|42",
        ["id"] = "google|42",
        ["tenant_id"] = "provider-tenant",
        ["roles"] = new[] { "token-role" },
        ["permissions"] = new[] { "token.perm" },
        ["household_id"] = "h1",
    };

    [Fact]
    public void Apply_EveryColumnBecomesAKey_AndOverridesTheProviderValue()
    {
        var context = ProviderContext();
        var visible = new[] { Guid.NewGuid(), Guid.NewGuid() };

        UserContextFunction.Apply(context, new Dictionary<string, object?>
        {
            ["tenant_id"] = "db-tenant",
            ["person_id"] = 7,
            ["visible_person_ids"] = visible,
        });

        context["tenant_id"].Should().Be("db-tenant", "the function owns the tenant");
        context["person_id"].Should().Be(7);
        context["visible_person_ids"].Should().BeSameAs(visible, "an array column stays an array claim for auto-filter");
        context["user_id"].Should().Be("google|42");
        context["household_id"].Should().Be("h1", "a key the function does not return is left alone");
    }

    [Fact]
    public void Apply_RolesAndPermissions_UnionWithTheProvidersOwn()
    {
        var context = ProviderContext();

        UserContextFunction.Apply(context, new Dictionary<string, object?>
        {
            ["roles"] = new[] { "admin", "TOKEN-ROLE" },
            ["permissions"] = "time.edit_others, reports.view_all",
        });

        context["roles"].Should().BeEquivalentTo(new[] { "token-role", "admin" },
            "an array column unions, case-insensitively, never replaces");
        context["permissions"].Should().BeEquivalentTo(new[] { "token.perm", "time.edit_others", "reports.view_all" },
            "a comma-separated string unions for engines without arrays");
        PolicyIdentity.FromUserContext(context).Grants.Should().Contain(new[] { "admin", "token-role", "reports.view_all" });
    }

    [Fact]
    public void Apply_AnEmptyArray_StaysAnEmptyArrayClaim()
    {
        var context = ProviderContext();
        UserContextFunction.Apply(context, new Dictionary<string, object?> { ["visible_person_ids"] = Array.Empty<Guid>() });
        context["visible_person_ids"].Should().BeOfType<Guid[]>().Which.Should().BeEmpty();
    }

    [Fact]
    public void Apply_ANullColumn_RemovesTheKey()
    {
        var context = ProviderContext();
        UserContextFunction.Apply(context, new Dictionary<string, object?> { ["tenant_id"] = null, ["roles"] = null });
        context.Should().NotContainKey("tenant_id", "a NULL tenant is no tenant, never the provider's");
        context["roles"].Should().BeEquivalentTo(new[] { "token-role" }, "a NULL roles column adds nothing");
    }

    [Fact]
    public void Apply_AReservedColumn_Throws_AndChangesNothingBeforeIt()
    {
        var context = ProviderContext();
        var act = () => UserContextFunction.Apply(context, new Dictionary<string, object?> { ["user_id"] = "someone-else" });
        act.Should().Throw<InvalidOperationException>();
        context["user_id"].Should().Be("google|42");
    }

    [Fact]
    public void Apply_AColumnUnderAnAssertedConfiguredKey_Throws_AndKeepsTheClaim()
    {
        // user-audit-key: oid, and the token carries an oid claim: the backstop refuses a column
        // that would replace it, even if the call itself let one through.
        var context = ProviderContext();
        context["oid"] = new[] { "oid-ann" };
        var asserted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "oid" };

        var act = () => UserContextFunction.Apply(context, new Dictionary<string, object?> { ["OID"] = "someone-else" }, asserted);

        act.Should().Throw<InvalidOperationException>();
        context["oid"].Should().BeEquivalentTo(new[] { "oid-ann" });
        // Control: without the asserted key the same column is an ordinary key.
        UserContextFunction.Apply(context, new Dictionary<string, object?> { ["oid"] = "someone-else" });
        context["oid"].Should().Be("someone-else");
    }

    // ---- the call --------------------------------------------------------------------------

    private const string Function = "test.sign_in_context";

    private static async Task<SqliteFixture> SqliteAsync()
    {
        var fixture = new SqliteFixture();
        await fixture.ExecAsync(
            "CREATE TABLE people (id INTEGER PRIMARY KEY, email TEXT, subject TEXT, account TEXT);" +
            "INSERT INTO people (id, email, subject, account) VALUES (1, 'ann@example.com', NULL, 'acct-1');" +
            "CREATE TABLE sign_ins (subject TEXT);");
        return fixture;
    }

    [Fact]
    public async Task Run_OneRow_ReturnsItsColumns_BoundAsParametersNotText()
    {
        await using var db = await SqliteAsync();
        var row = await UserContextFunction.RunAsync(db.Open(),
            "SELECT account AS tenant_id, id AS person_id, @bifrost_user_id AS echoed FROM people WHERE email = @bifrost_email",
            "@", Function, "o'brien\"; --", "ann@example.com", CancellationToken.None);

        row.Should().NotBeNull();
        row!["tenant_id"].Should().Be("acct-1");
        row["person_id"].Should().Be(1L);
        row["echoed"].Should().Be("o'brien\"; --", "the user id travels as a parameter value");
    }

    [Fact]
    public async Task Run_NullEmail_IsBoundAsNull()
    {
        await using var db = await SqliteAsync();
        var row = await UserContextFunction.RunAsync(db.Open(),
            "SELECT @bifrost_email IS NULL AS no_email",
            "@", Function, "google|42", null, CancellationToken.None);
        row!["no_email"].Should().Be(1L);
    }

    [Fact]
    public async Task Run_NoRow_ReturnsNull_AndRollsBackWhatTheFunctionWrote()
    {
        await using var db = await SqliteAsync();

        // The stand-in writes (the INSERT runs; it has no result set) and then returns no row.
        var row = await UserContextFunction.RunAsync(db.Open(),
            "INSERT INTO sign_ins (subject) VALUES (@bifrost_user_id); " +
            "SELECT account AS tenant_id FROM people WHERE email = @bifrost_email",
            "@", Function, "google|42", "nobody@example.com", CancellationToken.None);

        row.Should().BeNull();
        (await db.ScalarAsync("SELECT count(*) FROM sign_ins")).Should().Be(0L,
            "a refused caller's write must not persist");

        // Control: the same write followed by a row commits, so the zero above is the rollback.
        var admitted = await UserContextFunction.RunAsync(db.Open(),
            "INSERT INTO sign_ins (subject) VALUES (@bifrost_user_id); " +
            "SELECT account AS tenant_id FROM people WHERE email = @bifrost_email",
            "@", Function, "google|42", "ann@example.com", CancellationToken.None);
        admitted!["tenant_id"].Should().Be("acct-1");
        (await db.ScalarAsync("SELECT count(*) FROM sign_ins")).Should().Be(1L);
    }

    [Fact]
    public async Task Run_AnAdmittedCaller_CommitsTheBinding()
    {
        await using var db = await SqliteAsync();
        var row = await UserContextFunction.RunAsync(db.Open(),
            "UPDATE people SET subject = @bifrost_user_id WHERE email = @bifrost_email RETURNING account AS tenant_id",
            "@", Function, "google|42", "ann@example.com", CancellationToken.None);

        row!["tenant_id"].Should().Be("acct-1");
        (await db.ScalarAsync("SELECT subject FROM people WHERE id = 1")).Should().Be("google|42");
    }

    [Theory]
    [InlineData("user_id")]
    [InlineData("sub")]
    [InlineData("id")]
    public async Task Run_AReservedColumn_IsAServerFault_AndRollsBackTheBinding(string column)
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();

        var act = () => UserContextFunction.RunAsync(db.Open(),
            $"UPDATE people SET subject = @bifrost_user_id WHERE email = @bifrost_email RETURNING account AS tenant_id, 'x' AS {column}",
            "@", Function, "google|42", "ann@example.com", CancellationToken.None);

        (await act.Should().ThrowAsync<BifrostExecutionError>()).Which.Message.Should().Be(UserContextFunction.WireMessage);
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Message.Should().Contain(column).And.Contain("reserved");
        (await db.ScalarAsync("SELECT count(*) FROM people WHERE subject IS NOT NULL")).Should().Be(0L,
            "a refused result must not commit the function's write");
    }

    [Fact]
    public async Task Run_AReservedColumn_IsRefusedEvenWithNoRow()
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();
        var act = () => UserContextFunction.RunAsync(db.Open(),
            "SELECT 'x' AS user_id WHERE 1 = 0", "@", Function, "google|42", null, CancellationToken.None);
        await act.Should().ThrowAsync<BifrostExecutionError>();
    }

    [Fact]
    public async Task Run_TwoRows_IsAServerFault()
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();
        var act = () => UserContextFunction.RunAsync(db.Open(),
            "SELECT 'a' AS tenant_id UNION ALL SELECT 'b'", "@", Function, "google|42", null, CancellationToken.None);
        await act.Should().ThrowAsync<BifrostExecutionError>();
        sink.Entries.Should().ContainSingle().Which.Message.Should().Contain("more than one row");
    }

    [Fact]
    public async Task Run_DuplicateColumnNames_IsAServerFault()
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();
        var act = () => UserContextFunction.RunAsync(db.Open(),
            "SELECT 'a' AS tenant_id, 'b' AS TENANT_ID", "@", Function, "google|42", null, CancellationToken.None);
        await act.Should().ThrowAsync<BifrostExecutionError>();
        sink.Entries.Should().ContainSingle().Which.Message.Should().Contain("appears twice");
    }

    [Fact]
    public async Task Run_ADatabaseError_IsAServerFault_WithTheCauseLoggedNotForwarded()
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();
        var act = () => UserContextFunction.RunAsync(db.Open(),
            "SELECT * FROM no_such_function_table", "@", Function, "google|42", null, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<BifrostExecutionError>()).Which;
        thrown.Message.Should().Be(UserContextFunction.WireMessage).And.NotContain("no_such_function_table");
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Level.Should().Be(LogLevel.Error);
        entry.Exception.Should().BeOfType<SqliteException>();
        entry.Message.Should().Contain(Function).And.Contain("google|42");
    }

    [Fact]
    public async Task Run_ACancelledCaller_GetsACancellation_NotAServerFault()
    {
        await using var db = await SqliteAsync();
        using var sink = new ErrorSinkCapture();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var act = () => UserContextFunction.RunAsync(db.Open(),
            "SELECT 'a' AS tenant_id", "@", Function, "google|42", null, cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        sink.Entries.Should().BeEmpty();
    }

    /// <summary>A shared-cache in-memory SQLite database kept alive for one fact.</summary>
    // ---- extra arguments (user-context-function-args) ---------------------------------------

    [Fact]
    public void Args_ParseInOrder_AndRenderAfterTheTwoFixedParameters()
    {
        var config = UserContextFunctionConfig.Parse("public.sign_in_context", PostgresDialect.Instance,
            "cookie:five_account, header:X-Five-Account, claim:amr, claim:http://schemas.example/org")!;

        config.Arguments.Select(a => a.ToString()).Should().Equal(
            "cookie:five_account", "header:X-Five-Account", "claim:amr", "claim:http://schemas.example/org");
        config.ParameterCount.Should().Be(6);
        config.CommandText(PostgresDialect.Instance).Should().Be(
            "SELECT * FROM \"public\".\"sign_in_context\"(@bifrost_user_id, @bifrost_email, " +
            "@bifrost_arg_1, @bifrost_arg_2, @bifrost_arg_3, @bifrost_arg_4)");
    }

    [Theory]
    [InlineData("query:account", "unknown source 'query'")]
    [InlineData("account", "unknown source 'account'")]
    [InlineData("cookie:", "names no cookie")]
    [InlineData("header:X Five", "not a valid header name")]
    [InlineData("cookie:five_account,,claim:amr", "empty entry")]
    public void Args_AMalformedEntry_IsRefused(string raw, string reason)
    {
        var act = () => UserContextFunctionConfig.Parse("public.sign_in_context", PostgresDialect.Instance, raw);
        act.Should().Throw<InvalidOperationException>().WithMessage($"*{reason}*");
    }

    [Fact]
    public void Args_WithoutAFunction_AreRefusedAtModelLoad()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Security.UserContextFunctionArgs, "cookie:five_account")
            .WithTable("people", t => t.WithSchema("public").WithPrimaryKey("id"))
            .Build();
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain(MetadataKeys.Security.UserContextFunctionArgs).And.Contain("is not");
    }

    [Fact]
    public void Args_AnUnknownSourceKind_FailsModelLoadUnderTheFunctionKey()
    {
        var model = DbModelTestFixture.Create()
            .WithModelMetadata(MetadataKeys.Security.UserContextFunction, "public.sign_in_context")
            .WithModelMetadata(MetadataKeys.Security.UserContextFunctionArgs, "session:account")
            .WithTable("people", t => t.WithSchema("public").WithPrimaryKey("id"))
            .Build();
        var act = () => ModelConfigValidator.Validate(model);
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain("unknown source 'session'");
    }

    [Fact]
    public async Task Run_ExtraArguments_AreBoundAsText_AndAMissingOneAsNull()
    {
        await using var db = await SqliteAsync();
        var row = await UserContextFunction.RunAsync(db.Open(),
            "SELECT @bifrost_arg_1 AS selector, @bifrost_arg_2 IS NULL AS no_header, @bifrost_arg_3 AS amr",
            "@", Function, "google|42", null, CancellationToken.None, null,
            new (string, string?)[] { ("bifrost_arg_1", "acct'; DROP TABLE people; --"), ("bifrost_arg_2", null), ("bifrost_arg_3", "pwd otp") });

        row!["selector"].Should().Be("acct'; DROP TABLE people; --", "a selector travels as a parameter value");
        row["no_header"].Should().Be(1L);
        row["amr"].Should().Be("pwd otp");
    }

    private sealed class SqliteFixture : IAsyncDisposable
    {
        private readonly string _connectionString = $"Data Source=ucf_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        private readonly SqliteConnection _keepAlive;

        public SqliteFixture()
        {
            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();
        }

        public SqliteConnection Open() => new(_connectionString);

        public async Task ExecAsync(string sql)
        {
            await using var cmd = _keepAlive.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<object?> ScalarAsync(string sql)
        {
            await using var cmd = _keepAlive.CreateCommand();
            cmd.CommandText = sql;
            return await cmd.ExecuteScalarAsync();
        }

        public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();
    }
}
