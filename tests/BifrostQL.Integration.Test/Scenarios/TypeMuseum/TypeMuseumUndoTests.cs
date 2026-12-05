using System.Text.Json;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.TypeMuseum;

/// <summary>
/// Deferred undo over the types whose round trip is easiest to get subtly wrong — 100 ns
/// datetime2, max-precision decimal, uuid, timestamptz/datetimeoffset and bytea/varbinary with
/// every byte value. A change is made through GraphQL and undone through GraphQL's <c>undo</c>;
/// the restored row must equal the oracle's snapshot exactly, with no false CONFLICT. The resumed
/// undo is interrupted by a trigger refusing one row's inverse (an error no conflict code covers,
/// so the set stays <c>undoing</c>), its claim lease is aged in SQL instead of waited out, and the
/// second <c>undo</c> must skip the row already reversed and finish the rest.
/// </summary>
public abstract partial class TypeMuseumTests<TEngine>
{
    private IReadOnlyList<(string Name, Kind Kind)> LedgerReadColumns =>
        Engine.LedgerColumns.Select(c => (c.Column, c.Kind)).Prepend(("id", Kind.Int)).ToList();

    private Task<Reading> LedgerOracleAsync() => Doors.OracleAsync(Fixture, "ledger", LedgerReadColumns, IdKey);

    private async Task<long> LedgerVersionAsync(int id) =>
        Convert.ToInt64((await Fixture.QueryAsync($"SELECT {Engine.Q("version")} FROM {Engine.Q("ledger")} WHERE {Engine.Q("id")} = {id}")).Single()[0]);

    private async Task<string> LedgerUpdateLiteralAsync(int id, bool after)
    {
        var fields = Engine.LedgerColumns.Select(c => $"{c.Column}: {GraphQlLiteral(after ? c.After : c.Before, c.Kind)}");
        return $"{{ id: {id}, {string.Join(", ", fields)}, version: {await LedgerVersionAsync(id)} }}";
    }

    private async Task<long> LatestChangeSetAsync()
    {
        var data = await Fixture.GraphQl.DataAsync("{ change_sets(sort: [id_desc], limit: 1) { data { id } } }");
        var id = data.GetProperty("change_sets").GetProperty("data")[0].GetProperty("id");
        return id.ValueKind == JsonValueKind.String ? long.Parse(id.GetString()!) : id.GetInt64();
    }

    private async Task<string> ChangeSetStateAsync(long changeSet) =>
        (string)(await Fixture.QueryAsync($"SELECT {Engine.Q("state")} FROM {Engine.Q("change_sets")} WHERE {Engine.Q("id")} = {changeSet}")).Single()[0]!;

    private Task<JsonElement> UndoAsync(long changeSet) =>
        Fixture.GraphQl.PostAsync($"mutation {{ undo(changeSetId: \"{changeSet}\") {{ changeSetId undoneRows conflictRows alreadyUndone conflicts {{ table key reason }} }} }}");

    private static string Describe(JsonElement reply) => MuseumGraphQl.Shorten(reply.ToString());

    private void AssertLedgerRow(Reading oracle, int id, bool after, string because)
    {
        var problems = Engine.LedgerColumns
            .Select(c => (c, expected: Canon.FromClr(after ? c.After : c.Before, c.Kind), actual: oracle[(id.ToString(), c.Column)]))
            .Where(x => x.expected != x.actual)
            .Select(x => $"ledger {id} {x.c.Column}: expected {Canon.Show(x.expected)} got {Canon.Show(x.actual)}")
            .ToList();
        problems.Should().BeEmpty(because + ": " + FrontDoors.Report(problems));
    }

    [SkippableFact]
    public async Task DeferrableUndo_RestoresEveryTrickyTypeExactly()
    {
        SkipUnlessReady();
        AssertLedgerRow(await LedgerOracleAsync(), 1, after: false, "the ledger starts at its 'before' values");

        await Fixture.GraphQl.DataAsync($"mutation {{ ledger(update: {await LedgerUpdateLiteralAsync(1, after: true)}) }}");
        AssertLedgerRow(await LedgerOracleAsync(), 1, after: true, "the update stores the 'after' values");
        var changeSet = await LatestChangeSetAsync();

        var reply = await UndoAsync(changeSet);

        reply.TryGetProperty("errors", out _).Should().BeFalse(Describe(reply));
        var undo = reply.GetProperty("data").GetProperty("undo");
        undo.GetProperty("undoneRows").GetInt32().Should().Be(1, Describe(reply));
        undo.GetProperty("conflictRows").GetInt32().Should().Be(0, Describe(reply));
        undo.GetProperty("conflicts").GetArrayLength().Should().Be(0);
        AssertLedgerRow(await LedgerOracleAsync(), 1, after: false, "undo restores the captured values");
        (await ChangeSetStateAsync(changeSet)).Should().Be("undone");

        var again = (await UndoAsync(changeSet)).GetProperty("data").GetProperty("undo");
        again.GetProperty("alreadyUndone").GetBoolean().Should().BeTrue();
        again.GetProperty("undoneRows").GetInt32().Should().Be(0);
    }

    [SkippableFact]
    public async Task DeferrableUndo_ResumedAfterAnInterruption_FinishesWithoutFalseConflicts()
    {
        SkipUnlessReady();
        SkipIfBroken("undo-resumed");
        // One change set over two rows. Undo replays newest first: row 3 is reversed, then the
        // trap refuses row 2's inverse with an error no conflict code covers, so the undo stops.
        var batch = $"mutation {{ ledger_batch(actions: [{{ update: {await LedgerUpdateLiteralAsync(2, after: true)} }}, {{ update: {await LedgerUpdateLiteralAsync(3, after: true)} }}]) }}";
        await Fixture.GraphQl.DataAsync(batch);
        var changeSet = await LatestChangeSetAsync();
        var afterUpdate = await LedgerOracleAsync();
        AssertLedgerRow(afterUpdate, 2, after: true, "the batch updates row 2");
        AssertLedgerRow(afterUpdate, 3, after: true, "the batch updates row 3");

        await Fixture.ExecAsync($"INSERT INTO {Engine.Q("undo_trap")} ({Engine.Q("id")}) VALUES (2)");
        JsonElement interrupted;
        try
        {
            interrupted = await UndoAsync(changeSet);
        }
        finally
        {
            await Fixture.ExecAsync($"DELETE FROM {Engine.Q("undo_trap")}");
        }

        interrupted.TryGetProperty("errors", out var errors).Should().BeTrue("the trapped row stops the undo: " + Describe(interrupted));
        errors[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("DATABASE_ERROR", Describe(interrupted));
        (await ChangeSetStateAsync(changeSet)).Should().Be("undoing");
        var midway = await LedgerOracleAsync();
        AssertLedgerRow(midway, 3, after: false, "row 3 was reversed before the interruption");
        AssertLedgerRow(midway, 2, after: true, "row 2's inverse was refused and rolled back");

        // The lease an interrupted undo leaves behind is five minutes; age it rather than wait.
        await Fixture.ExecAsync($"UPDATE {Engine.Q("change_sets")} SET {Engine.Q("reversed_at")} = {Engine.AgedClaimSql} WHERE {Engine.Q("id")} = {changeSet}");

        var resumed = await UndoAsync(changeSet);

        resumed.TryGetProperty("errors", out _).Should().BeFalse(Describe(resumed));
        var undo = resumed.GetProperty("data").GetProperty("undo");
        undo.GetProperty("conflictRows").GetInt32().Should().Be(0, "row 3 is already reversed, not changed since: " + Describe(resumed));
        undo.GetProperty("conflicts").GetArrayLength().Should().Be(0, Describe(resumed));
        var restored = await LedgerOracleAsync();
        AssertLedgerRow(restored, 2, after: false, "the resumed undo reverses row 2");
        AssertLedgerRow(restored, 3, after: false, "row 3 stays reversed");
        (await ChangeSetStateAsync(changeSet)).Should().Be("undone");
    }
}
