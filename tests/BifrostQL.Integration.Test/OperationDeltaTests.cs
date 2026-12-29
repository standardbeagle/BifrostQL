using System.Collections.Concurrent;
using System.Globalization;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Operations;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>DeltaAsync</c> writes an operation's rows through the batch pipeline, as the caller, in the
/// operation's own transaction: a run of inserted rows is one <c>INSERT … RETURNING</c> whatever its
/// size, under neither <c>batch-max-size</c> nor <c>bulk-batch-threshold</c>, and the chain sees the
/// write's connection for every row. Statement-level triggers record each write statement the
/// database ran on <c>items</c>, under the caller that wrote it.
/// </summary>
public sealed class OperationDeltaTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE items (id SERIAL PRIMARY KEY, owner_id INT NOT NULL, n INT NOT NULL);
        CREATE TABLE write_statements (owner_id INT NOT NULL, kind TEXT NOT NULL);
        CREATE FUNCTION count_write() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF TG_OP = 'DELETE' THEN
                INSERT INTO write_statements SELECT DISTINCT owner_id, TG_OP FROM old_rows;
            ELSE
                INSERT INTO write_statements SELECT DISTINCT owner_id, TG_OP FROM new_rows;
            END IF;
            RETURN NULL;
        END $$;
        CREATE TRIGGER items_insert_statements AFTER INSERT ON items
            REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE TRIGGER items_update_statements AFTER UPDATE ON items
            REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE TRIGGER items_delete_statements AFTER DELETE ON items
            REFERENCING OLD TABLE AS old_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE TABLE stock (id INT PRIMARY KEY, owner_id INT NOT NULL, n INT NOT NULL);
        INSERT INTO stock SELECT g, CASE WHEN g <= 300 THEN 20 ELSE 21 END, g FROM generate_series(1, 600) g;
        CREATE TRIGGER stock_update_statements AFTER UPDATE ON stock
            REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE TRIGGER stock_delete_statements AFTER DELETE ON stock
            REFERENCING OLD TABLE AS old_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE TABLE dated (id INT PRIMARY KEY, owner_id INT NOT NULL, d DATE NOT NULL);
        INSERT INTO dated SELECT g, 30, DATE '2026-01-01' FROM generate_series(1, 61) g;
        CREATE TRIGGER dated_update_statements AFTER UPDATE ON dated
            REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION count_write();
        CREATE FUNCTION refuse_dated_staging() RETURNS event_trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_event_trigger_ddl_commands() c
                       JOIN pg_attribute a ON a.attrelid = c.objid
                       WHERE c.classid = 'pg_class'::regclass AND a.attname = '__c_d') THEN
                RAISE EXCEPTION 'the test refuses every staging clone of dated';
            END IF;
        END $$;
        CREATE EVENT TRIGGER refuse_dated_staging ON ddl_command_end WHEN TAG IN ('CREATE TABLE AS')
            EXECUTE FUNCTION refuse_dated_staging();
        """;

    private readonly ConcurrentQueue<(string User, bool SawConnection, string? Operation)> _chainRuns = new();
    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "operation_delta", Ddl,
            new[]
            {
                ":root { operations: insertRows[clerk], insertRowsThenThrow[clerk], rewriteStock[clerk], redateAll[clerk] }",
                "public.items.owner_id { populate: host }",
            },
            bifrost: options => options
                .AddOperation<InsertRows>()
                .AddOperation<InsertRowsThenThrow>()
                .AddOperation<RewriteStock>()
                .AddOperation<RedateAll>()
                .AddMutationTransformers(new IMutationTransformer[] { new StampOwner_RefuseThirteen(_chainRuns) }));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Delta_WritesItsInsertedRowsInOneInsert_InTheOperationsTransaction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // 300 is past the default batch-max-size (100) and bulk-batch-threshold (50).
        foreach (var (user, count) in new[] { ("7", 1), ("8", 300) })
        {
            var reply = await _host!.PostAsync($$"""mutation { insertRows(count: {{count}}) }""", user, "clerk");

            PostgresGraphQlHost.AssertNoErrors(reply);
            reply.RootElement.GetProperty("data").GetProperty("insertRows").GetInt32().Should().Be(count);
            (await _host.CountAsync($"SELECT count(*) FROM items WHERE owner_id = {user}")).Should().Be(count);
            (await _host.RowsAsync($"SELECT kind FROM write_statements WHERE owner_id = {user}"))
                .Select(r => r["kind"]).Should().Equal(new[] { "INSERT" }, "{0} rows, one INSERT and no other write", count);
            _chainRuns.Where(r => r.User == user).Should().HaveCount(count).And.OnlyContain(r => r.SawConnection && r.Operation == "insertRows");
        }

        var thrown = await _host!.PostAsync("""mutation { insertRowsThenThrow }""", "10", "clerk");
        PostgresGraphQlHost.FirstError(thrown);
        (await _host.CountAsync("SELECT count(*) FROM items WHERE owner_id = 10")).Should().Be(0,
            "the rows were written in the operation's transaction, which the throw rolled back");
    }

    [Fact]
    public async Task Delta_RefusesWhole_WhenATransformerRefusesOneRow()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync("""mutation { insertRows(count: 25) }""", "9", "clerk");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Contain("thirteen");
        (await _host.CountAsync("SELECT count(*) FROM items WHERE owner_id = 9")).Should().Be(0);
        (await _host.CountAsync("SELECT count(*) FROM write_statements WHERE owner_id = 9")).Should().Be(0);
    }

    [Fact]
    public async Task Delta_WritesItsUpdatedAndDeletedRowsSetBased_InTheOperationsTransaction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // 120 updates and 60 deletes: past bulk-batch-threshold (50), on a table no hook or
        // write-transaction transformer applies to.
        var reply = await _host!.PostAsync("""mutation { rewriteStock(owner: 20, thenThrow: false) }""", "7", "clerk");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("rewriteStock").GetInt32().Should().Be(180);
        (await _host.RowsAsync("SELECT kind FROM write_statements WHERE owner_id = 20 ORDER BY kind"))
            .Select(r => r["kind"]).Should().Equal(new[] { "DELETE", "UPDATE" }, "180 rows, one UPDATE and one DELETE");
        (await _host.CountAsync("SELECT count(*) FROM stock WHERE owner_id = 20 AND n > 1000")).Should().Be(120);
        (await _host.CountAsync("SELECT count(*) FROM stock WHERE owner_id = 20")).Should().Be(240);

        var thrown = await _host.PostAsync("""mutation { rewriteStock(owner: 21, thenThrow: true) }""", "7", "clerk");
        PostgresGraphQlHost.FirstError(thrown);
        (await _host.CountAsync("SELECT count(*) FROM stock WHERE owner_id = 21 AND n > 1000")).Should().Be(0,
            "the set-based writes ran in the operation's transaction, which the throw rolled back");
        (await _host.CountAsync("SELECT count(*) FROM stock WHERE owner_id = 21")).Should().Be(300);
        (await _host.CountAsync("SELECT count(*) FROM write_statements WHERE owner_id = 21")).Should().Be(0);
    }

    [Fact]
    public async Task Delta_WhoseStagingFails_WritesPerRow_OnTheSameTransaction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // The event trigger refuses the staging clone of dated (the only table with a staged
        // __c_d column), so staging fails after the operation has already written row 61. It
        // fails on the database, whatever values or types the staging load learns to accept.
        var reply = await _host!.PostAsync("""mutation { redateAll }""", "7", "clerk");

        PostgresGraphQlHost.AssertNoErrors(reply);
        reply.RootElement.GetProperty("data").GetProperty("redateAll").GetInt32().Should().Be(60);
        (await _host.CountAsync("SELECT count(*) FROM dated WHERE d = DATE '2026-02-02'")).Should().Be(60);
        (await _host.CountAsync("SELECT count(*) FROM dated WHERE id = 61 AND d = DATE '2026-03-03'")).Should().Be(1,
            "the operation's write before the delta survives the staging rollback");
        (await _host.CountAsync("SELECT count(*) FROM write_statements WHERE owner_id = 30 AND kind = 'UPDATE'"))
            .Should().Be(61, "the delta fell back to one UPDATE per row, after the operation's own UPDATE");
    }

    private static BifrostDelta Rows(int count) => new()
    {
        Inserted = Enumerable.Range(1, count)
            .Select(n => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["n"] = n }).ToList(),
    };

    private sealed class InsertRows : IBifrostOperation
    {
        public string Name => "insertRows";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => "(count: Int!): Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
            => await context.DeltaAsync("items", Rows(context.GetArgument<int>("count")));
    }

    private sealed class InsertRowsThenThrow : IBifrostOperation
    {
        public string Name => "insertRowsThenThrow";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            await context.DeltaAsync("items", Rows(25));
            throw new BifrostQL.Core.Resolvers.BifrostExecutionError("after the delta");
        }
    }

    /// <summary>
    /// Updates row 61 on its own, then sets the date of rows 1–60 in one delta.
    /// </summary>
    private sealed class RedateAll : IBifrostOperation
    {
        public string Name => "redateAll";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => ": Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            await context.UpdateAsync("dated", new Dictionary<string, object?> { ["id"] = 61, ["d"] = new DateOnly(2026, 3, 3) });
            return await context.DeltaAsync("dated", new BifrostDelta
            {
                Updated = Enumerable.Range(1, 60)
                    .Select(id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = id, ["d"] = new DateOnly(2026, 2, 2) }).ToList(),
            });
        }
    }

    /// <summary>
    /// Raises <c>n</c> by 1000 on the owner's first 120 stock rows and deletes the next 60, in one
    /// delta; then throws when asked to.
    /// </summary>
    private sealed class RewriteStock : IBifrostOperation
    {
        public string Name => "rewriteStock";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => "(owner: Int!, thenThrow: Boolean!): Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            var first = context.GetArgument<int>("owner") == 20 ? 1 : 301;
            var affected = await context.DeltaAsync("stock", new BifrostDelta
            {
                Updated = Enumerable.Range(first, 120)
                    .Select(id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = id, ["n"] = id + 1000 }).ToList(),
                Deleted = Enumerable.Range(first + 120, 60)
                    .Select(id => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = id }).ToList(),
            });
            if (context.GetArgument<bool>("thenThrow"))
                throw new BifrostQL.Core.Resolvers.BifrostExecutionError("after the delta");
            return affected;
        }
    }

    /// <summary>
    /// Requires the write transaction; stamps the caller as owner, records whether it saw the
    /// write's connection, and refuses caller 9's row whose <c>n</c> is 13.
    /// </summary>
    private sealed class StampOwner_RefuseThirteen(ConcurrentQueue<(string, bool, string?)> runs) : IMutationTransformer
    {
        public int Priority => 200;

        public bool RequiresWriteTransaction(IDbTable table) => table.DbName == "items";

        // It judges a row by the caller and the row alone, so the rows may share their INSERT.
        public bool ChecksBatchBeforeWriting(IDbTable table) => true;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => mutationType == MutationType.Insert && table.DbName == "items";

        public ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            var user = PolicyIdentity.FromUserContext(context.UserContext).Id;
            runs.Enqueue((user, context.Connection is not null && context.Transaction is not null, context.Operation?.Name));
            data["owner_id"] = int.Parse(user, CultureInfo.InvariantCulture);
            var refused = user == "9" && Convert.ToInt32(data["n"], CultureInfo.InvariantCulture) == 13;
            return ValueTask.FromResult(new MutationTransformResult
            {
                MutationType = mutationType,
                Data = data,
                Errors = refused ? new[] { "row thirteen is refused" } : Array.Empty<string>(),
            });
        }
    }
}
