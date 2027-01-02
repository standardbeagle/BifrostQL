using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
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
/// A record answers only the operation id, caller and tenant it was written under, character for character, whatever
/// the collation of the store table compares as equal.
/// </summary>
public abstract class OperationIdKeyDialectTestBase
{
    private const string Endpoint = "/graphql";

    protected abstract bool Available { get; }
    protected abstract string Provider { get; }
    protected abstract string Schema { get; }
    protected abstract string Identity { get; }
    /// <summary>The column types of a store that names no collation: ids, names, long text, time.</summary>
    protected abstract (string Id, string Field, string Text, string Time) Plain { get; }
    /// <summary>An addition to a key column that makes it compare loosely, or exactly.</summary>
    protected abstract string Loose { get; }
    protected abstract string Exact { get; }
    /// <summary>A word only the guide's CREATE TABLE, and only its ALTER TABLE, for this database holds.</summary>
    protected virtual (string Create, string Alter)? GuideMarks => null;
    /// <summary>Whether '=' ignores trailing spaces even under an exact collation.</summary>
    protected virtual bool IgnoresTrailingSpace => false;

    protected abstract Task<string> CreateDatabaseAsync();
    protected abstract Task DropDatabaseAsync();
    protected abstract IDbConnFactory Connect(string connectionString);

    public static TheoryData<string> Stores => new("default", "loose", "exact", "guide", "altered", "altered guide");

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task ARecord_AnswersOnlyTheKeyItWasWrittenUnder(string store)
    {
        Assert.SkipUnless(Available, "test database environment variable not set");
        var connectionString = await CreateDatabaseAsync();
        var connections = Connect(connectionString);
        try
        {
            Assert.SkipWhen(store is "guide" or "altered" or "altered guide" && GuideMarks is null, "the guide names no collation here");
            var (id, field, text, time) = Plain;
            var addition = store switch { "loose" => Loose, "exact" => Exact, _ => "" };
            await ExecAsync($"CREATE TABLE notes (id {Identity}, title {field} NOT NULL)");
            await ExecAsync(store is "guide" or "altered guide"
                // "altered guide" starts from the same table without its collations.
                ? Regex.Replace(GuideSql(GuideMarks!.Value.Create), store == "guide" ? "(?!)" : "( CHARACTER SET utf8mb4)? COLLATE \\w+", "")
                : $"CREATE TABLE operation_ids (tenant {id}{addition} NOT NULL, caller {id}{addition} NOT NULL, operation_id {id}{addition} NOT NULL, " +
                  $"field_name {field} NOT NULL, table_name {id} NOT NULL, action {field} NOT NULL, target_key {text} NOT NULL, " +
                  $"input_hash {field} NOT NULL, result {text} NULL, created_at {time} NOT NULL, PRIMARY KEY (tenant, caller, operation_id, field_name))");
            if (store is "altered" or "altered guide")
            {
                await ExecAsync("INSERT INTO operation_ids VALUES ('t', 'c', 'o', 'f', 'notes', 'insert', '{}', 'h', '1', '2027-01-01')");
                await ExecAsync(GuideSql(GuideMarks!.Value.Alter));
                (await CountAsync("SELECT COUNT(*) FROM operation_ids")).Should().Be(1, "the records stay");
            }
            using var host = await StartAsync(connectionString);
            using var client = host.GetTestClient();
            var intents = host.Services.GetRequiredService<IMutationIntentExecutor>();

            var observed = new List<string>();
            var wrong = 0;
            var run = 0;
            foreach (var (difference, first, second) in new[]
                     {
                         ("case", "anna", "Anna"), ("accent", "jose", "jos\u00e9"), ("trailing space", "ben", "ben "),
                     })
                foreach (var part in new[] { "caller", "operation id", "tenant" })
                    foreach (var path in new[] { "insert", "batch", "intent" })
                        foreach (var sameRequest in new[] { true, false })
                        {
                            var title = $"t{++run}";
                            string Of(string which, string value) => part == which ? value : $"same{run}";
                            (string Tenant, string Caller, string Id) Key(string value)
                                => (Of("tenant", value), Of("caller", value), Of("operation id", value) + (part == "operation id" ? "" : "-op"));

                            var one = await WriteAsync(path, Key(first), title);
                            var two = await WriteAsync(path, Key(second), sameRequest ? title : title + "b");
                            var rows = await CountAsync($"SELECT COUNT(*) FROM notes WHERE title = '{title}' OR title = '{title}b'");
                            one.Should().NotContain("error", "control: the first write is recorded");
                            (await WriteAsync(path, Key(first), title)).Should().Be(one, "control: its own retry is answered");
                            (await CountAsync($"SELECT COUNT(*) FROM notes WHERE title = '{title}' OR title = '{title}b'"))
                                .Should().Be(rows, "control: and writes nothing");
                            await ExecAsync("DELETE FROM operation_ids");

                            var refused = rows == 1 && two.Contains("already used for a different write");
                            var mayRefuse = store is "default" or "loose" || (IgnoresTrailingSpace && difference == "trailing space");
                            if (!(rows == 2 && !two.Contains("error")) && !(refused && mayRefuse))
                                wrong++;
                            var outcome = rows == 2 ? "own write" : two == one ? $"recorded answer {two}" : two;
                            observed.Add($"{difference,-15}{part,-13}{path,-7}{(sameRequest ? "same request " : "other request")} -> {outcome}");
                        }

            TestContext.Current.TestOutputHelper?.WriteLine($"{Provider}, {store} store\n" + string.Join("\n", observed));
            wrong.Should().Be(0, "a record answers its own key only\n" + string.Join("\n", observed));

            async Task<string> WriteAsync(string path, (string Tenant, string Caller, string Id) key, string title)
            {
                if (path == "intent")
                {
                    try
                    {
                        var result = await intents.ExecuteAsync(new MutationIntent
                        {
                            Table = "notes", Endpoint = Endpoint, Action = MutationIntentAction.Insert, OperationId = key.Id,
                            Data = new Dictionary<string, object?> { ["title"] = title },
                            UserContext = new Dictionary<string, object?> { ["user_id"] = key.Caller, ["tenant_id"] = key.Tenant },
                        });
                        return $"key {result.Value}, rows {result.AffectedRows}";
                    }
                    catch (BifrostExecutionError error)
                    {
                        return $"error {error.Message}";
                    }
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        query = path == "insert"
                            ? "mutation($t: String!, $o: String) { r: notes(insert: { title: $t }, _operationId: $o) }"
                            : "mutation($t: String!, $o: String) { r: notes_batch(actions: [{ insert: { title: $t } }], _operationId: $o) }",
                        variables = new { t = title, o = key.Id },
                    }), Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("X-Caller", Uri.EscapeDataString(key.Caller));
                request.Headers.Add("X-Tenant", Uri.EscapeDataString(key.Tenant));
                using var response = await client.SendAsync(request);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                return body.RootElement.TryGetProperty("errors", out var errors)
                    ? $"error {errors[0].GetProperty("message").GetString()}"
                    : $"result {body.RootElement.GetProperty("data").GetProperty("r").GetRawText()}";
            }
        }
        finally
        {
            await DropDatabaseAsync();
        }

        async Task ExecAsync(string sql)
        {
            await using var connection = connections.GetConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync();
        }

        async Task<long> CountAsync(string sql)
        {
            await using var connection = connections.GetConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }
    }

    /// <summary>The one SQL block of the operation-id guide that holds <paramref name="mark"/>.</summary>
    private static string GuideSql(string mark)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BifrostQL.sln")))
            root = root.Parent;
        var guide = File.ReadAllText(Path.Combine(root!.FullName, "site/src/content/docs/guides/mutations.mdx"));
        return Regex.Matches(guide, "```sql\\n(.*?)```", RegexOptions.Singleline).Select(block => block.Groups[1].Value)
            .Single(sql => sql.Contains("operation_ids") && sql.Contains(mark));
    }

    private async Task<IHost> StartAsync(string connectionString)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = Endpoint,
            ["Bifrost:Metadata:0"] = $":root {{ operation-id-store: {Schema}operation_ids }}",
            ["Bifrost:Metadata:1"] = "*.operation_ids { visibility: hidden }",
            ["Bifrost:Metadata:2"] = "*.notes { operation-id: optional; batch-max-size: 10 }",
        }).Build();
        DbConnFactoryResolver.Register(
            BifrostDbProvider.MySql, cs => new BifrostQL.MySql.MySqlDbConnFactory(cs));
        DbConnFactoryResolver.Register(
            BifrostDbProvider.PostgreSql, cs => new BifrostQL.Ngsql.PostgresDbConnFactory(cs));
        DbConnFactoryResolver.Register(
            BifrostDbProvider.SqlServer, cs => new BifrostQL.SqlServer.SqlServerDbConnFactory(cs));
        DbConnFactoryResolver.Register(
            BifrostDbProvider.Sqlite, cs => new BifrostQL.Sqlite.SqliteDbConnFactory(cs));
        return await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(connectionString)
                    .BindProvider(Provider));
            });
            web.Configure(app =>
            {
                app.Use((context, next) =>
                {
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", Uri.UnescapeDataString(context.Request.Headers["X-Caller"].ToString())),
                        new Claim(TenantClaim, Uri.UnescapeDataString(context.Request.Headers["X-Tenant"].ToString())),
                    ], "test"));
                    return next(context);
                });
                app.UseBifrostQL();
            });
        }).StartAsync();
    }

    private const string TenantClaim = "bifrost:tenant";
}

public sealed class SqliteOperationIdKeyDialectTests : OperationIdKeyDialectTestBase
{
    private SqliteConnection? _keepAlive;

    protected override bool Available => true;
    protected override string Provider => "sqlite";
    protected override string Schema => "main.";
    protected override string Identity => "INTEGER PRIMARY KEY";
    protected override (string, string, string, string) Plain => ("TEXT", "TEXT", "TEXT", "TEXT");
    protected override string Loose => " COLLATE NOCASE";
    protected override string Exact => " COLLATE BINARY";
    protected override IDbConnFactory Connect(string connectionString) => new BifrostQL.Sqlite.SqliteDbConnFactory(connectionString);

    protected override async Task<string> CreateDatabaseAsync()
    {
        var connectionString = $"Data Source=bifrost_opid_key_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(connectionString);
        await _keepAlive.OpenAsync();
        return connectionString;
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_keepAlive is not null)
            await _keepAlive.DisposeAsync();
    }
}

public abstract class ServerOperationIdKeyDialectTests : OperationIdKeyDialectTestBase
{
    private TestDatabase? _db;

    protected abstract TestEngine Engine { get; }
    protected override bool Available => TestDatabases.IsConfigured(Engine);

    protected virtual Task PrepareAsync(string connectionString) => Task.CompletedTask;

    protected override async Task<string> CreateDatabaseAsync()
    {
        _db = await TestDatabases.CreateAsync(Engine, "opid_key");
        await PrepareAsync(_db.ConnectionString);
        return _db.ConnectionString;
    }

    protected override async Task DropDatabaseAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }
}

public sealed class SqlServerOperationIdKeyDialectTests : ServerOperationIdKeyDialectTests
{
    protected override TestEngine Engine => TestEngine.SqlServer;
    protected override string Provider => "sqlserver";
    protected override string Schema => "dbo.";
    protected override string Identity => "INT IDENTITY(1,1) PRIMARY KEY";
    protected override (string, string, string, string) Plain => ("NVARCHAR(200)", "NVARCHAR(128)", "NVARCHAR(MAX)", "DATETIMEOFFSET");
    protected override string Loose => " COLLATE Latin1_General_CI_AI";
    protected override string Exact => " COLLATE Latin1_General_100_BIN2";
    protected override (string, string)? GuideMarks => ("PRIMARY KEY NONCLUSTERED (tenant, caller, operation_id, field_name)\n);", "sys.key_constraints");
    protected override bool IgnoresTrailingSpace => true;
    protected override IDbConnFactory Connect(string connectionString) => new BifrostQL.SqlServer.SqlServerDbConnFactory(connectionString);
}

public sealed class PostgresOperationIdKeyDialectTests : ServerOperationIdKeyDialectTests
{
    protected override TestEngine Engine => TestEngine.Postgres;
    protected override string Provider => "postgres";
    protected override string Schema => "public.";
    protected override string Identity => "SERIAL PRIMARY KEY";
    protected override (string, string, string, string) Plain => ("TEXT", "TEXT", "TEXT", "TIMESTAMPTZ");
    protected override string Loose => " COLLATE ignore_case_accent";
    protected override string Exact => " COLLATE \"C\"";
    protected override IDbConnFactory Connect(string connectionString) => new BifrostQL.Ngsql.PostgresDbConnFactory(connectionString);

    protected override async Task PrepareAsync(string connectionString)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE COLLATION ignore_case_accent (provider = icu, locale = 'und-u-ks-level1', deterministic = false)";
        await command.ExecuteNonQueryAsync();
    }
}

public sealed class MySqlOperationIdKeyDialectTests : ServerOperationIdKeyDialectTests
{
    protected override TestEngine Engine => TestEngine.MySql;
    protected override string Provider => "mysql";
    protected override string Schema => "";
    protected override string Identity => "INT AUTO_INCREMENT PRIMARY KEY";
    protected override (string, string, string, string) Plain => ("VARCHAR(200)", "VARCHAR(128)", "TEXT", "DATETIME(6)");
    protected override string Loose => " CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci";
    protected override string Exact => " CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";
    protected override (string, string)? GuideMarks => ("LONGTEXT", "MODIFY tenant");
    protected override bool IgnoresTrailingSpace => true;
    protected override IDbConnFactory Connect(string connectionString) => new BifrostQL.MySql.MySqlDbConnFactory(connectionString);
}
