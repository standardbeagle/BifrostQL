using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Caller = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Caller;
using Host = BifrostQL.Integration.Test.WriteScopeIntegrationTests.Host;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The server owns the columns that say who deleted a row and when, on PostgreSQL and SQL Server
/// behind the production registrar: every insert and update route writes the caller's other columns
/// and leaves these alone, and a delete stamps them.
/// <para><c>notes</c> grants read, create and update but not delete; <c>tasks</c> grants all four.
/// Both name the columns twice over: <c>soft-delete</c> / <c>soft-delete-by</c>, and a second pair
/// marked <c>populate: deleted-on</c> / <c>deleted-by</c>. Note 3 is already deleted, by bob.
/// <c>links</c> has no column of the caller's besides its two-column key.</para>
/// </summary>
public sealed class SoftDeleteServerColumnsTests
{
    private static readonly Caller Ann = new("ann", "ann@example.com");

    private const string Sent =
        "deleted_at: \"2020-01-01T00:00:00\", deleted_by: \"somebody\", removed_on: \"2020-01-01T00:00:00\", removed_by: \"somebody\"";

    private const string Unset = "deleted_at IS NULL AND deleted_by IS NULL AND removed_on IS NULL AND removed_by IS NULL";

    private static string[] Metadata(string schema) => new[]
    {
        ":root { user-audit-key: user_id }",
        $"{schema}.notes {{ soft-delete: deleted_at; soft-delete-by: deleted_by; policy-actions: read,create,update; " +
        "filtered-update: enabled; bulk-batch-threshold: 2 }",
        $"{schema}.notes.removed_on {{ populate: deleted-on }}",
        $"{schema}.notes.removed_by {{ populate: deleted-by }}",
        $"{schema}.links {{ soft-delete: deleted_at; soft-delete-by: deleted_by }}",
        $"{schema}.links.created_by {{ populate: created-by }}",
        $"{schema}.links.updated_by {{ populate: updated-by }}",
        $"{schema}.pledges {{ policy-actions: read,create,update,delete; policy-self-deny: created_by }}",
        $"{schema}.pledges.created_by {{ populate: created-by }}",
        $"{schema}.orders {{ concurrency-token: version }}",
        $"{schema}.orders.created_by {{ populate: created-by }}",
        $"{schema}.lines.created_by {{ populate: created-by }}",
        $"{schema}.tasks {{ soft-delete: deleted_at; soft-delete-by: deleted_by }}",
        $"{schema}.tasks.removed_on {{ populate: deleted-on }}",
        $"{schema}.tasks.removed_by {{ populate: deleted-by }}",
    };

    private const string Seed =
        """
        INSERT INTO folders VALUES (1, 'one'), (2, 'two');
        INSERT INTO notes (id, folder_id, body) VALUES (1, 1, 'first'), (2, 2, 'second');
        INSERT INTO notes VALUES (3, 2, 'third', '2026-01-02', 'bob', '2026-01-02', 'bob');
        INSERT INTO links (left_id, right_id) VALUES (1, 2);
        INSERT INTO pledges (id, user_id) VALUES (1, 'ann'), (2, 'bob');
        INSERT INTO orders (id, version) VALUES (1, 5), (2, 1);
        INSERT INTO lines (id, order_id, qty) VALUES (7, 1, 1);
        INSERT INTO tasks (id, body) VALUES (1, 'first'), (2, 'second');
        """;

    private const string PgDdl =
        """
        CREATE TABLE folders (id int PRIMARY KEY, name text NOT NULL);
        CREATE TABLE notes (id int PRIMARY KEY, folder_id int NOT NULL REFERENCES folders(id), body text NOT NULL,
          deleted_at timestamp NULL, deleted_by text NULL, removed_on timestamp NULL, removed_by text NULL);
        CREATE TABLE links (left_id int, right_id int, deleted_at timestamp NULL, deleted_by text NULL,
          created_by text NULL, updated_by text NULL, PRIMARY KEY (left_id, right_id));
        CREATE TABLE pledges (id int PRIMARY KEY, user_id text NULL, created_by text NULL);
        CREATE TABLE orders (id int PRIMARY KEY, version int NOT NULL, created_by text NULL);
        CREATE TABLE lines (id int PRIMARY KEY, order_id int NOT NULL REFERENCES orders(id), qty int NOT NULL, created_by text NULL);
        CREATE TABLE tasks (id int PRIMARY KEY, body text NOT NULL,
          deleted_at timestamp NULL, deleted_by text NULL, removed_on timestamp NULL, removed_by text NULL);
        """ + "\n" + Seed;

    private static readonly string[] SqlDdl =
    {
        """
        CREATE TABLE dbo.folders (id INT PRIMARY KEY, name NVARCHAR(50) NOT NULL);
        CREATE TABLE dbo.notes (id INT PRIMARY KEY, folder_id INT NOT NULL REFERENCES dbo.folders(id), body NVARCHAR(50) NOT NULL,
          deleted_at DATETIME2 NULL, deleted_by NVARCHAR(50) NULL, removed_on DATETIME2 NULL, removed_by NVARCHAR(50) NULL);
        CREATE TABLE dbo.links (left_id INT, right_id INT, deleted_at DATETIME2 NULL, deleted_by NVARCHAR(50) NULL,
          created_by NVARCHAR(50) NULL, updated_by NVARCHAR(50) NULL, PRIMARY KEY (left_id, right_id));
        CREATE TABLE dbo.pledges (id INT PRIMARY KEY, user_id NVARCHAR(50) NULL, created_by NVARCHAR(50) NULL);
        CREATE TABLE dbo.orders (id INT PRIMARY KEY, version INT NOT NULL, created_by NVARCHAR(50) NULL);
        CREATE TABLE dbo.lines (id INT PRIMARY KEY, order_id INT NOT NULL REFERENCES dbo.orders(id), qty INT NOT NULL, created_by NVARCHAR(50) NULL);
        CREATE TABLE dbo.tasks (id INT PRIMARY KEY, body NVARCHAR(50) NOT NULL,
          deleted_at DATETIME2 NULL, deleted_by NVARCHAR(50) NULL, removed_on DATETIME2 NULL, removed_by NVARCHAR(50) NULL);
        """,
        Seed,
    };

    /// <summary>Each GraphQL write route. It leaves exactly one note whose body is 'changed'.</summary>
    private static readonly Dictionary<string, string> Routes = new()
    {
        ["insert"] = $"notes(insert: {{ id: 50, folder_id: 1, body: \"changed\", {Sent} }})",
        ["update"] = $"notes(update: {{ id: 1, body: \"changed\", {Sent} }})",
        ["upsert, new row"] = $"notes(upsert: {{ id: 50, folder_id: 1, body: \"changed\", {Sent} }})",
        ["upsert, existing row"] = $"notes(upsert: {{ id: 1, folder_id: 1, body: \"changed\", {Sent} }})",
        ["updateWhere"] = $"notes(updateWhere: {{ set: {{ body: \"changed\", {Sent} }}, where: {{ id: {{ _eq: 1 }} }} }})",
        ["save, existing row"] = $"notes(save: {{ id: 1, body: \"changed\", {Sent} }})",
        ["save, child row"] = $"folders(save: {{ id: 1, name: \"one\", notes: [{{ id: 1, body: \"changed\", {Sent} }}] }})",
        ["sync, child row"] = $"folders(sync: {{ id: 1, name: \"one\", notes: [{{ id: 1, body: \"changed\", {Sent} }}] }})",
        ["delta, updated row"] = $"notes(delta: {{ updated: [{{ id: 1, body: \"changed\", {Sent} }}] }})",
        ["delta, inserted row"] = $"notes(delta: {{ inserted: [{{ id: 50, folder_id: 1, body: \"changed\", {Sent} }}] }})",
        ["batch insert"] = $"notes_batch(actions: [{{ insert: {{ id: 50, folder_id: 1, body: \"changed\", {Sent} }} }}])",
        ["batch update"] = $"notes_batch(actions: [{{ update: {{ id: 1, body: \"changed\", {Sent} }} }}])",
        ["batch upsert"] = $"notes_batch(actions: [{{ upsert: {{ id: 1, folder_id: 1, body: \"changed\", {Sent} }} }}])",
        // Two actions reach bulk-batch-threshold, so these are staged and written as a set.
        ["bulk insert"] = $"notes_batch(actions: [{{ insert: {{ id: 50, folder_id: 1, body: \"changed\", {Sent} }} }}, " +
            $"{{ insert: {{ id: 51, folder_id: 1, body: \"other\", {Sent} }} }}])",
        ["bulk update"] = $"notes_batch(actions: [{{ update: {{ id: 1, body: \"changed\", {Sent} }} }}, " +
            $"{{ update: {{ id: 2, body: \"other\", {Sent} }} }}])",
    };

    /// <summary>Updates that name only the server's columns.</summary>
    private static readonly Dictionary<string, string> NothingElse = new()
    {
        ["update"] = $"notes(update: {{ id: 1, {Sent} }})",
        ["updateWhere"] = $"notes(updateWhere: {{ set: {{ {Sent} }}, where: {{ id: {{ _eq: 1 }} }} }})",
        ["batch"] = $"notes_batch(actions: [{{ update: {{ id: 1, {Sent} }} }}])",
        ["bulk"] = $"notes_batch(actions: [{{ update: {{ id: 1, {Sent} }} }}, {{ update: {{ id: 2, {Sent} }} }}])",
    };

    private static readonly string[] Engines = { "postgres", "sqlserver" };

    public static IEnumerable<object[]> RouteCases()
        => from engine in Engines from route in Routes.Keys select new object[] { engine, route };

    public static IEnumerable<object[]> NothingElseCases()
        => from engine in Engines from route in NothingElse.Keys select new object[] { engine, route };

    private static async Task<Host> StartAsync(string engine)
    {
        if (engine == "postgres")
        {
            Assert.SkipWhen(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
            return await Host.StartPostgresAsync(PgDdl, Metadata("public"));
        }
        Assert.SkipWhen(Host.SqlServerMaster is null, "BIFROST_TEST_SQLSERVER environment variable not set");
        return await Host.StartSqlServerAsync(SqlDdl, Metadata("dbo"));
    }

    private static async Task<string> TextAsync(Host host, string sql) => (await host.ScalarAsync(sql))?.ToString() ?? "NULL";

    private static async Task ErrorAsync(Host host, string mutation, string code)
    {
        var (_, body) = await host.QueryAsync($"mutation {{ {mutation} }}", Ann);
        body.RootElement.TryGetProperty("errors", out var errors).Should().BeTrue(body.RootElement.GetRawText());
        errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, body.RootElement.GetRawText());
    }

    /// <summary>The write landed on one live note, and note 3 is the only deleted one, as bob left it.</summary>
    private static async Task AssertWrittenAndLiveAsync(Host host)
    {
        (await TextAsync(host, $"SELECT COUNT(*) FROM notes WHERE body = 'changed' AND {Unset}")).Should().Be("1", "the caller's own column is written");
        (await TextAsync(host, $"SELECT COUNT(*) FROM notes WHERE NOT ({Unset})")).Should().Be("1");
        (await TextAsync(host, "SELECT COUNT(*) FROM notes WHERE id = 3 AND deleted_by = 'bob' AND removed_by = 'bob'")).Should().Be("1");
    }

    [Theory]
    [MemberData(nameof(RouteCases))]
    public async Task AnInsertOrUpdate_WritesTheOtherColumns_AndLeavesTheDeletionColumnsUnset(string engine, string route)
    {
        await using var host = await StartAsync(engine);

        await host.OkAsync($"mutation {{ {Routes[route]} }}", Ann);

        await AssertWrittenAndLiveAsync(host);
    }

    [Theory]
    [InlineData("postgres", "update")]
    [InlineData("postgres", "insert")]
    [InlineData("sqlserver", "update")]
    [InlineData("sqlserver", "insert")]
    public async Task AWorkflowWrite_LeavesTheDeletionColumnsUnset(string engine, string action)
    {
        await using var host = await StartAsync(engine);
        using var scope = host.Services.CreateScope();
        var workflows = scope.ServiceProvider.GetRequiredService<IBifrostWorkflowExecutor>();
        var caller = new Dictionary<string, object?> { ["user_id"] = "ann" };
        var values = new Dictionary<string, object?>
        {
            ["id"] = action == "insert" ? 50 : 1,
            ["body"] = "changed",
            ["deleted_at"] = "2020-01-01T00:00:00",
            ["deleted_by"] = "somebody",
            ["removed_on"] = "2020-01-01T00:00:00",
            ["removed_by"] = "somebody",
        };

        if (action == "insert")
            await workflows.InsertAsync("notes", new Dictionary<string, object?>(values) { ["folder_id"] = 1 }, caller);
        else
            (await workflows.UpdateAsync("notes", values, caller)).Should().Be(1);

        await AssertWrittenAndLiveAsync(host);
    }

    [Theory]
    [InlineData("postgres", MutationIntentAction.Update)]
    [InlineData("postgres", MutationIntentAction.Insert)]
    [InlineData("sqlserver", MutationIntentAction.Update)]
    [InlineData("sqlserver", MutationIntentAction.Insert)]
    public async Task AnAdapterWrite_LeavesTheDeletionColumnsUnset(string engine, MutationIntentAction action)
    {
        await using var host = await StartAsync(engine);
        using var scope = host.Services.CreateScope();
        var values = new Dictionary<string, object?>
        {
            ["body"] = "changed",
            ["deleted_at"] = new DateTime(2020, 1, 1),
            ["deleted_by"] = "somebody",
            ["removed_on"] = new DateTime(2020, 1, 1),
            ["removed_by"] = "somebody",
        };
        if (action == MutationIntentAction.Insert)
            (values["id"], values["folder_id"]) = (50, 1);

        await scope.ServiceProvider.GetRequiredService<IMutationIntentExecutor>().ExecuteAsync(new MutationIntent
        {
            Table = "notes",
            Action = action,
            Data = values,
            PrimaryKey = action == MutationIntentAction.Insert ? null : new object?[] { 1 },
            UserContext = new Dictionary<string, object?> { ["user_id"] = "ann" },
        });

        await AssertWrittenAndLiveAsync(host);
    }

    [Theory]
    [MemberData(nameof(NothingElseCases))]
    public async Task AnUpdateOfNothingButTheDeletionColumns_HasNothingToSet(string engine, string route)
    {
        await using var host = await StartAsync(engine);

        await ErrorAsync(host, NothingElse[route], MutationArgumentBinder.NoUpdateColumnsCode);

        (await TextAsync(host, $"SELECT COUNT(*) FROM notes WHERE id IN (1, 2) AND {Unset}")).Should().Be("2");
    }

    /// <summary>links stamps updated_by, which does not make an update of the server's columns one.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ARowOfOnlyKeyAndServerColumns_IsRefusedAsAnUpdate_AndUnchangedByAnUpsertOrASave(string engine)
    {
        await using var host = await StartAsync(engine);
        const string row = "left_id: 1, right_id: 2, created_by: \"somebody\", deleted_at: \"2020-01-01T00:00:00\", deleted_by: \"somebody\"";

        await ErrorAsync(host, $"links(update: {{ {row} }})", MutationArgumentBinder.NoUpdateColumnsCode);
        await host.OkAsync($"mutation {{ links(upsert: {{ {row} }}) }}", Ann);
        await host.OkAsync($"mutation {{ links_batch(actions: [{{ upsert: {{ {row} }} }}]) }}", Ann);
        await host.OkAsync($"mutation {{ links(save: {{ {row} }}) }}", Ann);

        (await TextAsync(host,
            "SELECT COUNT(*) FROM links WHERE deleted_at IS NULL AND deleted_by IS NULL AND created_by IS NULL AND updated_by IS NULL"))
            .Should().Be("1");
    }

    [Theory]
    [InlineData("postgres", "save")]
    [InlineData("postgres", "sync")]
    [InlineData("sqlserver", "save")]
    [InlineData("sqlserver", "sync")]
    public async Task ATreeNodeOfOnlyServerColumns_SetsNothing_AndTheRestOfTheTreeIsWritten(string engine, string verb)
    {
        await using var host = await StartAsync(engine);
        // A sync sends the columns that differ, so the unchanged body leaves only the server's.
        var note = verb == "sync" ? $"id: 1, body: \"first\", {Sent}" : $"id: 1, {Sent}";

        await host.OkAsync($"mutation {{ folders({verb}: {{ id: 1, name: \"renamed\", notes: [{{ {note} }}] }}) }}", Ann);

        (await TextAsync(host, "SELECT COUNT(*) FROM folders WHERE id = 1 AND name = 'renamed'")).Should().Be("1");
        (await TextAsync(host, $"SELECT COUNT(*) FROM notes WHERE id = 1 AND body = 'first' AND {Unset}")).Should().Be("1");
    }

    /// <summary>A nested row with nothing to set must still be a row of the parent it is nested in.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ANestedRowOfOnlyServerColumns_MustBeUnderItsParent(string engine)
    {
        await using var host = await StartAsync(engine);
        static string Save(int order, int version, int line)
            => $"orders(save: {{ id: {order}, version: {version}, lines: [{{ id: {line}, created_by: \"somebody\" }}] }})";

        await ErrorAsync(host, Save(2, 1, 7), BifrostExecutionError.NotFoundCode);
        await ErrorAsync(host, Save(1, 5, 999), BifrostExecutionError.NotFoundCode);
        await host.OkAsync($"mutation {{ {Save(1, 5, 7)} }}", Ann);

        (await TextAsync(host, "SELECT COUNT(*) FROM lines WHERE order_id = 1 AND created_by IS NULL")).Should().Be("1");
    }

    /// <summary>A write with nothing to set is still judged by the rules on its row: ann's own is refused, bob's is a no-op.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ARowOfOnlyServerColumns_IsStillJudgedByPolicy(string engine)
    {
        await using var host = await StartAsync(engine);
        string[] Writes(int id) => new[]
        {
            $"pledges(upsert: {{ id: {id}, created_by: \"somebody\" }})",
            $"pledges_batch(actions: [{{ upsert: {{ id: {id}, created_by: \"somebody\" }} }}])",
            $"pledges(save: {{ id: {id}, created_by: \"somebody\" }})",
        };

        foreach (var write in Writes(1).Prepend("pledges(update: { id: 1, created_by: \"somebody\" })"))
            await ErrorAsync(host, write, BifrostExecutionError.AccessDeniedCode);
        foreach (var write in Writes(2))
            await host.OkAsync($"mutation {{ {write} }}", Ann);

        (await TextAsync(host, "SELECT COUNT(*) FROM pledges WHERE created_by IS NULL")).Should().Be("2");
    }

    /// <summary>A row with nothing to set is still judged by the version the caller read.</summary>
    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ARowOfOnlyServerColumns_WithAStaleToken_IsAConflict(string engine)
    {
        await using var host = await StartAsync(engine);
        const string stale = "id: 1, version: 4, created_by: \"somebody\"";
        const string current = "id: 1, version: 5, created_by: \"somebody\"";
        const string line = "lines: [{ id: 7, qty: 2 }]";

        foreach (var write in new[]
                 {
                     $"orders(update: {{ {stale} }})", $"orders(upsert: {{ {stale} }})", $"orders_batch(actions: [{{ upsert: {{ {stale} }} }}])",
                     $"orders(save: {{ {stale}, {line} }})", $"orders(sync: {{ {stale}, {line} }})",
                 })
            await ErrorAsync(host, write, BifrostExecutionError.ConflictCode);
        (await TextAsync(host, "SELECT qty FROM lines WHERE id = 7")).Should().Be("1");

        await host.OkAsync($"mutation {{ orders(save: {{ {current}, {line} }}) }}", Ann);
        (await TextAsync(host, "SELECT qty FROM lines WHERE id = 7")).Should().Be("2");
        (await TextAsync(host, "SELECT COUNT(*) FROM orders WHERE version = 5 AND created_by IS NULL")).Should().Be("1");
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ADeletedRow_StaysDeleted_WhenAnUpdateSendsNulls(string engine)
    {
        await using var host = await StartAsync(engine);
        const string nulls = "body: \"back\", deleted_at: null, deleted_by: null, removed_on: null, removed_by: null";

        await host.OkAsync($"mutation {{ notes(update: {{ id: 3, {nulls} }}) }}", Ann);
        await host.OkAsync($"mutation {{ notes_batch(actions: [{{ update: {{ id: 3, {nulls} }} }}]) }}", Ann);

        (await TextAsync(host, "SELECT COUNT(*) FROM notes WHERE id = 3 AND body = 'third' AND deleted_at IS NOT NULL AND deleted_by = 'bob'"))
            .Should().Be("1");
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task ADelete_NeedsTheDeleteAction_AndStampsTheCallerAndTheTime(string engine)
    {
        await using var host = await StartAsync(engine);

        await ErrorAsync(host, "notes(delete: { id: 1 })", BifrostExecutionError.AccessDeniedCode);
        (await TextAsync(host, $"SELECT COUNT(*) FROM notes WHERE id = 1 AND {Unset}")).Should().Be("1");

        await host.OkAsync("mutation { tasks(delete: { id: 1 }) }", Ann);
        await host.OkAsync("mutation { tasks_batch(actions: [{ delete: { id: 2 } }]) }", Ann);
        (await TextAsync(host,
            "SELECT COUNT(*) FROM tasks WHERE deleted_at > '2026-01-01' AND deleted_by = 'ann' AND removed_on > '2026-01-01' AND removed_by = 'ann'"))
            .Should().Be("2");
    }
}
