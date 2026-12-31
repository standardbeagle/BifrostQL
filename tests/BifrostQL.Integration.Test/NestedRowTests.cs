using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A <c>save</c> or <c>sync</c> writes a nested row only under the parent it is nested in. A row that
/// hangs under another parent, does not exist, or is hidden from the caller gets one answer, and nothing
/// of the tree is saved.
/// </summary>
public abstract class NestedRowTests : IAsyncLifetime
{
    private const string Refusal =
        "This save names a row that was not found under the record it is nested in, so nothing was saved. Reload the record and try again.";
    private const string RootRefusal =
        "The record this save changes was not found, so nothing was saved, and neither were the rows under it.";

    private readonly TestEngine? _engine;

    protected NestedRowTests(TestEngine? engine) => _engine = engine;

    private protected OrdersHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        if (_engine is not { } engine || TestDatabases.IsConfigured(engine))
            Host = await OrdersHost.StartAsync(_engine, "nested_rows");
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is not null)
            await Host.DisposeAsync();
    }

    private protected void SkipWithoutServer()
        => Assert.SkipWhen(Host is null, _engine is { } engine ? TestDatabases.NotConfiguredReason(engine) : "");

    // ---- save: a row of another parent ----

    [Theory]
    [InlineData("an update", """orders(save: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 3, quantity: 42 }] })""")]
    [InlineData("a delete", """orders(save: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 3, _op: delete }] })""")]
    [InlineData("the row with key 0", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40 }, { id: 0, quantity: 42 }] })""")]
    [InlineData("a parent with key 0", """orders(save: { id: 0, status: "paid", order_items: [{ id: 0, quantity: 40 }, { id: 3, quantity: 42 }] })""")]
    [InlineData("an update two levels down", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 4, body: "x" }, { id: 1, body: "y" }] }] })""")]
    [InlineData("a delete two levels down", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 4, body: "x" }, { id: 3, _op: delete }] }] })""")]
    [InlineData("a row above a new one", """orders(save: { id: 1, status: "paid", order_items: [{ id: 3, quantity: 42, item_notes: [{ body: "new" }] }] })""")]
    [InlineData("under a new parent", """orders(save: { customer_id: 5, region: "east", status: "open", code: "N", order_items: [{ product_id: 1, quantity: 1 }, { id: 3, quantity: 42 }] })""")]
    [InlineData("under a deleted parent", """orders(save: { id: 1, _op: delete, order_items: [{ id: 1, _op: delete }, { id: 3, _op: delete }] })""")]
    [InlineData("moved to where it is", """orders(save: { id: 1, status: "paid", order_items: [{ id: 3, order_id: 2, quantity: 42 }] })""")]
    [InlineData("a link that is not to the key", """orders(save: { id: 1, status: "paid", allocations: [{ id: 1, amount: 50 }, { id: 3, amount: 70 }] })""")]
    [InlineData("a parent value the row does not have", """orders(save: { id: 1, code: "B", _op: delete, allocations: [{ id: 3, _op: delete }] })""")]
    [InlineData("a composite key", """bins(save: { site: "us", bin: 1, label: "x", slots: [{ site: "us", bin: 1, slot: 0, quantity: 90 }, { site: "eu", bin: 1, slot: 2, quantity: 91 }] })""")]
    [InlineData("a composite key, one column off", """bins(save: { site: "us", bin: 1, label: "x", slots: [{ site: "us", bin: 1, slot: 1, quantity: 90 }, { site: "us", bin: 0, slot: 1, _op: delete }] })""")]
    public Task Save_ARowOfAnotherParent_IsRefused(string which, string mutation) => IsRefusedAsync(which, mutation);

    // ---- save: a row that does not exist ----

    [Theory]
    [InlineData("an update", """orders(save: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 999, quantity: 42 }] })""")]
    [InlineData("a delete", """orders(save: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 999, _op: delete }] })""")]
    [InlineData("an update two levels down", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 4, body: "x" }, { id: 999, body: "y" }] }] })""")]
    [InlineData("a delete two levels down", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 999, _op: delete }] }] })""")]
    [InlineData("a row above a new one", """orders(save: { id: 1, status: "paid", order_items: [{ id: 999, quantity: 42, item_notes: [{ body: "new" }] }] })""")]
    [InlineData("under a new parent", """orders(save: { customer_id: 5, region: "east", status: "open", code: "N", order_items: [{ product_id: 1, quantity: 1 }, { id: 999, quantity: 42 }] })""")]
    [InlineData("a composite key", """bins(save: { site: "us", bin: 1, label: "x", slots: [{ site: "us", bin: 1, slot: 1, quantity: 90 }, { site: "us", bin: 1, slot: 9, quantity: 91 }] })""")]
    public Task Save_ARowThatDoesNotExist_IsRefused(string which, string mutation) => IsRefusedAsync(which, mutation);

    [Theory]
    [InlineData("""orders(save: { id: 999, status: "paid", order_items: [{ product_id: 1, quantity: 1 }] })""")]
    [InlineData("""orders(save: { id: 999, _op: delete, order_items: [{ product_id: 1, quantity: 1 }] })""")]
    public async Task Save_RowsUnderARecordThatDoesNotExist_AreRefused(string mutation)
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        Error(await Host.AnswerAsync(mutation)).Should().Be(("NOT_FOUND", RootRefusal));

        (await Host.StoredAsync()).Should().Be(before);
    }

    // ---- save: one answer for every row the caller cannot reach ----

    // Another order's, another tenant's, another owner's, a deleted one, and none at all.
    private static readonly int[] OutOfReach = { 3, 4, 5, 6, 999 };

    [Theory]
    [InlineData("{ id: $, quantity: 42, version: 1 }")]
    [InlineData("{ id: $, quantity: 42, version: 9 }")]
    [InlineData("{ id: $, quantity: 42 }")]
    [InlineData("""{ id: $, status: "closed", version: 1 }""")]
    [InlineData("""{ id: $, status: "nowhere", version: 1 }""")]
    [InlineData("{ id: $, _op: delete }")]
    [InlineData("""{ id: $, quantity: 42, version: 1, guarded_notes: [{ body: "new" }] }""")]
    public async Task Save_TheRefusalDoesNotSayWhyARowIsOutOfReach(string line)
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        var answers = new Dictionary<int, string>();
        foreach (var id in OutOfReach)
            answers[id] = await Host.AnswerAsync(
                $$"""orders(save: { id: 1, status: "paid", guarded_lines: [{ id: 1, quantity: 40, version: 1 }, {{line.Replace("$", id.ToString())}}] })""");

        Error(answers[999]).Should().Be(("NOT_FOUND", Refusal));
        answers.Values.Distinct().Should().ContainSingle("byte for byte, one answer");
        (await Host.StoredAsync()).Should().Be(before);
    }

    [Theory]
    [InlineData("{ id: $, quantity: 42, version: 1 }")]
    [InlineData("""{ id: $, quantity: 42, version: 1, guarded_notes: [{ body: "new" }] }""")]
    [InlineData("{ id: $, _op: delete }")]
    public async Task Save_ACallerWithoutTheRight_HearsThatForEveryRow(string line)
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        var answers = new List<string>();
        foreach (var id in OutOfReach.Append(1))
            answers.Add(await Host.AnswerAsync(
                $$"""orders(save: { id: 1, status: "paid", guarded_lines: [{{line.Replace("$", id.ToString())}}] })""", role: "reader"));

        Error(answers[0]).Code.Should().Be("ACCESS_DENIED");
        answers.Distinct().Should().ContainSingle();
        (await Host.StoredAsync()).Should().Be(before);
    }

    // ---- save: what is not refused ----

    [Fact]
    public async Task Save_RowsUnderTheirOwnParent_AreWritten()
    {
        SkipWithoutServer();

        await SucceedsAsync("""
            orders(save: { id: 1, status: "paid",
              order_items: [
                { id: 1, quantity: 41, item_notes: [{ id: 1, _op: delete }, { id: 2, body: "edited" }, { body: "new" }] },
                { id: 2, quantity: 42 }, { product_id: 15, quantity: 43 }],
              allocations: [{ id: 1, amount: 50 }, { id: 2, _op: delete }],
              guarded_lines: [{ id: 1, status: "closed", version: 1 }, { id: 2, _op: delete }] })
            """);
        await SucceedsAsync("""orders(save: { id: 0, status: "paid", order_items: [{ id: 0, quantity: 50 }] })""");
        await SucceedsAsync("""bins(save: { site: "us", bin: 0, label: "x", slots: [{ site: "us", bin: 0, slot: 1, quantity: 90 }, { slot: 2, quantity: 91 }] })""");

        (await Host.RowsAsync("SELECT order_id, product_id, quantity FROM order_items ORDER BY 1, 2"))
            .Should().Equal("0,14,50", "1,10,41", "1,11,42", "1,15,43", "2,12,3", "2,13,4");
        (await Host.RowsAsync("SELECT item_id, body FROM item_notes ORDER BY 1, 2"))
            .Should().Equal("1,edited", "1,new", "2,n4", "3,n3");
        (await Host.RowsAsync("SELECT id, amount FROM allocations ORDER BY 1")).Should().Equal("1,50", "3,7");
        (await Host.RowsAsync("SELECT id, status FROM guarded_lines WHERE deleted_at IS NULL ORDER BY 1"))
            .Should().Equal("1,closed", "3,open", "4,open", "5,open");
        (await Host.RowsAsync("SELECT site, bin, slot, quantity FROM slots WHERE bin = 0 ORDER BY 3")).Should().Equal("us,0,1,90", "us,0,2,91");
    }

    [Fact]
    public async Task Save_ALineMovedToAnotherOrder_IsMovedFromItsOwn()
    {
        SkipWithoutServer();

        await SucceedsAsync("""orders(save: { id: 1, status: "paid", order_items: [{ id: 1, order_id: 2, quantity: 41 }, { id: 2, quantity: 42 }] })""");

        (await Host.RowsAsync("SELECT id, order_id, quantity FROM order_items WHERE id IN (1, 2) ORDER BY 1")).Should().Equal("1,2,41", "2,1,42");
    }

    [Fact]
    public async Task Save_ARowTheDeleteOfAnotherTookAlong_IsNoRefusal()
    {
        SkipWithoutServer();

        await SucceedsAsync("""orders(save: { id: 1, status: "paid", order_items: [{ id: 1, _op: delete }], shipments: [{ id: 1, _op: delete }, { id: 2, _op: delete }] })""");

        (await Host.RowsAsync("SELECT id FROM shipments ORDER BY 1")).Should().Equal("3");
        await IsRefusedAsync("another order's", """orders(save: { id: 1, status: "paid", order_items: [{ id: 2, _op: delete }], shipments: [{ id: 3, _op: delete }] })""");
    }

    [Fact]
    public async Task Save_AStaleTokenOnTheOrdersOwnLine_IsStillAConflict()
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        Error(await Host.AnswerAsync("""orders(save: { id: 1, status: "paid", guarded_lines: [{ id: 1, quantity: 40, version: 1 }, { id: 2, quantity: 42, version: 9 }] })"""))
            .Code.Should().Be("CONFLICT");

        (await Host.StoredAsync()).Should().Be(before);
    }

    // ---- sync ----

    [Theory]
    [InlineData("another order's line", """orders(sync: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 2, quantity: 2 }, { id: 3, product_id: 12, quantity: 42 }] })""")]
    [InlineData("no such line", """orders(sync: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 40 }, { id: 2, quantity: 2 }, { id: 999, product_id: 12, quantity: 42 }] })""")]
    [InlineData("the line with key 0", """orders(sync: { id: 1, status: "paid", order_items: [{ id: 0, product_id: 14, quantity: 42 }, { id: 2, quantity: 2 }] })""")]
    [InlineData("another line's note", """orders(sync: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 1, body: "x" }, { id: 4, body: "y" }] }] })""")]
    [InlineData("no such note", """orders(sync: { id: 1, status: "paid", order_items: [{ id: 2, quantity: 40, item_notes: [{ id: 999, body: "x" }, { id: 4, body: "y" }] }] })""")]
    [InlineData("under a new order", """orders(sync: { customer_id: 5, region: "east", status: "open", code: "N", order_items: [{ product_id: 1, quantity: 1 }, { id: 3, product_id: 12, quantity: 42 }] })""")]
    public Task Sync_ARowNotUnderThisRoot_IsRefusedAsInASave(string which, string mutation) => IsRefusedAsync(which, mutation);

    [Fact]
    public async Task Sync_TheRefusalDoesNotSayWhyARowIsOutOfReach()
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        var answers = new Dictionary<int, string>();
        foreach (var id in OutOfReach)
            answers[id] = await Host.AnswerAsync(
                $$"""orders(sync: { id: 1, status: "paid", guarded_lines: [{ id: 1, quantity: 40, version: 1 }, { id: {{id}}, tenant_id: "a", owner_id: "ann", status: "open", quantity: 42, version: 1 }] })""");

        Error(answers[999]).Should().Be(("NOT_FOUND", Refusal));
        answers.Values.Distinct().Should().ContainSingle("byte for byte, one answer");
        (await Host.StoredAsync()).Should().Be(before);
    }

    [Fact]
    public async Task Sync_RowsUnderTheirOwnParent_AreWritten()
    {
        SkipWithoutServer();

        await SucceedsAsync("""orders(sync: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 41 }, { product_id: 15, quantity: 43 }] })""");
        await SucceedsAsync("""orders(sync: { id: 0, status: "paid", order_items: [{ id: 0, quantity: 50 }] })""");

        (await Host.RowsAsync("SELECT order_id, product_id, quantity FROM order_items ORDER BY 1, 2"))
            .Should().Equal("0,14,50", "1,10,41", "1,15,43", "2,12,3", "2,13,4");
    }

    [Fact]
    public async Task Sync_RowsLinkedByAnotherColumnThanTheKey_AreFoundUnderTheirParent()
    {
        SkipWithoutServer();

        await SucceedsAsync("""orders(sync: { id: 1, status: "paid", allocations: [{ id: 1, amount: 50 }, { amount: 60 }] })""");

        (await Host.RowsAsync("SELECT order_code, amount FROM allocations ORDER BY 1, 2")).Should().Equal("A,50", "A,60", "B,7");
    }

    // ---- helpers ----

    private async Task IsRefusedAsync(string which, string mutation)
    {
        SkipWithoutServer();
        var before = await Host.StoredAsync();

        Error(await Host.AnswerAsync(mutation)).Should().Be(("NOT_FOUND", Refusal), which);

        (await Host.StoredAsync()).Should().Be(before, "a refused save writes nothing");
    }

    private async Task SucceedsAsync(string mutation)
        => (await Host.AnswerAsync(mutation)).Should().NotContain("\"errors\"");

    private protected static (string? Code, string? Message) Error(string answer)
    {
        using var body = JsonDocument.Parse(answer);
        if (!body.RootElement.TryGetProperty("errors", out var errors))
            return (null, "no error: " + answer);
        var error = errors[0];
        return (error.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("code", out var code) ? code.GetString() : null,
            error.GetProperty("message").GetString());
    }
}

public sealed class SqliteNestedRowTests() : NestedRowTests(null);

public sealed class SqlServerNestedRowTests() : NestedRowTests(TestEngine.SqlServer);

public sealed class MySqlNestedRowTests() : NestedRowTests(TestEngine.MySql);

public sealed class PostgresNestedRowTests() : NestedRowTests(TestEngine.Postgres)
{
    [Fact]
    public async Task Save_ASuccessfulTreeReadsNoLineBeforeItWritesIt()
    {
        SkipWithoutServer();
        using var statements = new NpgsqlStatements(Host.DatabaseName);

        (await Host.AnswerAsync("""orders(save: { id: 1, status: "paid", order_items: [{ id: 1, quantity: 41 }, { id: 2, quantity: 42 }, { product_id: 15, quantity: 1 }] })"""))
            .Should().NotContain("\"errors\"");
        statements.Count("UPDATE", "order_items").Should().Be(2);
        statements.Count("SELECT", "order_items").Should().Be(0, "the update carries the order in its WHERE");

        await Host.AnswerAsync("""orders(save: { id: 1, status: "paid", order_items: [{ id: 3, quantity: 41 }] })""");
        statements.Count("SELECT", "order_items").Should().Be(1, "only a row that was not written is looked for");
    }
}
