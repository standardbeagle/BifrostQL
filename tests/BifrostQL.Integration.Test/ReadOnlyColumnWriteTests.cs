using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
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
/// A GraphQL write naming a column that <c>policy-write-deny</c> denies to every caller is refused
/// as read-only (<c>Column '…' on '…' is read-only.</c>, <c>COLUMN_READ_ONLY</c>), not as GraphQL's
/// unknown field, on every form that carries the row input types: insert, update, upsert,
/// <c>_batch</c> and <c>delta</c>, inline and in variables. A column the caller may not read
/// (<c>policy-read-deny</c>), a <c>visibility: hidden</c> column and a column of a table the caller
/// cannot read keep GraphQL's own answer, byte-equal to the answer for a name that does not exist.
/// Each engine runs the same scenario through the production registrar (<c>AddBifrostQL</c>) as
/// an anonymous caller.
/// </summary>
public sealed class ReadOnlyColumnWriteTests
{
    /// <summary>The names one engine's fixture uses, as GraphQL spells them.</summary>
    private sealed record Names(
        string Stock, string Whse, string Item, string Qty, string ReadOnly,
        string ReadDenied, string UiHidden, string Vault, string VaultId, string VaultReadOnly,
        string Computed, string ComputedReadDenied, string Movement, string MovementId, string MovementNote);

    private delegate Task<JsonDocument> Post(string query, object? variables);

    private const string Nonexistent = "no_such_col";

    // ---- SQL Server: the demo's legacy shape (tblStock.ReorderPt → reorderPt) ----------------

    private static readonly Names SqlNames = new(
        "tblStock", "whseCode", "itemNo", "qtyOnHand", "reorderPt", "secret", "legacy", "tblVault", "id", "code",
        "doubleQty", "secretLen", "tblMovement", "id", "note");

    private static readonly string[] SqlBatches =
    {
        """
        CREATE TABLE dbo.tblStock (
            WhseCode NVARCHAR(8) NOT NULL, ItemNo NVARCHAR(16) NOT NULL, QtyOnHand INT NOT NULL,
            ReorderPt SMALLINT NOT NULL DEFAULT 0, Secret NVARCHAR(32) NULL, Legacy NVARCHAR(32) NULL,
            DoubleQty AS (QtyOnHand * 2), SecretLen AS (LEN(Secret)),
            PRIMARY KEY (WhseCode, ItemNo));
        CREATE TABLE dbo.tblVault (Id INT PRIMARY KEY, Code INT NULL, Note NVARCHAR(32) NULL);
        CREATE TABLE dbo.tblMovement (Id INT IDENTITY(1,1) PRIMARY KEY, Note NVARCHAR(32) NULL);
        INSERT INTO dbo.tblStock (WhseCode, ItemNo, QtyOnHand, ReorderPt, Secret) VALUES ('CLE', 'A1', 10, 25, 's');
        INSERT INTO dbo.tblVault (Id, Code, Note) VALUES (1, 7, 'n');
        """,
    };

    [SkippableFact]
    public async Task SqlServer_ReadOnlyColumn_IsRefusedAsReadOnly_OnEveryRowForm()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("readonly_column", SqlBatches, Metadata("dbo", pascal: true));
        await AssertReadOnlyOnEveryRowFormAsync(SqlNames, (q, v) => v is null ? host.PostAsync(q) : host.PostWithVariablesAsync(q, v));
    }

    [SkippableFact]
    public async Task SqlServer_HiddenColumns_AnswerLikeANameThatDoesNotExist()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("readonly_column", SqlBatches, Metadata("dbo", pascal: true));
        await AssertHiddenAnswerLikeNonexistentAsync(SqlNames, (q, v) => v is null ? host.PostAsync(q) : host.PostWithVariablesAsync(q, v));
    }

    // ---- PostgreSQL ---------------------------------------------------------------------------

    private static readonly Names SnakeNames = new(
        "stock", "whse_code", "item_no", "qty_on_hand", "reorder_pt", "secret", "legacy", "vault", "id", "code",
        "double_qty", "secret_len", "movement", "id", "note");

    private const string PgDdl =
        """
        CREATE TABLE stock (
            whse_code TEXT NOT NULL, item_no TEXT NOT NULL, qty_on_hand INT NOT NULL,
            reorder_pt SMALLINT NOT NULL DEFAULT 0, secret TEXT NULL, legacy TEXT NULL,
            double_qty INT GENERATED ALWAYS AS (qty_on_hand * 2) STORED,
            secret_len INT GENERATED ALWAYS AS (length(secret)) STORED,
            PRIMARY KEY (whse_code, item_no));
        CREATE TABLE vault (id INT PRIMARY KEY, code INT NULL, note TEXT NULL);
        CREATE TABLE movement (id INT GENERATED ALWAYS AS IDENTITY PRIMARY KEY, note TEXT NULL);
        INSERT INTO stock (whse_code, item_no, qty_on_hand, reorder_pt, secret) VALUES ('CLE', 'A1', 10, 25, 's');
        INSERT INTO vault (id, code, note) VALUES (1, 7, 'n');
        """;

    [SkippableFact]
    public async Task Postgres_ReadOnlyColumn_IsRefusedAsReadOnly_OnEveryRowForm()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("readonly_column", PgDdl, Metadata("public", pascal: false));
        await AssertReadOnlyOnEveryRowFormAsync(SnakeNames, (q, v) => v is null ? host.PostAsync(q) : host.PostWithVariablesAsync(q, v));
    }

    [SkippableFact]
    public async Task Postgres_HiddenColumns_AnswerLikeANameThatDoesNotExist()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("readonly_column", PgDdl, Metadata("public", pascal: false));
        await AssertHiddenAnswerLikeNonexistentAsync(SnakeNames, (q, v) => v is null ? host.PostAsync(q) : host.PostWithVariablesAsync(q, v));
    }

    // ---- SQLite -------------------------------------------------------------------------------

    private const string SqliteDdl =
        """
        CREATE TABLE stock (
            whse_code TEXT NOT NULL, item_no TEXT NOT NULL, qty_on_hand INTEGER NOT NULL,
            reorder_pt INTEGER NOT NULL DEFAULT 0, secret TEXT NULL, legacy TEXT NULL,
            double_qty INTEGER GENERATED ALWAYS AS (qty_on_hand * 2) VIRTUAL,
            secret_len INTEGER GENERATED ALWAYS AS (length(secret)) VIRTUAL,
            PRIMARY KEY (whse_code, item_no));
        CREATE TABLE vault (id INTEGER PRIMARY KEY, code INTEGER NULL, note TEXT NULL);
        CREATE TABLE movement (id INTEGER PRIMARY KEY, note TEXT NULL);
        INSERT INTO stock (whse_code, item_no, qty_on_hand, reorder_pt, secret) VALUES ('CLE', 'A1', 10, 25, 's');
        INSERT INTO vault (id, code, note) VALUES (1, 7, 'n');
        """;

    [Fact]
    public async Task Sqlite_ReadOnlyColumn_IsRefusedAsReadOnly_OnEveryRowForm()
    {
        await using var host = await SqliteHost.StartAsync(SqliteDdl, Metadata("main", pascal: false));
        await AssertReadOnlyOnEveryRowFormAsync(SnakeNames, host.PostAsync);
    }

    [Fact]
    public async Task Sqlite_HiddenColumns_AnswerLikeANameThatDoesNotExist()
    {
        await using var host = await SqliteHost.StartAsync(SqliteDdl, Metadata("main", pascal: false));
        await AssertHiddenAnswerLikeNonexistentAsync(SnakeNames, host.PostAsync);
    }

    // ---- The scenario -------------------------------------------------------------------------

    /// <summary>
    /// One write-deny list holds the read-only column, the read-denied column and the hidden
    /// column, so only the caller's visibility tells them apart. The vault table grants update
    /// but not read, so the caller cannot see it at all.
    /// </summary>
    private static string[] Metadata(string schema, bool pascal)
    {
        string N(string pascalName, string snake) => pascal ? pascalName : snake;
        var stock = $"{schema}.{N("tblStock", "stock")}";
        var vault = $"{schema}.{N("tblVault", "vault")}";
        return new[]
        {
            $"{stock} {{ policy-actions: read,create,update,delete }}",
            $"{stock} {{ filtered-update: enabled }}",
            $"{stock} {{ policy-write-deny: {N("ReorderPt", "reorder_pt")},{N("Secret", "secret")},{N("Legacy", "legacy")} }}",
            $"{stock} {{ policy-read-deny: {N("Secret", "secret")},{N("SecretLen", "secret_len")} }}",
            $"{stock}.{N("Legacy", "legacy")} {{ visibility: hidden }}",
            $"{vault} {{ policy-actions: update }}",
            $"{vault} {{ policy-write-deny: {N("Code", "code")} }}",
        };
    }

    private static async Task AssertReadOnlyOnEveryRowFormAsync(Names n, Post post)
    {
        var key = $"{n.Whse}: \"CLE\", {n.Item}: \"A1\"";
        var newKey = $"{n.Whse}: \"CLE\", {n.Item}: \"Z9\"";
        var row = new Dictionary<string, object?> { [n.Whse] = "CLE", [n.Item] = "A1", [n.Qty] = 3, [n.ReadOnly] = 5 };
        var forms = new (string Form, string Query, object? Variables)[]
        {
            ("insert", $"mutation {{ {n.Stock}(insert: {{ {newKey}, {n.Qty}: 1, {n.ReadOnly}: 5 }}) }}", null),
            ("update", $"mutation {{ {n.Stock}(update: {{ {key}, {n.ReadOnly}: 5 }}) }}", null),
            ("upsert", $"mutation {{ {n.Stock}(upsert: {{ {key}, {n.Qty}: 3, {n.ReadOnly}: 5 }}) }}", null),
            ("batch, second of two verbs",
                $"mutation {{ {n.Stock}_batch(actions: [{{ update: {{ {key}, {n.Qty}: 3 }} }}, {{ insert: {{ {newKey}, {n.Qty}: 1, {n.ReadOnly}: 5 }} }}]) }}", null),
            ("delta", $"mutation {{ {n.Stock}(delta: {{ updated: [{{ {key}, {n.ReadOnly}: 5 }}] }}) }}", null),
            ("update variable", $"mutation($row: Update_{n.Stock}!) {{ {n.Stock}(update: $row) }}", new { row }),
            ("batch variable", $"mutation($actions: [batch_{n.Stock}!]!) {{ {n.Stock}_batch(actions: $actions) }}",
                new { actions = new object[] { new Dictionary<string, object?> { ["update"] = row } } }),
            ("delta variable", $"mutation($d: {n.Stock}_delta) {{ {n.Stock}(delta: $d) }}",
                new { d = new { updated = new[] { row } } }),
            ("save", $"mutation {{ {n.Stock}(save: {{ {key}, {n.ReadOnly}: 5 }}) }}", null),
            ("sync", $"mutation {{ {n.Stock}(sync: {{ {key}, {n.ReadOnly}: 5 }}) }}", null),
            ("updateWhere", $"mutation {{ {n.Stock}(updateWhere: {{ set: {{ {n.ReadOnly}: 5 }}, where: {{ {n.Item}: {{ _eq: \"A1\" }} }} }}) }}", null),
        };

        var refusals = forms.Select(f => (f.Form, f.Query, f.Variables, Column: n.ReadOnly, Table: n.Stock)).Concat(new[]
        {
            // The database owns these values too: a computed column, an identity column on insert.
            ("computed update", $"mutation {{ {n.Stock}(update: {{ {key}, {n.Computed}: 5 }}) }}", (object?)null, n.Computed, n.Stock),
            ("computed delta variable", $"mutation($d: {n.Stock}_delta) {{ {n.Stock}(delta: $d) }}",
                new { d = new { updated = new[] { new Dictionary<string, object?> { [n.Whse] = "CLE", [n.Item] = "A1", [n.Computed] = 5 } } } },
                n.Computed, n.Stock),
            ("computed save", $"mutation {{ {n.Stock}(save: {{ {key}, {n.Computed}: 5 }}) }}", null, n.Computed, n.Stock),
            ("key in updateWhere set", $"mutation {{ {n.Stock}(updateWhere: {{ set: {{ {n.Whse}: \"X\" }}, where: {{ {n.Item}: {{ _eq: \"A1\" }} }} }}) }}",
                null, n.Whse, n.Stock),
            ("identity insert", $"mutation {{ {n.Movement}(insert: {{ {n.MovementId}: 5, {n.MovementNote}: \"x\" }}) }}", null, n.MovementId, n.Movement),
        });

        foreach (var (form, query, variables, column, table) in refusals)
        {
            using var reply = await post(query, variables);
            var body = reply.RootElement.GetRawText();
            var errors = reply.RootElement.GetProperty("errors").EnumerateArray().ToList();
            errors.Should().ContainSingle($"{form}: {body}");
            errors[0].GetProperty("message").GetString().Should()
                .Be($"Column '{column}' on '{table}' is read-only.", $"{form}: {body}");
            var extensions = errors[0].GetProperty("extensions");
            extensions.GetProperty("code").GetString().Should().Be(BifrostExecutionError.ColumnReadOnlyCode, $"{form}: {body}");
            extensions.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should()
                .Equal(new[] { column }, $"{form}: {body}");
        }

        // Nothing was written by any refused form.
        using var read = await post($"{{ {n.Stock} {{ data {{ {n.Item} {n.Qty} {n.ReadOnly} }} }} }}", null);
        var rows = read.RootElement.GetProperty("data").GetProperty(n.Stock).GetProperty("data").EnumerateArray().ToList();
        rows.Should().ContainSingle(read.RootElement.GetRawText());
        rows[0].GetProperty(n.Qty).GetInt32().Should().Be(10);
        rows[0].GetProperty(n.ReadOnly).GetInt32().Should().Be(25);
        using var movements = await post($"{{ {n.Movement} {{ data {{ {n.MovementId} }} }} }}", null);
        movements.RootElement.GetProperty("data").GetProperty(n.Movement).GetProperty("data").GetArrayLength()
            .Should().Be(0, movements.RootElement.GetRawText());
    }

    private static async Task AssertHiddenAnswerLikeNonexistentAsync(Names n, Post post)
    {
        var key = $"{n.Whse}: \"CLE\", {n.Item}: \"A1\"";

        // Control: the read-only column, which shares the write-deny list, is recognised.
        using (var readOnly = await post($"mutation {{ {n.Stock}(update: {{ {key}, {n.ReadOnly}: 5 }}) }}", null))
            readOnly.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString()
                .Should().Be(BifrostExecutionError.ColumnReadOnlyCode, readOnly.RootElement.GetRawText());

        var probes = new (string Case, Func<string, (string Query, object? Variables)> Build)[]
        {
            ("stock update", name => ($"mutation {{ {n.Stock}(update: {{ {key}, {name}: \"x\" }}) }}", null)),
            ("stock batch variable", name => ($"mutation($actions: [batch_{n.Stock}!]!) {{ {n.Stock}_batch(actions: $actions) }}",
                new { actions = new object[] { new Dictionary<string, object?>
                {
                    ["update"] = new Dictionary<string, object?> { [n.Whse] = "CLE", [n.Item] = "A1", [name] = "x" },
                } } })),
            ("stock delta", name => ($"mutation {{ {n.Stock}(delta: {{ updated: [{{ {key}, {name}: \"x\" }}] }}) }}", null)),
            ("stock save", name => ($"mutation {{ {n.Stock}(save: {{ {key}, {name}: \"x\" }}) }}", null)),
            ("stock updateWhere", name => ($"mutation {{ {n.Stock}(updateWhere: {{ set: {{ {name}: \"x\" }}, where: {{ {n.Item}: {{ _eq: \"A1\" }} }} }}) }}", null)),
        };

        foreach (var (probeCase, build) in probes)
        {
            var control = await BodyAsync(post, build(Nonexistent), Nonexistent);
            control.Should().NotContain(BifrostExecutionError.ColumnReadOnlyCode);
            foreach (var hidden in new[] { n.ReadDenied, n.UiHidden, n.ComputedReadDenied })
            {
                var body = await BodyAsync(post, build(hidden), hidden);
                body.Should().Be(control, $"{probeCase}: '{hidden}' must answer exactly like a name that does not exist");
            }
        }

        // A column of a table the caller cannot read answers like a name that does not exist on it.
        (string, object?) Vault(string name) => ($"mutation {{ {n.Vault}(update: {{ {n.VaultId}: 1, {name}: 1 }}) }}", null);
        var vaultControl = await BodyAsync(post, Vault(Nonexistent), Nonexistent);
        (await BodyAsync(post, Vault(n.VaultReadOnly), n.VaultReadOnly)).Should().Be(vaultControl);

        // Today's answer, verbatim: the hidden name is an unknown field.
        var today = await BodyAsync(post, probes[0].Build(n.ReadDenied), n.ReadDenied);
        today.Should().Contain("Argument \\u0027update\\u0027 has invalid value. In field '<name>': Unknown field.");
    }

    /// <summary>The response body with <paramref name="name"/> written as <c>&lt;name&gt;</c>.</summary>
    private static async Task<string> BodyAsync(Post post, (string Query, object? Variables) request, string name)
    {
        using var reply = await post(request.Query, request.Variables);
        // System.Text.Json writes ' as \u0027.
        return reply.RootElement.GetRawText().Replace($"\\u0027{name}\\u0027", "'<name>'", StringComparison.Ordinal);
    }

    /// <summary>A SQLite file behind the production registrar, anonymous callers only.</summary>
    private sealed class SqliteHost : IAsyncDisposable
    {
        private readonly string _path;
        private readonly IHost _host;
        private readonly HttpClient _client;

        private SqliteHost(string path, IHost host)
        {
            _path = path;
            _host = host;
            _client = host.GetTestClient();
        }

        public static async Task<SqliteHost> StartAsync(string ddl, IReadOnlyList<string> metadata)
        {
            var path = Path.Combine(Path.GetTempPath(), $"readonly-column-{Guid.NewGuid():N}.db");
            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = ddl;
                await cmd.ExecuteNonQueryAsync();
            }

            var settings = new Dictionary<string, string?>
            {
                ["Bifrost:DisableAuth"] = "true",
                ["Bifrost:Path"] = "/graphql",
            };
            for (var i = 0; i < metadata.Count; i++)
                settings[$"Bifrost:Metadata:{i}"] = metadata[i];
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddBifrostQL(o => o
                        .BindConfiguration(config.GetSection("Bifrost"))
                        .BindConnectionString($"Data Source={path}")
                        .BindProvider("sqlite"));
                });
                web.Configure(app => app.UseBifrostQL());
            }).StartAsync();
            return new SqliteHost(path, host);
        }

        public async Task<JsonDocument> PostAsync(string query, object? variables)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql");
            request.Content = new StringContent(
                variables is null ? JsonSerializer.Serialize(new { query }) : JsonSerializer.Serialize(new { query, variables }),
                Encoding.UTF8);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            using var response = await _client.SendAsync(request);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            SqliteConnection.ClearAllPools();
            if (File.Exists(_path)) File.Delete(_path);
        }
    }
}
