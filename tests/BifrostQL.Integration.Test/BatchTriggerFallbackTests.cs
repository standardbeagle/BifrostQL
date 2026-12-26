using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A batch whose rows share a statement answers what single writes answer when a trigger changes a later
/// row of the run, or cannot take several rows at once.
/// </summary>
public sealed class BatchTriggerFallbackTests
{
    private sealed class ClosedIsFinal : IMutationTransformer
    {
        public int Priority => 200;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => table.DbName == "tickets" && mutationType == MutationType.Update;

        public ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            if (context.CurrentRow?["status"] as string == "closed")
                throw new BifrostExecutionError("A closed ticket is final.");
            return ValueTask.FromResult(new MutationTransformResult { MutationType = mutationType, Data = data });
        }
    }

    [SkippableFact]
    public async Task A_host_rule_sees_the_state_an_earlier_row_of_the_run_left()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("host rule",
            """
            CREATE TABLE tickets (id INT PRIMARY KEY, status TEXT NOT NULL, title TEXT NOT NULL);
            INSERT INTO tickets VALUES (1, 'open', 'a'), (2, 'open', 'b');
            CREATE FUNCTION close_next() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.title = 'close next' THEN UPDATE tickets SET status = 'closed' WHERE id = NEW.id + 1; END IF;
                RETURN NULL;
            END $$;
            CREATE TRIGGER close_next AFTER UPDATE ON tickets FOR EACH ROW EXECUTE FUNCTION close_next();
            """,
            new[] { "public.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed; bulk-batch-threshold: 2 }" },
            bifrost: options => options.AddMutationTransformers(new IMutationTransformer[] { new ClosedIsFinal() }));

        var reply = await host.PostAsync(
            """mutation { tickets_batch(actions: [{ update: { id: 1, title: "close next" } }, { update: { id: 2, title: "late" } }]) }""");

        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Contain("closed ticket is final");
        (await host.CountAsync("SELECT count(*) FROM tickets WHERE title IN ('a', 'b') AND status = 'open'")).Should().Be(2);
    }

    [SkippableFact]
    public async Task Postgres_a_trigger_that_writes_a_later_row_of_the_run_is_run_again_per_row()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("sibling trigger",
            """
            CREATE TABLE contacts (id INT PRIMARY KEY, name TEXT NOT NULL, touched INT NOT NULL DEFAULT 0, version INT NOT NULL);
            INSERT INTO contacts VALUES (1, 'a', 0, 1), (2, 'b', 0, 2);
            CREATE FUNCTION touch_others() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF pg_trigger_depth() = 1 THEN UPDATE contacts SET touched = touched + 1 WHERE id > NEW.id; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER touch_others BEFORE UPDATE ON contacts FOR EACH ROW EXECUTE FUNCTION touch_others();
            """,
            new[] { "public.contacts { concurrency-token: version; bulk-batch-threshold: 2 }" });

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", version: 1 } }, { update: { id: 2, name: "y", version: 2 } }]) }"""));

        (await host.CountAsync("SELECT count(*) FROM contacts WHERE (id = 1 AND name = 'x' AND touched = 0) OR (id = 2 AND name = 'y' AND touched = 1)"))
            .Should().Be(2);
    }

    [SkippableFact]
    public async Task Updates_and_soft_deletes_of_a_state_machine_table_are_written_once()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        // A sequence keeps what an undone attempt took from it, so it counts the attempts.
        await using var host = await PostgresGraphQlHost.StartAsync("soft delete states",
            """
            CREATE TABLE tickets (id INT PRIMARY KEY, status TEXT NOT NULL, title TEXT NOT NULL, deleted_at TIMESTAMPTZ NULL);
            INSERT INTO tickets SELECT i, 'open', 'a' FROM generate_series(1, 4) i;
            CREATE SEQUENCE fired;
            CREATE FUNCTION count_fired() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN PERFORM nextval('fired'); RETURN NULL; END $$;
            CREATE TRIGGER count_fired AFTER UPDATE ON tickets FOR EACH ROW EXECUTE FUNCTION count_fired();
            """,
            new[] { "public.tickets { state-column: status; initial-state: open; states: open,closed; transitions: open->closed; soft-delete: deleted_at; bulk-batch-threshold: 2 }" });

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { tickets_batch(actions: [{ update: { id: 1, title: "x" } }, { update: { id: 2, title: "y" } }, { delete: { id: 3 } }, { delete: { id: 4 } }]) }"""));

        (await host.CountAsync("SELECT count(*) FROM tickets WHERE deleted_at IS NOT NULL")).Should().Be(2);
        (await host.CountAsync("SELECT last_value FROM fired")).Should().Be(4);
    }

    [SkippableTheory]
    [InlineData("SET @id = (SELECT id FROM inserted);")]
    [InlineData("IF (SELECT COUNT(*) FROM inserted) > 1 THROW 50001, 'One row at a time.', 1;")]
    public async Task SqlServer_a_trigger_that_takes_one_row_is_run_again_per_row(string body)
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("single row trigger", new[]
        {
            """
            CREATE TABLE contacts (id INT PRIMARY KEY, name NVARCHAR(20) NOT NULL, version INT NOT NULL);
            INSERT INTO contacts VALUES (1, N'a', 1), (2, N'b', 2);
            """,
            $"""
            CREATE TRIGGER one_row ON contacts AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                DECLARE @id INT;
                {body}
            END
            """,
        }, new[] { "dbo.contacts { concurrency-token: version; bulk-batch-threshold: 2 }" });

        PostgresGraphQlHost.AssertNoErrors(await host.PostAsync(
            """mutation { contacts_batch(actions: [{ update: { id: 1, name: "x", version: 1 } }, { update: { id: 2, name: "y", version: 2 } }]) }"""));

        var stored = await host.PostAsync("""{ contacts(sort: [id_asc]) { data { name } } }""");
        PostgresGraphQlHost.AssertNoErrors(stored);
        stored.RootElement.GetProperty("data").GetProperty("contacts").GetProperty("data").EnumerateArray()
            .Select(r => r.GetProperty("name").GetString()).Should().Equal("x", "y");
    }
}
