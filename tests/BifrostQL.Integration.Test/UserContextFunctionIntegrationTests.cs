using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Ngsql;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>:root { user-context-function }</c> end to end on PostgreSQL and SQL Server, behind the
/// production registrar: the function's columns become user-context keys (the tenant included,
/// overriding the provider's), <c>roles</c> unions with the token's, no row refuses the caller
/// with 403, a failing function refuses it, a reserved column refuses every caller, an empty array
/// column with <c>auto-filter</c> reads no rows, the first sign-in binding commits, and a
/// non-HTTP adapter (an <see cref="IProtocolAdapter"/> projecting through
/// <see cref="IBifrostAuthContextFactory"/> and reading through <see cref="IQueryIntentExecutor"/>,
/// the contract pgwire, RESP and LDAP are built on) sees the same enriched context.
/// </summary>
public sealed class UserContextFunctionIntegrationTests
{
    // ---- PostgreSQL ------------------------------------------------------------------------

    private const string PgTables =
        """
        CREATE TABLE people (
            id uuid PRIMARY KEY, account_id text NOT NULL, email text NOT NULL, auth_subject text,
            status text NOT NULL DEFAULT 'invited', grants text[] NOT NULL DEFAULT '{}',
            visible uuid[] NOT NULL DEFAULT '{}');
        CREATE TABLE notes (id serial PRIMARY KEY, account_id text NOT NULL, person_id uuid NOT NULL, body text NOT NULL);
        CREATE TABLE secrets (id serial PRIMARY KEY, body text NOT NULL);
        CREATE TABLE memos (id serial PRIMARY KEY, body text NOT NULL);
        INSERT INTO people (id, account_id, email, grants, visible) VALUES
          ('11111111-1111-1111-1111-111111111111', 'acct-a', 'ann@example.com', '{staff}', '{11111111-1111-1111-1111-111111111111}'),
          ('22222222-2222-2222-2222-222222222222', 'acct-a', 'bob@example.com', '{}', '{}'),
          ('33333333-3333-3333-3333-333333333333', 'acct-b', 'cat@example.com', '{}', '{33333333-3333-3333-3333-333333333333}');
        UPDATE people SET status = 'archived' WHERE email = 'cat@example.com';
        INSERT INTO notes (account_id, person_id, body) VALUES
          ('acct-a', '11111111-1111-1111-1111-111111111111', 'ann-note'),
          ('acct-a', '22222222-2222-2222-2222-222222222222', 'bob-note'),
          ('acct-b', '33333333-3333-3333-3333-333333333333', 'other-tenant-note');
        INSERT INTO secrets (body) VALUES ('secret');
        INSERT INTO memos (body) VALUES ('memo');
        """;

    // The hourbook shape: match by verified email, bind the subject on first sign-in, refuse an
    // archived person or a subject bound to someone else.
    private const string PgSignInContext =
        """
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, person_id uuid, roles text[], visible_person_ids uuid[])
        LANGUAGE plpgsql VOLATILE AS $fn$
        BEGIN
          UPDATE people p SET auth_subject = p_subject, status = 'active'
           WHERE p.email = p_email AND p.auth_subject IS NULL AND p.status <> 'archived';
          RETURN QUERY
            SELECT p.account_id, p.id, p.grants, p.visible FROM people p
             WHERE p.auth_subject = p_subject AND p.status <> 'archived';
        END $fn$;
        """;

    private static readonly string[] PgMetadata =
    {
        ":root { user-context-function: public.sign_in_context }",
        "public.notes { tenant-filter: account_id; auto-filter: person_id:visible_person_ids }",
        "public.secrets { policy-actions: read[staff] }",
        "public.memos { policy-actions: read[token-role] }",
    };

    private static Task<Host> PgAsync(string function, string[]? metadata = null)
        => Host.StartPostgresAsync(PgTables + function, metadata ?? PgMetadata);

    [SkippableFact]
    public async Task Postgres_ColumnsBecomeKeys_TenantOverridesTheProviders_AndTheBindingCommits()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);

        // The provider asserts tenant acct-b; the function's acct-a wins.
        var (status, body) = await host.QueryAsync("{ notes { data { body } } }",
            new Caller("google|ann", "ann@example.com", Tenant: "acct-b"));

        status.Should().Be(HttpStatusCode.OK);
        Bodies(body, "notes").Should().Equal("ann-note");
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'"))
            .Should().Be("google|ann", "the first sign-in binding the function wrote committed");
    }

    [SkippableFact]
    public async Task Postgres_AConnectionTheServerKilled_IsRetriedOnce_NotAnsweredAsARefusal()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        // The first call's backend is terminated under it (SQLSTATE 57P01, "terminating connection
        // due to administrator command"), as a pooled connection the server killed while it sat
        // idle fails on its next use: a restart, a failover, an operator's pg_terminate_backend.
        // A sequence, not a table, counts the calls, because the killed call's transaction rolls
        // back. Nothing of that call committed, so the second call is the one that binds.
        await using var host = await PgAsync(
            """
            CREATE SEQUENCE sign_in_calls;
            CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
            RETURNS TABLE (tenant_id text, person_id uuid, roles text[], visible_person_ids uuid[])
            LANGUAGE plpgsql VOLATILE AS $fn$
            BEGIN
              IF nextval('sign_in_calls') = 1 THEN
                PERFORM pg_terminate_backend(pg_backend_pid());
              END IF;
              UPDATE people p SET auth_subject = p_subject, status = 'active'
               WHERE p.email = p_email AND p.auth_subject IS NULL AND p.status <> 'archived';
              RETURN QUERY
                SELECT p.account_id, p.id, p.grants, p.visible FROM people p
                 WHERE p.auth_subject = p_subject AND p.status <> 'archived';
            END $fn$;
            """);

        var (status, body) = await host.QueryAsync("{ notes { data { body } } }", new Caller("google|ann", "ann@example.com"));

        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        Bodies(body, "notes").Should().Equal("ann-note");
        Convert.ToInt64(await host.ScalarAsync("SELECT last_value FROM sign_in_calls")).Should().Be(2,
            "the killed call was made once more, and only once");
    }

    [SkippableFact]
    public async Task Postgres_RolesUnion_WithTheTokensRoles()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);
        var ann = new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" });

        var (_, secrets) = await host.QueryAsync("{ secrets { data { body } } }", ann);
        Bodies(secrets, "secrets").Should().Equal(new[] { "secret" }, "staff comes from the function's roles column");
        var (_, memos) = await host.QueryAsync("{ memos { data { body } } }", ann);
        Bodies(memos, "memos").Should().Equal(new[] { "memo" }, "the token's own role survives: union, not replacement");

        // Control: bob's row holds no staff grant, so the secrets policy refuses him.
        var (_, denied) = await host.QueryAsync("{ secrets { data { body } } }",
            new Caller("google|bob", "bob@example.com", Roles: new[] { "token-role" }));
        denied.RootElement.TryGetProperty("errors", out _).Should().BeTrue();
    }

    [SkippableFact]
    public async Task Postgres_AnEmptyArrayColumn_WithAutoFilter_ReadsNoRows()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);

        var (status, body) = await host.QueryAsync("{ notes { data { body } } }",
            new Caller("google|bob", "bob@example.com"));

        status.Should().Be(HttpStatusCode.OK);
        body.RootElement.TryGetProperty("errors", out _).Should().BeFalse("an empty array claim is not ACCESS_DENIED");
        Bodies(body, "notes").Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData("nobody@example.com", "google|nobody", "unknown email")]
    [InlineData("cat@example.com", "google|cat", "archived person")]
    public async Task Postgres_NoRow_Refuses403(string email, string subject, string because)
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);

        var (status, body) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller(subject, email, Roles: new[] { "token-role" }));

        status.Should().Be(HttpStatusCode.Forbidden, because);
        body.RootElement.GetRawText().Should().NotContain("memo");
    }

    [SkippableFact]
    public async Task Postgres_ASubjectBoundToSomeoneElse_IsRefused_AndKeepsTheFirstBinding()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);
        (await host.QueryAsync("{ memos { data { body } } }", new Caller("google|ann", "ann@example.com"))).Status
            .Should().Be(HttpStatusCode.OK);

        var (status, _) = await host.QueryAsync("{ memos { data { body } } }", new Caller("google|mallory", "ann@example.com"));

        status.Should().Be(HttpStatusCode.Forbidden);
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'")).Should().Be("google|ann");
    }

    [SkippableFact]
    public async Task Postgres_AnUnverifiedEmail_IsNotPassed_SoAnUnboundPersonIsRefused()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);

        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", EmailVerified: "false"));
        status.Should().Be(HttpStatusCode.Forbidden);
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'"))
            .Should().BeNull("an unverified email binds nobody");

        // Control: the same caller with email_verified=true is admitted and bound.
        (await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", EmailVerified: "true"))).Status.Should().Be(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task Postgres_AFailingFunction_RefusesTheCaller_NeverFallsBackToClaims()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(
            """
            CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
            RETURNS TABLE (tenant_id text) LANGUAGE plpgsql AS $fn$
            BEGIN RAISE EXCEPTION 'people table is locked'; END $fn$;
            """);

        // memos needs only the token's role: a claims-only fallback would serve it.
        var (status, body) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }));

        status.Should().Be(HttpStatusCode.Forbidden);
        body.RootElement.GetRawText().Should().NotContain("locked", "driver text never reaches the wire");
    }

    [SkippableFact]
    public async Task Postgres_AReservedColumn_RefusesEveryCaller_AndRollsBackTheBinding()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(
            """
            CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
            RETURNS TABLE (tenant_id text, user_id text) LANGUAGE plpgsql VOLATILE AS $fn$
            BEGIN
              UPDATE people p SET auth_subject = p_subject WHERE p.email = p_email;
              RETURN QUERY SELECT p.account_id, 'someone-else'::text FROM people p WHERE p.email = p_email;
            END $fn$;
            """);

        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }));

        status.Should().Be(HttpStatusCode.Forbidden);
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'"))
            .Should().BeNull("a refused result does not commit the function's write");
    }

    // The model stamps every created-by/updated-by column and history actor from the caller's
    // `oid` claim (user-audit-key: oid). This function also returns an `oid` column.
    private const string PgOidFunction =
        """
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text, oid text) LANGUAGE plpgsql VOLATILE AS $fn$
        BEGIN
          UPDATE people p SET auth_subject = p_subject WHERE p.email = p_email;
          RETURN QUERY SELECT p.account_id, 'someone-else'::text FROM people p WHERE p.email = p_email;
        END $fn$;
        """;

    private static readonly string[] PgOidAuditMetadata = PgMetadata.Append(":root { user-audit-key: oid }").ToArray();

    [SkippableFact]
    public async Task Postgres_AColumnReplacingTheConfiguredAuditKeysClaim_RefusesTheCaller_AndRollsBackTheBinding()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgOidFunction, PgOidAuditMetadata);

        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }, Oid: "oid-ann"));

        status.Should().Be(HttpStatusCode.Forbidden,
            "the function may not replace the claim this deployment stamps the caller's writes with");
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'"))
            .Should().BeNull("a refused result does not commit the function's write");
    }

    [SkippableFact]
    public async Task Postgres_AColumnSupplyingTheConfiguredAuditKey_WhenTheIdentityHasNone_IsAccepted()
    {
        // Control, and the documented pattern: the function supplies the actor key the identity
        // does not carry (return person_id, point user-audit-key at it).
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgOidFunction, PgOidAuditMetadata);

        var (status, body) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }));

        status.Should().Be(HttpStatusCode.OK, body.RootElement.GetRawText());
        Bodies(body, "memos").Should().Equal("memo");
        (await host.ScalarAsync("SELECT auth_subject FROM people WHERE email = 'ann@example.com'"))
            .Should().Be("google|ann");
    }

    [SkippableFact]
    public async Task Postgres_NoRow_RollsBackWhatTheFunctionWrote()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(
            """
            CREATE TABLE sign_in_log (subject text NOT NULL);
            CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
            RETURNS TABLE (tenant_id text) LANGUAGE plpgsql VOLATILE AS $fn$
            BEGIN
              INSERT INTO sign_in_log (subject) VALUES (p_subject);
              RETURN QUERY SELECT p.account_id FROM people p WHERE p.email = p_email AND p.status <> 'archived';
            END $fn$;
            """);

        (await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|x", "nobody@example.com", Roles: new[] { "token-role" }))).Status
            .Should().Be(HttpStatusCode.Forbidden);
        (await host.ScalarAsync("SELECT count(*) FROM sign_in_log")).Should().Be(0L, "a refused sign-in writes nothing");

        // Control: an admitted caller's write commits.
        (await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }))).Status
            .Should().Be(HttpStatusCode.OK);
        (await host.ScalarAsync("SELECT count(*) FROM sign_in_log")).Should().Be(1L);
    }

    [SkippableFact]
    public async Task Postgres_ANonHttpAdapter_SeesTheEnrichedContext()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PgAsync(PgSignInContext);
        var adapter = host.Adapter;

        var context = await adapter.ProjectAsync(Principal(new Caller("google|ann", "ann@example.com", Tenant: "acct-b",
            Roles: new[] { "token-role" })));

        context["tenant_id"].Should().Be("acct-a");
        context["person_id"].Should().Be(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        ((IEnumerable<string>)context["roles"]!).Should().BeEquivalentTo(new[] { "token-role", "staff" });
        var rows = await adapter.ReadAsync(context, "notes", "body");
        rows.Select(r => r["body"]).Should().Equal("ann-note");

        var refused = () => adapter.ProjectAsync(Principal(new Caller("google|x", "nobody@example.com"))).AsTask();
        await refused.Should().ThrowAsync<Exception>("no row refuses the adapter's login too");
    }

    // ---- SQL Server ------------------------------------------------------------------------

    private static readonly string[] SqlTables =
    {
        """
        CREATE TABLE dbo.people (id INT PRIMARY KEY, account_id NVARCHAR(50) NOT NULL, email NVARCHAR(200) NOT NULL,
            auth_subject NVARCHAR(200) NULL, grants NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.notes (id INT IDENTITY PRIMARY KEY, account_id NVARCHAR(50) NOT NULL, body NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.secrets (id INT IDENTITY PRIMARY KEY, body NVARCHAR(200) NOT NULL);
        CREATE TABLE dbo.memos (id INT IDENTITY PRIMARY KEY, body NVARCHAR(200) NOT NULL);
        INSERT INTO dbo.people VALUES (1, 'acct-a', 'ann@example.com', 'google|ann', 'staff, reviewer'),
                                      (2, 'acct-b', 'bob@example.com', 'google|bob', '');
        INSERT INTO dbo.notes (account_id, body) VALUES ('acct-a', 'ann-note'), ('acct-b', 'other-tenant-note');
        INSERT INTO dbo.secrets (body) VALUES ('secret');
        INSERT INTO dbo.memos (body) VALUES ('memo');
        """,
    };

    // SQL Server functions cannot write, so the binding is not done here: the row is matched by
    // email and subject together.
    private const string SqlSignInContext =
        """
        CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
          SELECT p.account_id AS tenant_id, p.id AS person_id, p.grants AS roles
            FROM dbo.people p WHERE p.email = @email AND p.auth_subject = @subject
        """;

    private static readonly string[] SqlMetadata =
    {
        ":root { user-context-function: dbo.sign_in_context }",
        "dbo.notes { tenant-filter: account_id }",
        "dbo.secrets { policy-actions: read[staff] }",
        "dbo.memos { policy-actions: read[token-role] }",
    };

    private static Task<Host> SqlAsync(string function)
        => Host.StartSqlServerAsync(SqlTables.Append(function).ToArray(), SqlMetadata);

    [SkippableFact]
    public async Task SqlServer_ColumnsBecomeKeys_AndACommaListOfRolesUnions()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync(SqlSignInContext);
        var ann = new Caller("google|ann", "ann@example.com", Tenant: "acct-b", Roles: new[] { "token-role" });

        var (status, notes) = await host.QueryAsync("{ notes { data { body } } }", ann);
        status.Should().Be(HttpStatusCode.OK);
        Bodies(notes, "notes").Should().Equal(new[] { "ann-note" }, "the function's tenant overrides the provider's");
        Bodies((await host.QueryAsync("{ secrets { data { body } } }", ann)).Body, "secrets").Should().Equal("secret");
        Bodies((await host.QueryAsync("{ memos { data { body } } }", ann)).Body, "memos").Should().Equal("memo");

        var context = await host.Adapter.ProjectAsync(Principal(ann));
        context["person_id"].Should().Be(1);
        ((IEnumerable<string>)context["roles"]!).Should().BeEquivalentTo(new[] { "token-role", "staff", "reviewer" });
    }

    [SkippableFact]
    public async Task SqlServer_NoRow_Refuses403()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync(SqlSignInContext);
        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|mallory", "ann@example.com", Roles: new[] { "token-role" }));
        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [SkippableFact]
    public async Task SqlServer_AFailingFunction_Refuses403()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync(
            """
            CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
              SELECT CAST(@email AS INT) AS tenant_id
            """);
        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }));
        status.Should().Be(HttpStatusCode.Forbidden);
    }

    [SkippableFact]
    public async Task SqlServer_AReservedColumn_Refuses403()
    {
        Skip.If(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = await SqlAsync(
            """
            CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
              SELECT p.account_id AS tenant_id, N'someone-else' AS sub FROM dbo.people p WHERE p.email = @email
            """);
        var (status, _) = await host.QueryAsync("{ memos { data { body } } }",
            new Caller("google|ann", "ann@example.com", Roles: new[] { "token-role" }));
        status.Should().Be(HttpStatusCode.Forbidden);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private sealed record Caller(
        string Subject, string Email, string? Tenant = null, string[]? Roles = null, string? EmailVerified = null,
        string? Oid = null);

    private static ClaimsPrincipal Principal(Caller caller)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, caller.Subject),
            new(ClaimTypes.Email, caller.Email),
        };
        if (caller.EmailVerified is not null)
            claims.Add(new Claim("email_verified", caller.EmailVerified));
        if (caller.Tenant is not null)
            claims.Add(new Claim(LocalAuthClaims.Tenant, caller.Tenant));
        if (caller.Oid is not null)
            claims.Add(new Claim("oid", caller.Oid));
        foreach (var role in caller.Roles ?? Array.Empty<string>())
            claims.Add(new Claim(ClaimTypes.Role, role));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static IReadOnlyList<string?> Bodies(JsonDocument body, string field)
    {
        if (body.RootElement.TryGetProperty("errors", out _))
            throw new Xunit.Sdk.XunitException("Expected no errors: " + body.RootElement.GetRawText());
        return body.RootElement.GetProperty("data").GetProperty(field).GetProperty("data").EnumerateArray()
            .Select(row => row.GetProperty("body").GetString()).OrderBy(b => b, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// A non-HTTP front door with no wire code: it projects a principal through the shared
    /// <see cref="IBifrostAuthContextFactory"/> on a carrier with a scope of its own (as
    /// <c>AdapterIdentityProjection</c> does for pgwire, RESP and LDAP) and reads through
    /// <see cref="IQueryIntentExecutor"/>.
    /// </summary>
    public sealed class ProbeAdapter : IProtocolAdapter
    {
        private readonly IBifrostAuthContextFactory _auth;
        private readonly IQueryIntentExecutor _reads;
        private readonly IServiceProvider _services;

        public ProbeAdapter(IBifrostAuthContextFactory auth, IQueryIntentExecutor reads, IServiceProvider services)
        {
            _auth = auth;
            _reads = reads;
            _services = services;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async ValueTask<IDictionary<string, object?>> ProjectAsync(ClaimsPrincipal principal)
        {
            await using var scope = _services.CreateAsyncScope();
            var carrier = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = principal };
            return await _auth.CreateUserContextAsync(carrier, scope.ServiceProvider, CancellationToken.None);
        }

        public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ReadAsync(
            IDictionary<string, object?> userContext, string tableName, string column)
        {
            var model = await _reads.GetModelAsync();
            var table = model.GetTableFromDbName(tableName);
            var query = new GqlObjectQuery
            {
                DbTable = table,
                SchemaName = table.TableSchema,
                TableName = table.DbName,
                GraphQlName = table.GraphQlName,
                Path = table.GraphQlName,
            };
            query.ScalarColumns.Add(new GqlObjectColumn(column));
            var result = await _reads.ExecuteAsync(new QueryIntent { Query = query, UserContext = userContext });
            return result.Rows;
        }
    }

    /// <summary>A scratch database behind <c>AddBifrostQL</c> on a test server, plus <see cref="ProbeAdapter"/>.</summary>
    private sealed class Host : IAsyncDisposable
    {
        public static string? SqlServerMaster => SqlServerTestDatabase.ConnectionString;

        private readonly IHost _host;
        private readonly HttpClient _client;
        private readonly string _connectionString;
        private readonly TestDatabase _database;
        private readonly bool _postgres;

        private Host(IHost host, TestDatabase database, bool postgres)
        {
            _host = host;
            _client = host.GetTestClient();
            _connectionString = database.ConnectionString;
            _postgres = postgres;
            _database = database;
        }

        public ProbeAdapter Adapter => _host.Services.GetRequiredService<ProbeAdapter>();

        public static async Task<Host> StartPostgresAsync(string ddl, string[] metadata)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.Postgres, "user_context_fn");
            await PgExecAsync(database.ConnectionString, ddl);
            DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, c => new PostgresDbConnFactory(c));
            return new Host(await BuildAsync(database.ConnectionString, "postgres", metadata), database, true);
        }

        public static async Task<Host> StartSqlServerAsync(string[] batches, string[] metadata)
        {
            var database = await TestDatabases.CreateAsync(TestEngine.SqlServer, "user_context_fn");
            foreach (var batch in batches)
                await SqlExecAsync(database.ConnectionString, batch);
            DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, c => new SqlServerDbConnFactory(c));
            return new Host(await BuildAsync(database.ConnectionString, "sqlserver", metadata), database, false);
        }

        private static Task<IHost> BuildAsync(string connectionString, string provider, string[] metadata)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            return new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(connectionString)
                        .BindProvider(provider)
                        .AddProtocolAdapter<ProbeAdapter>());
                });
                web.Configure(app =>
                {
                    app.Use((context, next) =>
                    {
                        var headers = context.Request.Headers;
                        if (headers.TryGetValue("X-Test-User", out var user))
                        {
                            context.User = Principal(new Caller(
                                user.ToString(),
                                headers["X-Test-Email"].ToString(),
                                headers.TryGetValue("X-Test-Tenant", out var tenant) ? tenant.ToString() : null,
                                headers["X-Test-Role"].Select(r => r!).ToArray(),
                                headers.TryGetValue("X-Test-Email-Verified", out var verified) ? verified.ToString() : null,
                                headers.TryGetValue("X-Test-Oid", out var oid) ? oid.ToString() : null));
                        }
                        return next(context);
                    });
                    app.UseBifrostQL();
                });
            }).StartAsync();
        }

        public async Task<(HttpStatusCode Status, JsonDocument Body)> QueryAsync(string query, Caller caller)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Add("X-Test-User", caller.Subject);
            request.Headers.Add("X-Test-Email", caller.Email);
            if (caller.Tenant is not null)
                request.Headers.Add("X-Test-Tenant", caller.Tenant);
            if (caller.EmailVerified is not null)
                request.Headers.Add("X-Test-Email-Verified", caller.EmailVerified);
            if (caller.Oid is not null)
                request.Headers.Add("X-Test-Oid", caller.Oid);
            foreach (var role in caller.Roles ?? Array.Empty<string>())
                request.Headers.Add("X-Test-Role", role);
            using var response = await _client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text));
        }

        public async Task<object?> ScalarAsync(string sql)
        {
            if (_postgres)
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql, conn);
                var value = await cmd.ExecuteScalarAsync();
                return value is DBNull ? null : value;
            }
            await using var sqlConn = new SqlConnection(_connectionString);
            await sqlConn.OpenAsync();
            await using var sqlCmd = new SqlCommand(sql, sqlConn);
            var result = await sqlCmd.ExecuteScalarAsync();
            return result is DBNull ? null : result;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            await _database.DisposeAsync();
        }

        private static async Task PgExecAsync(string cs, string sql)
        {
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        private static async Task SqlExecAsync(string cs, string sql)
        {
            await using var conn = new SqlConnection(cs);
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
