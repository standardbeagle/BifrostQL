using System.Text.Json;
using BifrostQL.Core.Resolvers;
using Microsoft.Extensions.DependencyInjection;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>policy-self-deny</c> end to end on PostgreSQL and SQL Server, behind the production
/// registrar, on a table that also has a tenant filter and a concurrency token. ann (an admin,
/// <c>auth_subject = 'ann'</c>) may not change <c>access_level</c> on her own row. Rows: #1 ann,
/// #2 bob, #3 a person who has never signed in (<c>auth_subject</c> NULL), #4 another tenant's
/// row whose <c>auth_subject</c> is also 'ann'. <c>seats</c> lists its only writable column, so
/// <c>_can.update</c> is false on ann's own seat.
/// </summary>
public sealed class SelfDenyIntegrationTests
{
    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context; policy-admin-role: admin }}",
        $"{schema}.people {{ tenant-filter: account_id; policy-actions: read,update; policy-self-deny: access_level; " +
        "policy-self-column: auth_subject; concurrency-token: version }",
        $"{schema}.seats {{ policy-actions: read,update; policy-self-deny: seat_level; policy-self-column: auth_subject }}",
    };

    private const string PgDdl =
        """
        CREATE TABLE people (id int PRIMARY KEY, account_id text NOT NULL, email text NOT NULL, auth_subject text NULL,
            access_level text NOT NULL, version int NOT NULL);
        INSERT INTO people VALUES
          (1, 'acct-a', 'ann@example.com', 'ann', 'admin', 1),
          (2, 'acct-a', 'bob@example.com', 'bob', 'member', 1),
          (3, 'acct-a', 'new@example.com', NULL, 'member', 1),
          (4, 'acct-b', 'ann@other.example', 'ann', 'member', 1);
        CREATE TABLE seats (id int PRIMARY KEY, auth_subject text NULL, seat_level text NOT NULL);
        INSERT INTO seats VALUES (1, 'ann', 'owner'), (2, 'bob', 'member');
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, roles text[]) LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id, ARRAY[p.access_level] FROM people p WHERE p.auth_subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static readonly string[] SqlDdl =
    {
        """
        CREATE TABLE dbo.people (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, email NVARCHAR(200) NOT NULL,
            auth_subject NVARCHAR(200) NULL, access_level NVARCHAR(20) NOT NULL, version INT NOT NULL);
        INSERT INTO dbo.people VALUES
          (1, 'acct-a', 'ann@example.com', 'ann', 'admin', 1),
          (2, 'acct-a', 'bob@example.com', 'bob', 'member', 1),
          (3, 'acct-a', 'new@example.com', NULL, 'member', 1),
          (4, 'acct-b', 'ann@other.example', 'ann', 'member', 1);
        CREATE TABLE dbo.seats (id INT PRIMARY KEY, auth_subject NVARCHAR(200) NULL, seat_level NVARCHAR(20) NOT NULL);
        INSERT INTO dbo.seats VALUES (1, 'ann', 'owner'), (2, 'bob', 'member');
        """,
        """
        CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
          SELECT p.account_id AS tenant_id, p.access_level AS roles
            FROM dbo.people p WHERE p.auth_subject = @subject AND p.email = @email
        """,
    };

    private static readonly Caller Ann = new("ann", "ann@example.com");

    [SkippableFact]
    public async Task Postgres_SelfDeny_RefusesOwnRow_AllowsANullSelfRow_AndCanAgrees()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(PgDdl, Metadata("public"));
        await AssertSelfDeny(host);
    }

    [SkippableFact]
    public async Task SqlServer_SelfDeny_RefusesOwnRow_AllowsANullSelfRow_AndCanAgrees()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));
        await AssertSelfDeny(host);
    }

    private static async Task AssertSelfDeny(Host host)
    {
        async Task<JsonElement> Run(string query)
        {
            var (_, body) = await host.QueryAsync(query, Ann);
            return body.RootElement.Clone();
        }
        static string? Code(JsonElement body)
            => body.TryGetProperty("errors", out var errors)
                ? errors[0].GetProperty("extensions").GetProperty("code").GetString()
                : null;

        // _can first, so it answers for the rows as seeded. Every row is updatable, ann's own
        // included: the write refuses only an update of access_level (or the self column) there,
        // and her update of email lands below. Row 4 is another tenant's.
        var can = await Run("{ people(sort: [id_asc]) { data { id _can { update delete } } } }");
        can.TryGetProperty("errors", out _).Should().BeFalse(can.GetRawText());
        can.GetProperty("data").GetProperty("people").GetProperty("data").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("_can").GetProperty("update").GetBoolean())
            .Should().Equal(new Dictionary<int, bool> { [1] = true, [2] = true, [3] = true });

        // On seats the listed column is the only one an update could set besides the self column,
        // so no update of ann's own seat can land: _can says false there, and the write agrees.
        var seats = await Run("{ seats(sort: [id_asc]) { data { id _can { update } } } }");
        seats.TryGetProperty("errors", out _).Should().BeFalse(seats.GetRawText());
        seats.GetProperty("data").GetProperty("seats").GetProperty("data").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("_can").GetProperty("update").GetBoolean())
            .Should().Equal(new Dictionary<int, bool> { [1] = false, [2] = true });
        var ownSeat = await Run("mutation { seats(update: { id: 1, seat_level: \"member\" }) }");
        Code(ownSeat).Should().Be(BifrostExecutionError.AccessDeniedCode, ownSeat.GetRawText());

        // Own row: ACCESS_DENIED with the self-deny message, not the concurrency CONFLICT a
        // zero-row write on a token table answers.
        var own = await Run("mutation { people(update: { id: 1, access_level: \"member\", version: 1 }) }");
        Code(own).Should().Be(BifrostExecutionError.AccessDeniedCode, own.GetRawText());
        own.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("The caller may not change these fields on their own row.");

        // A NULL self column is nobody's own row: the write lands.
        var unclaimed = await Run("mutation { people(update: { id: 3, access_level: \"admin\", version: 1 }) }");
        unclaimed.TryGetProperty("errors", out _).Should().BeFalse(unclaimed.GetRawText());

        // ...but ann may not then take that row over: writing the self column to her own subject
        // would leave her owning a row whose access_level she just chose.
        var claim = await Run("mutation { people(update: { id: 3, auth_subject: \"ann\", version: 2 }) }");
        Code(claim).Should().Be(BifrostExecutionError.AccessDeniedCode, claim.GetRawText());
        claim.GetProperty("errors")[0].GetProperty("message").GetString()
            .Should().Be("The caller may not change these fields on their own row.");
        Convert.ToInt32(await host.ScalarAsync("SELECT COUNT(*) FROM people WHERE auth_subject = 'ann' AND account_id = 'acct-a'"))
            .Should().Be(1);
        // Control: binding the row to someone else is an ordinary update.
        var assign = await Run("mutation { people(update: { id: 3, auth_subject: \"carol\", version: 2 }) }");
        assign.TryGetProperty("errors", out _).Should().BeFalse(assign.GetRawText());
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE id = 3")).Should().Be("carol");

        var bob =await Run("mutation { people(update: { id: 2, access_level: \"admin\", version: 1 }) }");
        bob.TryGetProperty("errors", out _).Should().BeFalse(bob.GetRawText());

        // A stale token on a row the caller may write still answers CONFLICT.
        Code(await Run("mutation { people(update: { id: 2, access_level: \"member\", version: 1 }) }"))
            .Should().Be(BifrostExecutionError.ConflictCode);

        // Another tenant's row with ann's subject reads exactly like a key that does not exist
        // (the token table's zero-row CONFLICT), never like her own row's refusal.
        var otherTenant = await Run("mutation { people(update: { id: 4, access_level: \"admin\", version: 1 }) }");
        var missing = await Run("mutation { people(update: { id: 999, access_level: \"admin\", version: 1 }) }");
        otherTenant.GetProperty("errors").GetRawText().Should().Be(missing.GetProperty("errors").GetRawText());
        Code(otherTenant).Should().Be(BifrostExecutionError.ConflictCode);

        // Ann may still change her own row's other columns.
        var email = await Run("mutation { people(update: { id: 1, email: \"ann@example.com\", version: 1 }) }");
        email.TryGetProperty("errors", out _).Should().BeFalse(email.GetRawText());

        (await host.ScalarAsync("SELECT access_level FROM people WHERE id = 1")).Should().Be("admin");
        (await host.ScalarAsync("SELECT access_level FROM people WHERE id = 3")).Should().Be("admin");
        (await host.ScalarAsync("SELECT access_level FROM people WHERE id = 4")).Should().Be("member");
    }

    // ---- policy-self-deny on insert ----

    private static string[] InsertMetadata(string schema) => new[]
    {
        $"{schema}.badges {{ policy-actions: read,create,update,delete; policy-self-deny: level; policy-self-column: owner_subject }}",
    };

    private const string PgInsertDdl =
        """
        CREATE TABLE badges (id serial PRIMARY KEY, owner_subject text NULL, level text NULL, name text NOT NULL);
        """;

    private static readonly string[] SqlInsertDdl =
    {
        """
        CREATE TABLE dbo.badges (id INT IDENTITY(1,1) PRIMARY KEY, owner_subject NVARCHAR(200) NULL,
            level NVARCHAR(20) NULL, name NVARCHAR(50) NOT NULL);
        """,
    };

    [SkippableFact]
    public async Task Postgres_SelfDeny_RefusesInsertingTheOwnRowWithAProtectedField_OnEveryInsertPath()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await Host.StartPostgresAsync(PgInsertDdl, InsertMetadata("public"));
        await AssertSelfDenyInsert(host);
    }

    [SkippableFact]
    public async Task SqlServer_SelfDeny_RefusesInsertingTheOwnRowWithAProtectedField_OnEveryInsertPath()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await Host.StartSqlServerAsync(SqlInsertDdl, InsertMetadata("dbo"));
        await AssertSelfDenyInsert(host);
    }

    /// <summary>
    /// ann (user id 'ann') inserts badges through the single insert, <c>_batch</c>, <c>save</c>,
    /// upsert and the intent executor the adapters write through. Each own row carrying a
    /// <c>level</c> is refused with the self-deny message and rolls back; rows for someone else
    /// and her own rows with no level land. Keys are database identities, read back after the
    /// INSERT.
    /// </summary>
    private static async Task AssertSelfDenyInsert(Host host)
    {
        const string message = "The caller may not change these fields on their own row.";
        async Task<long> Count(string where)
            => Convert.ToInt64(await host.ScalarAsync($"SELECT COUNT(*) FROM badges WHERE {where}"));

        await host.DeniedAsync("mutation { badges(insert: { owner_subject: \"ann\", level: \"admin\", name: \"x-single\" }) }", Ann, message);
        await host.DeniedAsync(
            "mutation { badges_batch(actions: [{ insert: { owner_subject: \"bob\", level: \"admin\", name: \"x-batch-1\" } }, " +
            "{ insert: { owner_subject: \"ann\", level: \"admin\", name: \"x-batch-2\" } }]) }", Ann, message);
        await host.DeniedAsync("mutation { badges(save: { owner_subject: \"ann\", level: \"admin\", name: \"x-save\" }) }", Ann, message);
        await host.DeniedAsync("mutation { badges(upsert: { owner_subject: \"ann\", level: \"admin\", name: \"x-upsert\" }) }", Ann, message);
        var refused = () => host.Services.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "badges",
            Action = MutationIntentAction.Insert,
            Data = new Dictionary<string, object?> { ["owner_subject"] = "ann", ["level"] = "admin", ["name"] = "x-intent" },
            UserContext = new Dictionary<string, object?> { ["user_id"] = "ann", ["roles"] = new[] { "member" } },
        });
        (await refused.Should().ThrowAsync<BifrostExecutionError>())
            .Which.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
        (await Count("name LIKE 'x-%'")).Should().Be(0, "every refused insert rolled back, the batch's first row too");

        // Controls: a protected value on someone else's row, and her own row without one.
        await host.OkAsync("mutation { badges(insert: { owner_subject: \"bob\", level: \"admin\", name: \"bob\" }) }", Ann);
        await host.OkAsync("mutation { badges(insert: { owner_subject: \"ann\", name: \"mine\" }) }", Ann);
        (await Count("name IN ('bob', 'mine')")).Should().Be(2);
    }
}
