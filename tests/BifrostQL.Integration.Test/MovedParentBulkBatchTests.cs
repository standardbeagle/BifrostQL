using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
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
/// A set-based batch judges every row's parents before it writes any. When a trigger on the written
/// table then moves a parent to another tenant, a later row that names it is refused, as it is row
/// by row, on every engine with a bulk executor.
/// </summary>
public abstract class MovedParentBulkBatchTestBase : IAsyncLifetime
{
    protected abstract TestEngine Engine { get; }
    protected abstract string Provider { get; }
    protected abstract string UuidType { get; }
    protected abstract IDbConnFactory CreateConnFactory(string connectionString);
    protected abstract void RegisterProvider();

    /// <summary>After an insert into <c>handovers</c>, moves its locker to <c>to_tenant</c> where that is set.</summary>
    protected abstract string[] TriggerDdl { get; }

    private const string Cabinet = "0b8f4e0a-3c59-4c55-9f0e-6b1f7a1d2c01";

    private readonly CapturingLoggerProvider _logs = new();
    private TestDatabase? _db;
    private IDbConnFactory _connFactory = null!;
    private IHost? _host;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(Engine)) return;
        _db = await TestDatabases.CreateAsync(Engine, "moved_parent");
        _connFactory = CreateConnFactory(_db.ConnectionString);
        foreach (var statement in new[]
                 {
                     "CREATE TABLE lockers (id INT NOT NULL PRIMARY KEY, tenant_id VARCHAR(20) NOT NULL)",
                     """
                     CREATE TABLE handovers (
                         id INT NOT NULL PRIMARY KEY, tenant_id VARCHAR(20) NOT NULL, locker_id INT NOT NULL,
                         to_tenant VARCHAR(20) NULL, FOREIGN KEY (locker_id) REFERENCES lockers (id))
                     """,
                     "INSERT INTO lockers (id, tenant_id) VALUES (1, 'a'), (2, 'a'), (3, 'a')",
                     $"CREATE TABLE cabinets (id {UuidType} NOT NULL PRIMARY KEY, tenant_id VARCHAR(20) NOT NULL)",
                     $"""
                     CREATE TABLE placements (
                         id INT NOT NULL PRIMARY KEY, tenant_id VARCHAR(20) NOT NULL, cabinet_id {UuidType} NOT NULL,
                         FOREIGN KEY (cabinet_id) REFERENCES cabinets (id))
                     """,
                     $"INSERT INTO cabinets (id, tenant_id) VALUES ('{Cabinet}', 'a')",
                 }.Concat(TriggerDdl))
            await ExecAsync(statement);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = "*.lockers { tenant-filter: tenant_id }",
            ["Bifrost:Metadata:1"] = "*.handovers { tenant-filter: tenant_id; bulk-batch-threshold: 2 }",
            ["Bifrost:Metadata:2"] = "*.cabinets { tenant-filter: tenant_id }",
            ["Bifrost:Metadata:3"] = "*.placements { tenant-filter: tenant_id; bulk-batch-threshold: 2 }",
        }).Build();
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
                        new[] { new Claim(ClaimTypes.NameIdentifier, "u-1"), new Claim(LocalAuthClaims.Tenant, "a") }, "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
        _client = _host.GetTestClient();
    }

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
    public async Task A_row_that_names_a_parent_an_earlier_row_moved_is_refused()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var reply = await PostAsync("""
            mutation { handovers_batch(actions: [
              { insert: { id: 10, locker_id: 1, to_tenant: "b" } },
              { insert: { id: 11, locker_id: 2, to_tenant: null } },
              { insert: { id: 12, locker_id: 1, to_tenant: null } }]) }
            """);

        var extensions = PostgresGraphQlHost.FirstError(reply).GetProperty("extensions");
        extensions.GetProperty("code").GetString().Should().Be("ACCESS_DENIED", reply.RootElement.GetRawText());
        extensions.GetProperty("actionIndex").GetInt32().Should().Be(2);
        StagedBatches().Should().Be(1, "the batch was first tried set-based");
        (await CountAsync("SELECT COUNT(*) FROM handovers")).Should().Be(0);
        (await CountAsync("SELECT COUNT(*) FROM lockers WHERE tenant_id = 'a'")).Should().Be(3);
    }

    [Fact]
    public async Task A_parent_no_later_row_names_may_move()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        PostgresGraphQlHost.AssertNoErrors(await PostAsync("""
            mutation { handovers_batch(actions: [
              { insert: { id: 10, locker_id: 1, to_tenant: null } },
              { insert: { id: 11, locker_id: 1, to_tenant: "b" } }]) }
            """));

        (await CountAsync("SELECT COUNT(*) FROM handovers")).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM lockers WHERE tenant_id = 'b'")).Should().Be(1);
    }

    [Fact]
    public async Task Parents_that_stay_are_written_set_based()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        PostgresGraphQlHost.AssertNoErrors(await PostAsync("""
            mutation { handovers_batch(actions: [
              { insert: { id: 10, locker_id: 1, to_tenant: null } },
              { insert: { id: 11, locker_id: 2, to_tenant: null } }]) }
            """));

        StagedBatches().Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM handovers WHERE tenant_id = 'a'")).Should().Be(2);
    }

    /// <summary>The database, not Bifrost, refuses the value when the parent is looked up by it.</summary>
    [Fact]
    public async Task A_malformed_reference_names_its_action()
    {
        Assert.SkipWhen(_host is null, "database not configured");

        var reply = await PostAsync($$"""
            mutation { placements_batch(actions: [
              { insert: { id: 1, cabinet_id: "{{Cabinet}}" } }, { insert: { id: 2, cabinet_id: "nope" } }]) }
            """);

        PostgresGraphQlHost.FirstError(reply).GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM placements")).Should().Be(0);
    }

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

    private async Task<int> CountAsync(string sql)
    {
        await using var conn = await OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}

public sealed class PostgresMovedParentBulkBatchTests : MovedParentBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override string UuidType => "uuid";
    protected override string Provider => "postgres";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.Ngsql.PostgresDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.PostgreSql, cs => new BifrostQL.Ngsql.PostgresDbConnFactory(cs));

    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE FUNCTION move_locker() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN UPDATE lockers SET tenant_id = NEW.to_tenant WHERE id = NEW.locker_id; RETURN NULL; END $$
        """,
        "CREATE TRIGGER handovers_move AFTER INSERT ON handovers FOR EACH ROW WHEN (NEW.to_tenant IS NOT NULL) EXECUTE FUNCTION move_locker()",
    };
}

public sealed class MySqlMovedParentBulkBatchTests : MovedParentBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override string UuidType => "char(36)";
    protected override string Provider => "mysql";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.MySql.MySqlDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new BifrostQL.MySql.MySqlDbConnFactory(cs));

    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE TRIGGER handovers_move AFTER INSERT ON handovers FOR EACH ROW
        BEGIN
            IF NEW.to_tenant IS NOT NULL THEN UPDATE lockers SET tenant_id = NEW.to_tenant WHERE id = NEW.locker_id; END IF;
        END
        """,
    };
}

public sealed class SqlServerMovedParentBulkBatchTests : MovedParentBulkBatchTestBase
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override string UuidType => "uniqueidentifier";
    protected override string Provider => "sqlserver";
    protected override IDbConnFactory CreateConnFactory(string connectionString) => new BifrostQL.SqlServer.SqlServerDbConnFactory(connectionString);
    protected override void RegisterProvider()
        => DbConnFactoryResolver.Register(BifrostDbProvider.SqlServer, cs => new BifrostQL.SqlServer.SqlServerDbConnFactory(cs));

    protected override string[] TriggerDdl => new[]
    {
        """
        CREATE TRIGGER handovers_move ON handovers AFTER INSERT AS
        BEGIN
            SET NOCOUNT ON;
            UPDATE l SET tenant_id = i.to_tenant FROM lockers l JOIN inserted i ON i.locker_id = l.id WHERE i.to_tenant IS NOT NULL;
        END
        """,
    };
}
