using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.MySql;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A refusal the database's own SQL decides reaches the client with the code the model declares:
/// <c>:root { db-refusal: … }</c> for a trigger or function whose message starts with a declared
/// prefix, and a table's <c>db-refusal-constraint</c> for a named unique constraint. Everything
/// undeclared keeps the answer it had, and no driver detail or value travels. Real engines through
/// the production registrar.
/// </summary>
public sealed class DeclaredRefusalIntegrationTests
{
    private const string Generic = "A database error occurred while processing the request.";
    private const string Internal = "internal-only-7c1d";

    private const string PgDdl =
        $$"""
        CREATE TABLE bookings (
            id INT PRIMARY KEY,
            slot INT NOT NULL CONSTRAINT bookings_slot_unique UNIQUE,
            ref_code VARCHAR(20) NOT NULL CONSTRAINT bookings_ref_unique UNIQUE,
            hours INT NOT NULL CONSTRAINT bookings_hours_range CHECK (hours BETWEEN 0 AND 24),
            note VARCHAR(50));
        CREATE FUNCTION bookings_guard() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF NEW.note = 'check' THEN
                RAISE EXCEPTION 'booking_refused: The studio is closed that day.'
                    USING ERRCODE = '23514', DETAIL = '{{Internal}} detail', HINT = '{{Internal}} hint', CONSTRAINT = '{{Internal}}_constraint';
            ELSIF NEW.note = 'raise' THEN
                RAISE EXCEPTION 'Locked: This week is locked.';
            ELSIF NEW.note = 'other-code' THEN
                RAISE EXCEPTION 'booking_refused: {{Internal}}' USING ERRCODE = 'BQ001';
            ELSIF NEW.note = 'not-anchored' THEN
                RAISE EXCEPTION '{{Internal}} Locked: x';
            ELSIF NEW.note = 'bare' THEN
                RAISE EXCEPTION 'Locked:';
            END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER bookings_guard BEFORE INSERT OR UPDATE ON bookings FOR EACH ROW EXECUTE FUNCTION bookings_guard();
        INSERT INTO bookings VALUES (1, 1, 'a', 8, NULL);
        """;

    private static readonly string[] SqlBatches =
    {
        """
        CREATE TABLE bookings (
            id INT PRIMARY KEY,
            slot INT NOT NULL CONSTRAINT bookings_slot_unique UNIQUE,
            ref_code NVARCHAR(20) NOT NULL CONSTRAINT bookings_ref_unique UNIQUE,
            hours INT NOT NULL CONSTRAINT bookings_hours_range CHECK (hours BETWEEN 0 AND 24),
            note NVARCHAR(50));
        INSERT INTO bookings VALUES (1, 1, N'a', 8, NULL);
        """,
        $"""
        CREATE TRIGGER bookings_guard ON bookings AFTER INSERT, UPDATE AS
        BEGIN
            SET NOCOUNT ON;
            IF EXISTS (SELECT 1 FROM inserted WHERE note = 'check') THROW 51000, 'booking_refused: The studio is closed that day.', 1;
            IF EXISTS (SELECT 1 FROM inserted WHERE note = 'raise') RAISERROR('Locked: This week is locked.', 16, 1);
            IF EXISTS (SELECT 1 FROM inserted WHERE note = 'other-code') THROW 51999, 'booking_refused: {Internal}', 1;
            IF EXISTS (SELECT 1 FROM inserted WHERE note = 'not-anchored') RAISERROR('{Internal} Locked: x', 16, 1);
            IF EXISTS (SELECT 1 FROM inserted WHERE note = 'bare') RAISERROR('Locked:', 16, 1);
            IF EXISTS (SELECT 1 FROM inserted WHERE note IS NOT NULL) ROLLBACK;
        END
        """,
    };

    private const string ConstraintRule =
        "{ db-refusal-constraint: bookings_slot_unique -> slot_taken; constraint-messages: bookings_slot_unique[slot] = That slot is taken. }";

    private static string Insert(string note, int id = 2, int slot = 2, string code = "b", int hours = 1)
        => $$"""mutation { bookings(insert: { id: {{id}}, slot: {{slot}}, ref_code: "{{code}}", hours: {{hours}}, note: "{{note}}" }) }""";

    private static async Task AssertPrefixRules(Func<string, Task<JsonDocument>> post, string undeclaredCheckCode)
    {
        AssertRefusal(await post(Insert("check")), "booking_refused", "The studio is closed that day.");
        AssertRefusal(await post(Insert("raise")), "week_locked", "This week is locked.");
        AssertRefusal(await post("""mutation { bookings(update: { id: 1, note: "check" }) }"""), "booking_refused", "The studio is closed that day.");

        // Another code, a prefix that is not at the start, and a prefix with nothing after it are
        // not declared: the sanitized answer, exactly.
        foreach (var note in new[] { "other-code", "not-anchored", "bare" })
            AssertRefusal(await post(Insert(note)), BifrostExecutionError.DatabaseErrorCode, Generic);

        // The engine's own check refusal carries no declared prefix.
        AssertRefusal(await post(Insert("ok", hours: 31)), undeclaredCheckCode, BifrostExecutionError.CheckViolationMessage);
    }

    private static async Task AssertBatchNamesTheRow(Func<string, Task<JsonDocument>> post)
    {
        var rows = string.Join(", ", Enumerable.Range(10, 60).Select(i =>
            $$"""{ insert: { id: {{i}}, slot: {{i}}, ref_code: "r{{i}}", hours: 1, note: {{(i == 40 ? "\"check\"" : "null")}} } }"""));
        var error = AssertRefusal(await post($$"""mutation { bookings_batch(actions: [{{rows}}]) }"""),
            "booking_refused", "The studio is closed that day.");
        error.GetProperty("extensions").GetProperty("actionIndex").GetInt32().Should().Be(30, "the refused row is named, on the set-based path too");
    }

    private static async Task AssertConstraintRules(Func<string, Task<JsonDocument>> post)
    {
        var taken = AssertRefusal(await post(Insert("ok", slot: 1)), "slot_taken", "That slot is taken.");
        taken.GetProperty("extensions").GetProperty("constraint").GetString().Should().Be("bookings_slot_unique");
        taken.GetProperty("extensions").GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Equal("slot");

        // Control: a unique constraint nobody declared keeps CONFLICT and today's sentence.
        AssertRefusal(await post(Insert("ok", code: "a")), BifrostExecutionError.ConflictCode, "A record with this Ref Code already exists.");
    }

    private static JsonElement AssertRefusal(JsonDocument reply, string code, string message)
    {
        var error = PostgresGraphQlHost.FirstError(reply);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be(code, error.GetRawText());
        error.GetProperty("message").GetString().Should().Be(message);
        reply.RootElement.GetRawText().Should().NotContain(Internal, "no undeclared text, detail or hint reaches the wire");
        return error;
    }

    [SkippableFact]
    public async Task Postgres()
    {
        Skip.If(PostgresGraphQlHost.Master is null, PostgresGraphQlHost.SkipReason);
        await using var host = await PostgresGraphQlHost.StartAsync("declared refusals", PgDdl, new[]
        {
            ":root { db-refusal: 23514 prefix booking_refused: | P0001 prefix Locked: -> week_locked }",
            $"public.bookings {ConstraintRule}",
        });
        Task<JsonDocument> Post(string query) => host.PostAsync(query);

        await AssertPrefixRules(Post, BifrostExecutionError.CheckViolationCode);
        await AssertBatchNamesTheRow(Post);
        await AssertConstraintRules(Post);
        (await host.CountAsync("SELECT count(*) FROM bookings")).Should().Be(1);
    }

    [SkippableFact]
    public async Task SqlServer()
    {
        Skip.IfNot(SqlServerGraphQlHost.IsConfigured, SqlServerGraphQlHost.SkipReason);
        await using var host = await SqlServerGraphQlHost.StartAsync("declared refusals", SqlBatches, new[]
        {
            ":root { db-refusal: 51000 prefix booking_refused: | 50000 prefix Locked: -> week_locked }",
            $"dbo.bookings {ConstraintRule}",
        });
        Task<JsonDocument> Post(string query) => host.PostAsync(query);

        await AssertPrefixRules(Post, BifrostExecutionError.CheckViolationCode);
        await AssertBatchNamesTheRow(Post);
        await AssertConstraintRules(Post);
    }

    [SkippableFact]
    public async Task MySql_AUniqueConstraint()
    {
        Skip.IfNot(TestDatabases.IsConfigured(TestEngine.MySql), TestDatabases.NotConfiguredReason(TestEngine.MySql));
        await using var db = await TestDatabases.CreateAsync(TestEngine.MySql, "declared refusals");
        await db.ExecuteAsync(
            """
            CREATE TABLE bookings (id INT PRIMARY KEY, slot INT NOT NULL, ref_code VARCHAR(20) NOT NULL, hours INT NOT NULL, note VARCHAR(50),
                CONSTRAINT bookings_slot_unique UNIQUE (slot), CONSTRAINT bookings_ref_unique UNIQUE (ref_code))
            """);
        await db.ExecuteAsync("INSERT INTO bookings VALUES (1, 1, 'a', 8, NULL)");
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        await using var host = await ConstraintFieldNamingTests.Host.StartAsync("mysql", db.ConnectionString, $"*.bookings {ConstraintRule}");

        await AssertConstraintRules(host.PostAsync);
    }

    [Fact]
    public async Task Sqlite_AUniqueIndex()
    {
        // SQLite reports only the refused columns, so the name is the index the model has on them.
        var path = Path.Join(Path.GetTempPath(), $"bifrost-refusal-{Guid.NewGuid():N}.db");
        try
        {
            await using (var setup = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                await setup.OpenAsync();
                await using var command = setup.CreateCommand();
                command.CommandText =
                    """
                    CREATE TABLE bookings (id INT PRIMARY KEY, slot INT NOT NULL, ref_code TEXT NOT NULL UNIQUE, hours INT NOT NULL, note TEXT);
                    CREATE UNIQUE INDEX bookings_slot_unique ON bookings (slot);
                    INSERT INTO bookings VALUES (1, 1, 'a', 8, NULL);
                    """;
                await command.ExecuteNonQueryAsync();
            }
            DbConnFactoryResolver.Register(BifrostDbProvider.Sqlite, cs => new SqliteDbConnFactory(cs));
            await using var host = await ConstraintFieldNamingTests.Host.StartAsync(
                "sqlite", $"Data Source={path};Pooling=False", $"main.bookings {ConstraintRule}");

            await AssertConstraintRules(host.PostAsync);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
