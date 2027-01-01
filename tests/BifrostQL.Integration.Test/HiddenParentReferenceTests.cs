using System.Text.Json;
using FluentAssertions;
using BifrostQL.Integration.Test.Infrastructure;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A foreign key to a hidden, tenant-filtered table is checked on a write like one to a published
/// table, on PostgreSQL and SQL Server behind the production registrar: the caller's own parent is
/// accepted, another tenant's is refused, and no field follows the link.
/// </summary>
public sealed class HiddenParentReferenceTests
{
    private static readonly Caller Ann = new("ann", "ann@example.com");

    private const string PgDdl =
        """
        CREATE TABLE people (subject text PRIMARY KEY, email text NOT NULL, account_id text NOT NULL);
        INSERT INTO people VALUES ('ann', 'ann@example.com', 'acct-a');
        CREATE TABLE customers (id int PRIMARY KEY, account_id text NOT NULL);
        INSERT INTO customers VALUES (1, 'acct-a'), (2, 'acct-b');
        CREATE TABLE orders (id int PRIMARY KEY, account_id text NOT NULL, customer_id int NULL REFERENCES customers(id));
        CREATE FUNCTION public.sign_in_context(p_subject text, p_email text)
        RETURNS TABLE (tenant_id text) LANGUAGE sql STABLE AS $fn$
          SELECT p.account_id FROM people p WHERE p.subject = p_subject AND p.email = p_email
        $fn$;
        """;

    private static readonly string[] SqlDdl =
    {
        """
        CREATE TABLE dbo.people (subject NVARCHAR(50) PRIMARY KEY, email NVARCHAR(200) NOT NULL, account_id NVARCHAR(20) NOT NULL);
        INSERT INTO dbo.people VALUES ('ann', 'ann@example.com', 'acct-a');
        CREATE TABLE dbo.customers (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL);
        INSERT INTO dbo.customers VALUES (1, 'acct-a'), (2, 'acct-b');
        CREATE TABLE dbo.orders (id INT PRIMARY KEY, account_id NVARCHAR(20) NOT NULL, customer_id INT NULL REFERENCES dbo.customers(id));
        """,
        """
        CREATE FUNCTION dbo.sign_in_context(@subject NVARCHAR(200), @email NVARCHAR(200)) RETURNS TABLE AS RETURN
          SELECT p.account_id AS tenant_id FROM dbo.people p WHERE p.subject = @subject AND p.email = @email
        """,
    };

    private static string[] Metadata(string schema) => new[]
    {
        $":root {{ user-context-function: {schema}.sign_in_context }}",
        $"{schema}.orders {{ tenant-filter: account_id }}",
        $"{schema}.customers {{ tenant-filter: account_id; visibility: hidden }}",
    };

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task A_reference_to_a_hidden_parent_is_checked(string engine)
    {
        if (engine == "postgres")
            Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        else
            Assert.SkipWhen(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        await using var host = engine == "postgres"
            ? await Host.StartPostgresAsync(PgDdl, Metadata("public"))
            : await Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));

        await host.OkAsync("mutation { orders(insert: { id: 1, customer_id: 1 }) }", Ann);

        var (_, refused) = await host.QueryAsync("mutation { orders(insert: { id: 2, customer_id: 2 }) }", Ann);
        ErrorOf(refused).Should().Be("A referenced row is not available.");
        (await host.QueryAsync("mutation { orders(update: { id: 1, customer_id: 2 }) }", Ann)).Body
            .RootElement.TryGetProperty("errors", out _).Should().BeTrue();
        Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM orders WHERE customer_id = 2")).Should().Be(0);
        Convert.ToInt64(await host.ScalarAsync("SELECT COUNT(*) FROM orders WHERE customer_id = 1")).Should().Be(1);

        var (_, linked) = await host.QueryAsync("{ orders { data { id customers { id } } } }", Ann);
        ErrorOf(linked).Should().Contain("customers", "a hidden table has no link field");
    }

    private static string? ErrorOf(JsonDocument body)
        => body.RootElement.GetProperty("errors")[0].GetProperty("message").GetString();
}
