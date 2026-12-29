using System.Text.Json;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// <c>extensions.actionIndex</c> on PostgreSQL, behind the production host: the 0-based position,
/// in the client's <c>actions</c> list, of the batch action the database refused.
///
/// <para><c>projects</c> runs the set-based fast path from two actions
/// (<c>bulk-batch-threshold: 2</c>), whose statements cannot say which row broke a constraint:
/// the batch is replayed on the per-row path, which names it. <c>notes</c> raises
/// <c>VALIDATION_FAILED</c> from a trigger listed in <c>db-error-passthrough</c>, on the per-row
/// path. A run of inserts sharing one statement is narrowed under a savepoint.</para>
/// </summary>
public sealed class PostgresBatchActionIndexTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TABLE projects (
            id INT PRIMARY KEY,
            code TEXT NOT NULL CONSTRAINT projects_code_unique UNIQUE);
        INSERT INTO projects VALUES (1, 'A'), (2, 'B'), (3, 'C'), (4, 'D');
        CREATE TABLE notes (id SERIAL PRIMARY KEY, body TEXT NOT NULL, kind TEXT NULL);
        CREATE FUNCTION notes_no_shouting() RETURNS trigger LANGUAGE plpgsql AS $fn$
        BEGIN
          IF NEW.body = upper(NEW.body) THEN RAISE EXCEPTION 'Notes may not shout.' USING ERRCODE = 'P0001'; END IF;
          RETURN NEW;
        END $fn$;
        CREATE TRIGGER notes_no_shouting BEFORE INSERT OR UPDATE ON notes FOR EACH ROW EXECUTE FUNCTION notes_no_shouting();
        INSERT INTO notes (body) VALUES ('first');
        CREATE TABLE memos (id INT PRIMARY KEY, body TEXT NOT NULL);
        CREATE TRIGGER memos_no_shouting BEFORE INSERT OR UPDATE ON memos FOR EACH ROW EXECUTE FUNCTION notes_no_shouting();
        INSERT INTO memos VALUES (1, 'a'), (2, 'b'), (3, 'c');
        """;

    private static readonly string[] Metadata =
    {
        ":root { db-error-passthrough: P0001 }",
        "public.projects { bulk-batch-threshold: 2 }",
        "public.notes { bulk-batch-threshold: 0 }",
        "public.memos { bulk-batch-threshold: 2 }",
        "public.notes.kind { enum-values: memo, todo }",
    };

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("batch_action_index", Ddl, Metadata);
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task SetBasedBatch_UniqueViolation_IsReplayedPerRow_AndNamesTheAction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync(
            """
            mutation { projects_batch(actions: [
              { update: { id: 1, code: "A2" } },
              { update: { id: 2, code: "B2" } },
              { update: { id: 3, code: "C2" } },
              { update: { id: 4, code: "A2" } }]) }
            """);

        AssertActionError(reply, BifrostExecutionError.ConflictCode, 3);
        (await _host.CountAsync("SELECT count(*) FROM projects WHERE code LIKE '%2'")).Should().Be(0);
    }

    /// <summary>
    /// A trigger refusal listed in <c>db-error-passthrough</c> on the set-based fast path: the set
    /// statement cannot say which row the trigger refused, so the batch is replayed per row like
    /// a constraint refusal, and the answer names the action.
    /// </summary>
    [Fact]
    public async Task SetBasedBatch_ListedTriggerRefusal_IsReplayedPerRow_AndNamesTheAction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync(
            """
            mutation { memos_batch(actions: [
              { update: { id: 1, body: "quiet" } },
              { update: { id: 2, body: "LOUD" } },
              { update: { id: 3, body: "calm" } }]) }
            """);

        AssertActionError(reply, BifrostExecutionError.ValidationFailedCode, 1);
        PostgresGraphQlHost.FirstError(reply).GetProperty("message").GetString().Should().Be("Notes may not shout.");
        (await _host.CountAsync("SELECT count(*) FROM memos WHERE body IN ('a', 'b', 'c')")).Should().Be(3);
    }

    [Fact]
    public async Task SharedInsertStatement_TriggerRefusal_NamesTheRow()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // notes keeps the per-row path (bulk-batch-threshold: 0), where three consecutive
        // inserts share one INSERT statement and the trigger refuses its second row.
        var reply = await _host!.PostAsync(
            """
            mutation { notes_batch(actions: [
              { insert: { body: "one" } },
              { insert: { body: "SHOUT" } },
              { insert: { body: "three" } }]) }
            """);

        AssertActionError(reply, BifrostExecutionError.ValidationFailedCode, 1);
        (await _host.CountAsync("SELECT count(*) FROM notes")).Should().Be(1);
    }

    [Fact]
    public async Task TransformerRefusal_InsideARunOfInserts_NamesTheRow()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        // The run's rows are transformed one by one before the shared statement; the third is
        // refused by enum-values validation.
        var reply = await _host!.PostAsync(
            """
            mutation { notes_batch(actions: [
              { insert: { body: "one", kind: "memo" } },
              { insert: { body: "two", kind: "todo" } },
              { insert: { body: "three", kind: "shout" } }]) }
            """);

        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Contain("must be one of");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task TriggerRefusal_OnAnUpdate_NamesTheAction()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);

        var reply = await _host!.PostAsync(
            """
            mutation { notes_batch(actions: [
              { insert: { body: "fine" } },
              { delete: { id: 999 } },
              { update: { id: 1, body: "LOUD" } }]) }
            """);

        AssertActionError(reply, BifrostExecutionError.ValidationFailedCode, 2);
    }

    private static void AssertActionError(JsonDocument reply, string code, int index)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, error.GetRawText());
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(index);
    }
}
