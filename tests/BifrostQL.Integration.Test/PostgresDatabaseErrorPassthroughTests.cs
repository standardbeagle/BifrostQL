using System.Text.Json;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A write refused by a <c>CHECK</c> answers <c>CHECK_VIOLATION</c> naming the constraint, and a
/// trigger's <c>RAISE EXCEPTION</c> whose SQLSTATE the model lists in
/// <c>:root { db-error-passthrough: P0001 }</c> answers <c>VALIDATION_FAILED</c> with the sentence the
/// SQL wrote and the <c>USING CONSTRAINT</c> name. It holds on every GraphQL write path: a generated
/// insert and update, a <c>_batch</c> and a server operation. A raise with an unlisted SQLSTATE keeps
/// the sanitized <c>DATABASE_ERROR</c>, so its text never reaches the client.
/// </summary>
public sealed class PostgresDatabaseErrorPassthroughTests : IAsyncLifetime
{
    private const string Locked = "This week is locked. Ask an administrator to unlock it.";
    private const string Unlisted = "internal-only-7c1d: audit table is offline";

    private const string Ddl =
        $"""
        CREATE TABLE weeks (id INT PRIMARY KEY, locked BOOLEAN NOT NULL);
        CREATE TABLE entries (
            id SERIAL PRIMARY KEY,
            week_id INT NOT NULL REFERENCES weeks (id),
            hours INT NOT NULL CONSTRAINT entries_hours_range CHECK (hours BETWEEN 0 AND 24),
            note TEXT);
        CREATE FUNCTION entries_guard() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF (SELECT locked FROM weeks WHERE id = NEW.week_id) THEN
                RAISE EXCEPTION '{Locked}' USING CONSTRAINT = 'entries_week_unlocked', DETAIL = 'week ' || NEW.week_id;
            END IF;
            IF NEW.note = 'unlisted' THEN
                RAISE EXCEPTION '{Unlisted}' USING ERRCODE = 'BQ001';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER entries_guard BEFORE INSERT OR UPDATE ON entries FOR EACH ROW EXECUTE FUNCTION entries_guard();
        INSERT INTO weeks VALUES (1, false), (2, true);
        INSERT INTO entries (week_id, hours) VALUES (1, 8);
        """;

    private PostgresGraphQlHost? _host;

    public async Task InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "bifrost_db_error_passthrough", Ddl,
            new[] { ":root { db-error-passthrough: P0001; operations: logTwice[writer] }" },
            bifrost: options => options.AddOperation<LogTwice>());
    }

    public async Task DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [SkippableFact]
    public async Task CheckViolation_IsCheckViolation_NamingTheConstraint()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(
            await _host!.PostAsync("""mutation { entries(insert: { week_id: 1, hours: 31 }) }"""));

        error.GetProperty("message").GetString().Should().Be("The change does not satisfy a rule the database checks.");
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("CHECK_VIOLATION");
        error.GetProperty("extensions").GetProperty("constraint").GetString().Should().Be("entries_hours_range");
        error.GetRawText().Should().NotContain("31", "the refused value stays off the wire");
    }

    [SkippableFact]
    public async Task ListedRaise_OnInsert_AnswersTheSentence_AndTheConstraint()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        AssertLocked(await _host!.PostAsync("""mutation { entries(insert: { week_id: 2, hours: 8 }) }"""));
        (await _host.CountAsync("SELECT count(*) FROM entries WHERE week_id = 2")).Should().Be(0);
    }

    [SkippableFact]
    public async Task ListedRaise_OnUpdate_AnswersTheSentence()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        AssertLocked(await _host!.PostAsync("""mutation { entries(update: { id: 1, week_id: 2 }) }"""));
        (await _host.CountAsync("SELECT count(*) FROM entries WHERE id = 1 AND week_id = 1")).Should().Be(1);
    }

    [SkippableFact]
    public async Task ListedRaise_InABatch_AnswersTheSentence_AndRollsTheBatchBack()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        AssertLocked(await _host!.PostAsync(
            """mutation { entries_batch(actions: [{ insert: { week_id: 1, hours: 3, note: "batch-first" } }, { insert: { week_id: 2, hours: 4 } }]) }"""));
        (await _host.CountAsync("SELECT count(*) FROM entries WHERE note = 'batch-first'")).Should().Be(0);
    }

    [SkippableFact]
    public async Task ListedRaise_InsideAnOperation_AnswersTheSentence_AndRollsTheOperationBack()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        AssertLocked(await _host!.PostAsync("""mutation { logTwice(first: 1, then: 2) }""", "u-1", "writer"));
        (await _host.CountAsync("SELECT count(*) FROM entries WHERE note = 'op'")).Should().Be(0);
    }

    [SkippableFact]
    public async Task UnlistedRaise_KeepsTheSanitizedDatabaseError()
    {
        Skip.If(_host is null, PostgresGraphQlHost.SkipReason);

        var error = PostgresGraphQlHost.FirstError(
            await _host!.PostAsync("""mutation { entries(insert: { week_id: 1, hours: 2, note: "unlisted" }) }"""));

        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(BifrostExecutionError.DatabaseErrorCode);
        error.GetProperty("extensions").TryGetProperty("constraint", out _).Should().BeFalse();
        error.GetRawText().Should().NotContain("internal-only-7c1d");
    }

    private static void AssertLocked(JsonDocument reply)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("message").GetString().Should().Be(Locked);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("VALIDATION_FAILED");
        error.GetProperty("extensions").GetProperty("constraint").GetString().Should().Be("entries_week_unlocked");
        error.GetRawText().Should().NotContain("P0001").And.NotContain("week 2", "the DETAIL stays off the wire");
    }

    /// <summary>Logs an entry in week <c>first</c>, then one in week <c>then</c>, in one operation.</summary>
    private sealed class LogTwice : IBifrostOperation
    {
        public string Name => "logTwice";
        public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
        public string Signature => "(first: Int!, then: Int!): Int";

        public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
        {
            await context.InsertAsync("entries", new Dictionary<string, object?>
                { ["week_id"] = context.GetArgument<int>("first"), ["hours"] = 1, ["note"] = "op" });
            return await context.InsertAsync("entries", new Dictionary<string, object?>
                { ["week_id"] = context.GetArgument<int>("then"), ["hours"] = 1, ["note"] = "op" });
        }
    }
}
