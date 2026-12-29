using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>&lt;table&gt;_batch</c> that carries an operation id takes the set-based fast path on the
/// transaction that also writes its record. The batch and its record still commit together, a
/// retry is still answered from the record, and a refused row is still named
/// (<c>extensions.actionIndex</c>): the refused attempt rolls back whole, its claim included, and
/// the batch runs once more per row. Behind the production registrar on every engine with a bulk
/// executor.
/// </summary>
public abstract class OperationIdBulkBatchTestBase : IAsyncLifetime
{
    protected abstract TestEngine Engine { get; }
    protected abstract string Provider { get; }
    protected abstract IDbConnFactory CreateConnFactory(string connectionString);
    protected abstract void RegisterProvider();

    /// <summary>A trigger on <c>items</c> that refuses the label <c>LOUD</c> with <see cref="TriggerCode"/>.</summary>
    protected abstract string[] TriggerDdl { get; }
    protected abstract string TriggerCode { get; }

    private readonly CapturingLoggerProvider _logs = new();
    private TestDatabase? _db;
    private IDbConnFactory _connFactory = null!;
    private IHost? _host;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(Engine)) return;
        _db = await TestDatabases.CreateAsync(Engine, "opid_bulk");
        _connFactory = CreateConnFactory(_db.ConnectionString);
        foreach (var statement in new[]
                 {
                     "CREATE TABLE items (id INT NOT NULL PRIMARY KEY, label VARCHAR(50) NOT NULL, version INT NOT NULL, CONSTRAINT items_label_unique UNIQUE (label))",
                     """
                     CREATE TABLE operation_ids (
                         tenant VARCHAR(200) NOT NULL,
                         caller VARCHAR(200) NOT NULL,
                         operation_id VARCHAR(200) NOT NULL,
                         field_name VARCHAR(128) NOT NULL,
                         table_name VARCHAR(200) NOT NULL,
                         action VARCHAR(20) NOT NULL,
                         target_key VARCHAR(400) NOT NULL,
                         input_hash VARCHAR(100) NOT NULL,
                         result VARCHAR(400) NULL,
                         created_at DATETIME_TYPE NOT NULL,
                         PRIMARY KEY (tenant, caller, operation_id, field_name))
                     """.Replace("DATETIME_TYPE", TimestampType, StringComparison.Ordinal),
                     "INSERT INTO items (id, label, version) VALUES (1,'a',1),(2,'b',1),(3,'c',1),(4,'d',2)",
                 }.Concat(TriggerDdl))
            await ExecAsync(statement);

        var settings = new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $":root {{ operation-id-store: {StoreName}; db-error-passthrough: {TriggerCode} }}",
            ["Bifrost:Metadata:1"] = "*.operation_ids { visibility: hidden }",
            ["Bifrost:Metadata:2"] = "*.items { operation-id: optional; bulk-batch-threshold: 2; concurrency-token: version }",
        };
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        RegisterProvider();
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(_logs));
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(_db.ConnectionString)
                    .BindProvider(Provider));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.NameIdentifier, "u-1") }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    protected virtual string TimestampType => "TIMESTAMP";
    protected virtual string StoreName => "operation_ids";

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
        }
        if (_db is not null) await _db.DisposeAsync();
    }

    [Fact]
    public async Task A_batch_with_an_id_takes_the_fast_path_and_its_retry_replays()
    {
        Assert.SkipWhen(_host is null, "database not configured");
        const string batch =
            """
            mutation { items_batch(_operationId: "op-1", actions: [
              { update: { id: 1, label: "a2", version: 1 } },
              { update: { id: 2, label: "b2", version: 1 } },
              { insert: { id: 10, label: "new", version: 1 } }]) }
            """;

        var first = await PostAsync(batch);
        PostgresGraphQlHost.AssertNoErrors(first);
        StagedBatches().Should().Be(1, "the batch was staged and applied set-based");
        var retry = await PostAsync(batch);

        first.RootElement.GetRawText().Should().Be("""{"data":{"items_batch":3}}""");
        retry.RootElement.GetRawText().Should().Be(first.RootElement.GetRawText());
        StagedBatches().Should().Be(1, "the retry is answered from the record");
        (await StateAsync()).Should().Be("1=a2/2,2=b2/2,3=c/1,4=d/2,10=new/1");
        (await RecordsAsync()).Should().Be(1);
    }

    /// <summary>Each row is checked against the version it was read at, inside the shared statement.</summary>
    [Fact]
    public async Task Rows_read_at_different_versions_share_the_fast_path()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        PostgresGraphQlHost.AssertNoErrors(await PostAsync(
            """
            mutation { items_batch(actions: [
              { update: { id: 1, label: "a2", version: 1 } },
              { update: { id: 4, label: "d2", version: 2 } },
              { update: { id: 2, label: "b2", version: 1 } }]) }
            """));

        StagedBatches().Should().Be(1);
        (await StateAsync()).Should().Be("1=a2/2,2=b2/2,3=c/1,4=d2/3");
    }

    /// <summary>A version one above, one below or far from the stored one is stale, whatever its neighbours hold.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task A_stale_version_among_others_names_the_action(int version)
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var refused = await PostAsync(
            $$"""
            mutation { items_batch(actions: [
              { update: { id: 1, label: "a3", version: 1 } },
              { update: { id: 4, label: "d3", version: {{version}} } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(refused).GetProperty("extensions");
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(1);
        // One above the highest int is refused as a value before any version is compared.
        if (version != int.MaxValue)
            extensions.GetProperty("code").GetString().Should().Be("CONFLICT", refused.RootElement.GetRawText());
        (await StateAsync()).Should().Be("1=a/1,2=b/1,3=c/1,4=d/2");
    }

    [Fact]
    public async Task A_constraint_refusal_names_the_action_and_leaves_the_id_free()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var refused = await PostAsync(
            """
            mutation { items_batch(_operationId: "op-2", actions: [
              { insert: { id: 10, label: "x", version: 1 } },
              { insert: { id: 11, label: "y", version: 1 } },
              { insert: { id: 12, label: "x", version: 1 } }]) }
            """);

        await AssertRefusedAsync(refused, "CONFLICT", 2);

        // The refused attempts left no record, so the id still serves a different batch.
        var corrected = await PostAsync(
            """
            mutation { items_batch(_operationId: "op-2", actions: [
              { insert: { id: 10, label: "x", version: 1 } },
              { insert: { id: 11, label: "y", version: 1 } }]) }
            """);
        PostgresGraphQlHost.AssertNoErrors(corrected);
        (await RecordsAsync()).Should().Be(1);
    }

    [Fact]
    public async Task A_stale_version_names_the_action()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        // Row 4 is at version 2.
        var refused = await PostAsync(
            """
            mutation { items_batch(_operationId: "op-3", actions: [
              { update: { id: 1, label: "a3", version: 1 } },
              { update: { id: 4, label: "d3", version: 1 } }]) }
            """);

        await AssertRefusedAsync(refused, "CONFLICT", 1);
    }

    [Fact]
    public async Task A_trigger_refusal_names_the_action_even_where_it_ends_the_transaction()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var refused = await PostAsync(
            """
            mutation { items_batch(_operationId: "op-4", actions: [
              { insert: { id: 10, label: "quiet", version: 1 } },
              { insert: { id: 11, label: "LOUD", version: 1 } }]) }
            """);

        await AssertRefusedAsync(refused, "VALIDATION_FAILED", 1);
    }

    private async Task AssertRefusedAsync(JsonDocument reply, string code, int index)
    {
        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be(code, reply.RootElement.GetRawText());
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(index);
        (await StateAsync()).Should().Be("1=a/1,2=b/1,3=c/1,4=d/2", "the refused batch wrote nothing");
        (await RecordsAsync()).Should().Be(0, "a batch that fails leaves no record");
    }

    /// <summary>The batches whose staging load finished and whose set-based statements committed.</summary>
    private int StagedBatches()
        => _logs.Lines.Count(l => l.Category == "BifrostQL.BulkBatch"
            && (l.Message.Contains(" streamed ", StringComparison.Ordinal) || l.Message.Contains("with the chunked INSERT", StringComparison.Ordinal)));

    private async Task<JsonDocument> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<DbConnection> OpenAsync()
    {
        var conn = _connFactory.GetConnection();
        await conn.OpenAsync();
        return conn;
    }

    private async Task ExecAsync(string sql)
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<int> RecordsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM operation_ids";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task<string> StateAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, label, version FROM items ORDER BY id";
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add($"{reader.GetInt32(0)}={reader.GetString(1)}/{reader.GetInt32(2)}");
        return string.Join(",", rows);
    }
}

public sealed class PostgresOperationIdBulkBatchTests : OperationIdBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override string Provider => "postgres";
    protected override string StoreName => "public.operation_ids";
    protected override string TimestampType => "TIMESTAMPTZ";
    protected override string TriggerCode => "P0001";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.Ngsql.PostgresDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new BifrostQL.Ngsql.PostgresDbConnFactory(cs));

    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE FUNCTION items_quiet() RETURNS trigger LANGUAGE plpgsql AS $fn$
        BEGIN
          IF NEW.label = 'LOUD' THEN RAISE EXCEPTION 'Too loud.' USING ERRCODE = 'P0001'; END IF;
          RETURN NEW;
        END $fn$
        """,
        "CREATE TRIGGER items_quiet BEFORE INSERT OR UPDATE ON items FOR EACH ROW EXECUTE FUNCTION items_quiet()",
    };
}

public sealed class MySqlOperationIdBulkBatchTests : OperationIdBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override string Provider => "mysql";
    protected override string TimestampType => "DATETIME(6)";
    protected override string TriggerCode => "45000";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.MySql.MySqlDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new BifrostQL.MySql.MySqlDbConnFactory(cs));

    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE TRIGGER items_quiet BEFORE INSERT ON items FOR EACH ROW
        BEGIN
            IF BINARY NEW.label = 'LOUD' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Too loud.'; END IF;
        END
        """,
    };
}

public sealed class SqlServerOperationIdBulkBatchTests : OperationIdBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override string Provider => "sqlserver";
    protected override string StoreName => "dbo.operation_ids";
    protected override string TimestampType => "DATETIMEOFFSET";
    protected override string TriggerCode => "50001";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.SqlServer.SqlServerDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new BifrostQL.SqlServer.SqlServerDbConnFactory(cs));

    // A THROW inside a trigger ends the caller's transaction: no savepoint could survive it.
    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE TRIGGER items_quiet ON items AFTER INSERT, UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS (SELECT 1 FROM inserted WHERE label = 'LOUD') THROW 50001, 'Too loud.', 1;
        END
        """,
    };
}
