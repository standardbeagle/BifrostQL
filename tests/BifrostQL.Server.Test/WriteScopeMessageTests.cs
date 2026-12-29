using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Test.OData;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// <c>write-scope-message</c>: a write refused only because its row is outside the caller's
    /// <c>auto-filter</c> or <c>policy-write-scope</c> answers the table's sentence, with the same
    /// <c>ACCESS_DENIED</c> and nothing written, on single writes and batches through the stack the
    /// production registrar composes. A table without the key, and every other refusal, keep their
    /// sentence; which writes are refused does not change.
    /// </summary>
    public sealed class WriteScopeMessageTests : IAsyncLifetime
    {
        // Holds a ';' and a ',', so the metadata value is wrapped in backticks.
        private const string ExpenseSentence =
            "You can't change this expense. You can change your own expenses, those of people you manage and those on projects you manage; ask an Administrator for anyone else's.";
        private const string TimeSentence =
            "You can't change this time. You can change your own time, the time of people you manage and time on projects you manage; ask an Administrator for anyone else's.";
        private const string AutoFilterGeneric = "The write is outside the caller's auto-filter scope.";

        private static readonly string[] Rules =
        {
            $"main.expenses {{ auto-filter: person_id:visible_person_ids; write-scope-message: `{ExpenseSentence}` }}",
            "main.pins { auto-filter: person_id:visible_person_ids }",
            $"main.time_entries {{ policy-write-scope: person_id = {{person_id}}; write-scope-message: `{TimeSentence}` }}",
            "main.notes { policy-actions: read; write-scope-message: `Unused.` ; auto-filter: person_id:visible_person_ids }",
        };

        private static readonly string[] Seed =
        {
            "CREATE TABLE expenses (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, amount INTEGER NOT NULL);",
            "INSERT INTO expenses VALUES (1, 1, 10), (2, 2, 20);",
            "CREATE TABLE pins (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, label TEXT NOT NULL);",
            "CREATE TABLE time_entries (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, hours INTEGER NOT NULL);",
            "INSERT INTO time_entries VALUES (1, 1, 1), (2, 2, 2);",
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL, body TEXT NOT NULL);",
            "INSERT INTO notes VALUES (1, 1, 'mine');",
        };

        private ODataRealDbHarness _db = null!;

        public async ValueTask InitializeAsync() => _db = await ODataRealDbHarness.StartAsync("write-scope-message", Rules, Seed);

        public async ValueTask DisposeAsync() => await _db.DisposeAsync();

        /// <summary>Person 1, a member: sees and writes only their own rows.</summary>
        private static Dictionary<string, object?> Member() => new()
        {
            ["user_id"] = "u-1",
            ["person_id"] = 1L,
            ["visible_person_ids"] = new object[] { 1L },
            ["roles"] = new[] { "member" },
        };

        private async Task<BifrostExecutionError?> WriteAsync(
            string table, MutationIntentAction action, Dictionary<string, object?> data, Dictionary<string, object?> caller)
        {
            try
            {
                await _db.Writes.ExecuteAsync(new MutationIntent
                {
                    Table = table,
                    Action = action,
                    Data = data,
                    UserContext = caller,
                    Endpoint = ODataRealDbHarness.EndpointPath,
                });
                return null;
            }
            catch (BifrostExecutionError ex)
            {
                return ex;
            }
        }

        [Fact]
        public async Task AnAutoFilterInsertForSomeoneElse_IsRefusedWithTheSentence_AndNothingIsWritten()
        {
            var refused = await WriteAsync("expenses", MutationIntentAction.Insert,
                new() { ["id"] = 3, ["person_id"] = 2, ["amount"] = 30 }, Member());

            refused.Should().NotBeNull();
            refused!.Message.Should().Be(ExpenseSentence);
            refused.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM expenses WHERE id = 3")).Should().Be(0L);
        }

        [Fact]
        public async Task AnAutoFilterUpdateMovingTheRowOut_IsRefusedWithTheSentence()
        {
            var refused = await WriteAsync("expenses", MutationIntentAction.Update,
                new() { ["id"] = 1, ["person_id"] = 2 }, Member());

            refused!.Message.Should().Be(ExpenseSentence);
            (await _db.ScalarAsync("SELECT person_id FROM expenses WHERE id = 1")).Should().Be(1L);
        }

        [Fact]
        public async Task ABatch_IsRefusedWithTheSentence_AndRollsBackWhole()
        {
            BifrostExecutionError? refused = null;
            try
            {
                await _db.Writes.ExecuteBatchAsync(new MutationBatchIntent
                {
                    Table = "expenses",
                    Actions = new[]
                    {
                        new MutationBatchAction(MutationIntentAction.Insert, new Dictionary<string, object?> { ["id"] = 4, ["person_id"] = 1, ["amount"] = 1 }),
                        new MutationBatchAction(MutationIntentAction.Insert, new Dictionary<string, object?> { ["id"] = 5, ["person_id"] = 2, ["amount"] = 1 }),
                    },
                    UserContext = Member(),
                    Endpoint = ODataRealDbHarness.EndpointPath,
                });
            }
            catch (BifrostExecutionError ex)
            {
                refused = ex;
            }

            refused!.Message.Should().Be(ExpenseSentence);
            refused.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM expenses WHERE id IN (4, 5)")).Should().Be(0L);
        }

        [Fact]
        public async Task AWriteScopeRefusal_OfAnInsertAndAnUpdate_AnswersTheSentence()
        {
            var insert = await WriteAsync("time_entries", MutationIntentAction.Insert,
                new() { ["id"] = 3, ["person_id"] = 2, ["hours"] = 3 }, Member());
            var update = await WriteAsync("time_entries", MutationIntentAction.Update,
                new() { ["id"] = 2, ["hours"] = 9 }, Member());

            insert!.Message.Should().Be(TimeSentence);
            insert.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            update!.Message.Should().Be(TimeSentence);
            update.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            (await _db.ScalarAsync("SELECT COUNT(*) FROM time_entries WHERE id = 3")).Should().Be(0L);
            (await _db.ScalarAsync("SELECT hours FROM time_entries WHERE id = 2")).Should().Be(2L);
        }

        [Fact]
        public async Task InScopeWrites_StillPass()
        {
            (await WriteAsync("expenses", MutationIntentAction.Insert,
                new() { ["id"] = 6, ["person_id"] = 1, ["amount"] = 6 }, Member())).Should().BeNull();
            (await WriteAsync("time_entries", MutationIntentAction.Update,
                new() { ["id"] = 1, ["hours"] = 7 }, Member())).Should().BeNull();
        }

        [Fact]
        public async Task ATableWithoutTheKey_KeepsThePlatformSentence()
        {
            var refused = await WriteAsync("pins", MutationIntentAction.Insert,
                new() { ["id"] = 1, ["person_id"] = 2, ["label"] = "x" }, Member());

            refused!.Message.Should().Be(AutoFilterGeneric);
        }

        [Fact]
        public async Task OtherRefusals_KeepTheirOwnSentence()
        {
            // A policy action refusal on a table that carries the key.
            var action = await WriteAsync("notes", MutationIntentAction.Insert,
                new() { ["id"] = 2, ["person_id"] = 1, ["body"] = "x" }, Member());
            // A claim missing from the caller's context.
            var noClaim = Member();
            noClaim.Remove("visible_person_ids");
            var missing = await WriteAsync("expenses", MutationIntentAction.Insert,
                new() { ["id"] = 7, ["person_id"] = 1, ["amount"] = 1 }, noClaim);

            action!.Message.Should().NotBe("Unused.");
            action.ErrorCode.Should().Be(BifrostExecutionError.AccessDeniedCode);
            missing!.Message.Should().NotBe(ExpenseSentence).And.Contain("visible_person_ids");
        }

        [Theory]
        [InlineData("main.pins { auto-filter: person_id:visible_person_ids; write-scope-message: ` ` }", "*the sentence is empty*")]
        [InlineData("main.plain { write-scope-message: Ask an Administrator. }", "*no 'auto-filter' or 'policy-write-scope'*")]
        public async Task ModelLoad_RefusesASentenceWithNothingToAnswer(string rule, string message)
        {
            var connString = $"Data Source=wsm_load_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            await using var keepAlive = new SqliteConnection(connString);
            await keepAlive.OpenAsync();
            await using (var cmd = keepAlive.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE pins (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL); " +
                                  "CREATE TABLE plain (id INTEGER PRIMARY KEY, person_id INTEGER NOT NULL);";
                await cmd.ExecuteNonQueryAsync();
            }

            var load = () => new DbModelLoader(new SqliteDbConnFactory(connString), new MetadataLoader(new[] { rule })).LoadAsync();

            await load.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        }
    }
}
