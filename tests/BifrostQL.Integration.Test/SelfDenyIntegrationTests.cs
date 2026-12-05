using System.Text.Json;
using BifrostQL.Core.Resolvers;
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
/// row whose <c>auth_subject</c> is also 'ann'.
/// </summary>
public sealed class SelfDenyIntegrationTests
{
    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context; policy-admin-role: admin }}",
        $"{schema}.people {{ tenant-filter: account_id; policy-actions: read,update; policy-self-deny: access_level; " +
        "policy-self-column: auth_subject; concurrency-token: version }",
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

        // _can first, so it answers for the rows as seeded: ann's own row is not updatable, the
        // never-signed-in person's row (NULL self column) and bob's are. Row 4 is another tenant's.
        var can = await Run("{ people(sort: [id_asc]) { data { id _can { update delete } } } }");
        can.TryGetProperty("errors", out _).Should().BeFalse(can.GetRawText());
        can.GetProperty("data").GetProperty("people").GetProperty("data").EnumerateArray()
            .ToDictionary(r => r.GetProperty("id").GetInt32(), r => r.GetProperty("_can").GetProperty("update").GetBoolean())
            .Should().Equal(new Dictionary<int, bool> { [1] = false, [2] = true, [3] = true });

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
}
