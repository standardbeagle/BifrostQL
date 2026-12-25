using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.MySql;
using BifrostQL.Server;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BifrostQL.Integration.Test;

/// <summary>
/// UI-026: a duplicate email or SKU answered "A conflicting record already exists." and deleting
/// a referenced customer the generic foreign-key sentence, naming neither the field nor the
/// relationship, so the editor could not mark the field. With no <c>constraint-messages</c>
/// entry, a unique refusal now names its key's columns and a foreign-key refusal the
/// relationship, both with <c>extensions.columns</c>, on every engine the driver reports the
/// key on. A table or column the caller may not read is never named.
/// Real engines through the production registrar.
/// </summary>
public sealed class ConstraintFieldNamingTests
{
    private const string EmailTaken = "A record with this Email already exists.";
    private const string RegionCodeTaken = "A record with this Region and Code already exists.";
    // UI review R1-21: one sentence served both sides with raw table names ("each orders
    // record's customer_id"). Each side now has its own, in the editor's labels.
    private const string MissingCustomer = "Customer ID must match an existing Customers record.";
    private const string CustomerStillReferenced =
        "This Customers record is still referenced by Orders (Customer ID). Delete or reassign those Orders first.";

    private const string InsertDuplicateEmail = "mutation { customers(insert: { id: 2, email: \"a@x\", region: \"s\", code: \"c2\" }) }";
    private const string InsertDuplicateRegionCode = "mutation { customers(insert: { id: 3, email: \"b@x\", region: \"n\", code: \"c1\" }) }";
    private const string InsertMissingCustomer = "mutation { orders(insert: { id: 2, customer_id: 99 }) }";
    private const string DeleteReferencedCustomer = "mutation { customers(delete: { id: 1 }) }";

    // ---- PostgreSQL ---------------------------------------------------------------------------

    private const string PgDdl =
        """
        CREATE TABLE customers (id INT PRIMARY KEY, email VARCHAR(100) NOT NULL CONSTRAINT customers_email_key UNIQUE,
            region VARCHAR(10) NOT NULL, code VARCHAR(10) NOT NULL, CONSTRAINT customers_region_code UNIQUE (region, code));
        CREATE TABLE orders (id INT PRIMARY KEY, customer_id INT NOT NULL CONSTRAINT orders_customer_fk REFERENCES customers (id));
        CREATE TABLE secrets (id INT PRIMARY KEY);
        CREATE TABLE notes (id INT PRIMARY KEY, secret_id INT NOT NULL CONSTRAINT notes_secret_fk REFERENCES secrets (id));
        INSERT INTO customers VALUES (1, 'a@x', 'n', 'c1'); INSERT INTO orders VALUES (1, 1);
        """;

    private static readonly string[] PgMetadata = { "public.secrets { policy-actions: read[staff] }" };

    [SkippableFact]
    public async Task Postgres_unique_and_foreign_key_refusals_name_their_fields()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("constraint field naming", PgDdl, PgMetadata);

        AssertNamed(await host.PostAsync(InsertDuplicateEmail), EmailTaken, BifrostExecutionError.ConflictCode, "email");
        AssertNamed(await host.PostAsync(InsertDuplicateRegionCode), RegionCodeTaken, BifrostExecutionError.ConflictCode, "region", "code");
        AssertNamed(await host.PostAsync(InsertMissingCustomer), MissingCustomer, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
        AssertNamed(await host.PostAsync(DeleteReferencedCustomer), CustomerStillReferenced, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
    }

    [SkippableFact]
    public async Task Postgres_a_table_the_caller_cannot_read_is_never_named()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("constraint field naming", PgDdl, PgMetadata);
        const string insert = "mutation { notes(insert: { id: 1, secret_id: 99 }) }";

        // secrets is read[staff]: an anonymous caller gets the generic answer, no names.
        var hidden = PostgresGraphQlHost.FirstError(await host.PostAsync(insert));
        hidden.GetProperty("message").GetString().Should().Be(BifrostExecutionError.ForeignKeyViolationMessage, hidden.GetRawText());
        hidden.GetProperty("extensions").TryGetProperty("columns", out _).Should().BeFalse();
        hidden.GetRawText().Should().NotContainEquivalentOf("secrets");

        // Control: the same refusal to a caller who may read secrets names it.
        AssertNamed(await host.PostAsync(insert, "u1", "staff"),
            "Secret ID must match an existing Secrets record.",
            BifrostExecutionError.ForeignKeyViolationCode, "secret_id");
    }

    // ---- SQL Server: a UNIQUE constraint (2627) and a unique index (2601) ---------------------

    private static readonly string[] SqlBatches =
    {
        """
        CREATE TABLE customers (id INT PRIMARY KEY, email NVARCHAR(100) NOT NULL CONSTRAINT uq_customers_email UNIQUE,
            region NVARCHAR(10) NOT NULL, code NVARCHAR(10) NOT NULL);
        CREATE UNIQUE INDEX ux_customers_region_code ON customers (region, code);
        CREATE TABLE orders (id INT PRIMARY KEY, customer_id INT NOT NULL CONSTRAINT fk_orders_customer REFERENCES customers (id));
        INSERT INTO customers VALUES (1, N'a@x', N'n', N'c1'); INSERT INTO orders VALUES (1, 1);
        """,
    };

    [SkippableFact]
    public async Task SqlServer_unique_and_foreign_key_refusals_name_their_fields()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("constraint field naming", SqlBatches, Array.Empty<string>());

        AssertNamed(await host.PostAsync(InsertDuplicateEmail), EmailTaken, BifrostExecutionError.ConflictCode, "email");
        AssertNamed(await host.PostAsync(InsertDuplicateRegionCode), RegionCodeTaken, BifrostExecutionError.ConflictCode, "region", "code");
        AssertNamed(await host.PostAsync(InsertMissingCustomer), MissingCustomer, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
        AssertNamed(await host.PostAsync(DeleteReferencedCustomer), CustomerStillReferenced, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
    }

    // ---- MySQL --------------------------------------------------------------------------------

    private static readonly string[] MySqlDdl =
    {
        """
        CREATE TABLE customers (id INT PRIMARY KEY, email VARCHAR(100) NOT NULL, region VARCHAR(10) NOT NULL, code VARCHAR(10) NOT NULL,
            CONSTRAINT uq_customers_email UNIQUE (email), CONSTRAINT uq_customers_region_code UNIQUE (region, code))
        """,
        "CREATE TABLE orders (id INT PRIMARY KEY, customer_id INT NOT NULL, CONSTRAINT fk_orders_customer FOREIGN KEY (customer_id) REFERENCES customers (id))",
        "INSERT INTO customers VALUES (1, 'a@x', 'n', 'c1')",
        "INSERT INTO orders VALUES (1, 1)",
    };

    [SkippableFact]
    public async Task MySql_unique_and_foreign_key_refusals_name_their_fields()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "constraint field naming");
        foreach (var sql in MySqlDdl)
            await db.ExecuteAsync(sql);
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        await using var host = await Host.StartAsync("mysql", db.ConnectionString);

        AssertNamed(await host.PostAsync(InsertDuplicateEmail), EmailTaken, BifrostExecutionError.ConflictCode, "email");
        AssertNamed(await host.PostAsync(InsertDuplicateRegionCode), RegionCodeTaken, BifrostExecutionError.ConflictCode, "region", "code");
        AssertNamed(await host.PostAsync(InsertMissingCustomer), MissingCustomer, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
        AssertNamed(await host.PostAsync(DeleteReferencedCustomer), CustomerStillReferenced, BifrostExecutionError.ForeignKeyViolationCode, "customer_id");
    }

    // ---- SQLite: its message names a unique violation's columns ------------------------------

    [Fact]
    public async Task Sqlite_unique_refusals_name_their_fields()
    {
        var path = Path.Join(Path.GetTempPath(), $"bifrost-naming-{Guid.NewGuid():N}.db");
        try
        {
            await using (var setup = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await setup.OpenAsync();
                await using var command = setup.CreateCommand();
                command.CommandText =
                    """
                    CREATE TABLE customers (id INT PRIMARY KEY, email TEXT NOT NULL UNIQUE, region TEXT NOT NULL, code TEXT NOT NULL,
                        UNIQUE (region, code));
                    CREATE TABLE orders (id INT PRIMARY KEY, customer_id INTEGER NOT NULL REFERENCES customers (id));
                    INSERT INTO customers VALUES (1, 'a@x', 'n', 'c1'); INSERT INTO orders VALUES (1, 1);
                    """;
                await command.ExecuteNonQueryAsync();
            }
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            await using var host = await Host.StartAsync("sqlite", $"Data Source={path};Pooling=False");

            AssertNamed(await host.PostAsync(InsertDuplicateEmail), EmailTaken, BifrostExecutionError.ConflictCode, "email");
            AssertNamed(await host.PostAsync(InsertDuplicateRegionCode), RegionCodeTaken, BifrostExecutionError.ConflictCode, "region", "code");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private static void AssertNamed(JsonDocument reply, string sentence, string code, params string[] columns)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(sentence, error.GetRawText());
        var extensions = error.GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(code);
        extensions.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal(columns);
    }

    /// <summary>A BifrostQL server over <paramref name="connectionString"/>, through <c>AddBifrostQL</c>.</summary>
    internal sealed class Host : IAsyncDisposable
    {
        private readonly IHost _host;
        private readonly HttpClient _client;

        private Host(IHost host)
        {
            _host = host;
            _client = host.GetTestClient();
        }

        public static async Task<Host> StartAsync(string provider, string connectionString, params string[] metadata)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            };
            for (var i = 0; i < metadata.Length; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(options => options
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString(connectionString)
                        .BindProvider(provider));
                });
                web.Configure(app => app.UseBifrostQL());
            }).StartAsync();
            return new Host(host);
        }

        public async Task<JsonDocument> PostAsync(string query)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _client.SendAsync(request);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
        }
    }
}
