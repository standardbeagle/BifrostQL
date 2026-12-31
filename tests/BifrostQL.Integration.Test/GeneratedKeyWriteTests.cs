using System.Text.Json;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A write that brings its own value for an id the database gives out is told to leave the id out, on the
/// engines that refuse the value. The others store the row under it.
/// </summary>
public sealed class GeneratedKeyWriteTests
{
    private const string Message = "The database gives a new row its id, so a write cannot choose one. Leave the id out to insert a new row.";
    private const string Fields = """customer_id: 5, region: "east", status: "open", code: "N" """;

    private const string Upsert = "orders(upsert: { id: 500, " + Fields + "})";

    public static TheoryData<TestEngine, string> Refused()
    {
        var data = new TheoryData<TestEngine, string>();
        foreach (var engine in new[] { TestEngine.SqlServer, TestEngine.Postgres })
        {
            data.Add(engine, Upsert);
            data.Add(engine, "orders_batch(actions: [{ update: { id: 1, customer_id: 9 } }, { upsert: { id: 500, " + Fields + "} }])");
            data.Add(engine, "orders(save: { _op: insert, id: 500, " + Fields + "})");
            data.Add(engine, "orders(sync: { id: 500, " + Fields + "})");
        }
        return data;
    }

    [Theory, MemberData(nameof(Refused))]
    public async Task AnIdTheDatabaseGivesOut_IsRefusedWithWhatToDo(TestEngine engine, string mutation)
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(engine), TestDatabases.NotConfiguredReason(engine));
        await using var host = await OrdersHost.StartAsync(engine, "generated_key");
        var before = await host.StoredAsync();

        using var answer = JsonDocument.Parse(await host.AnswerAsync(mutation));
        var error = answer.RootElement.GetProperty("errors")[0];
        error.GetProperty("message").GetString().Should().Be(Message);
        error.GetProperty("extensions").GetProperty("code").GetString().Should().Be("COLUMN_READ_ONLY");
        (await host.StoredAsync()).Should().Be(before);

        (await host.AnswerAsync("orders(upsert: { " + Fields + "})")).Should().NotContain("\"errors\"", "without the id the row is inserted");
        (await host.AnswerAsync("""orders(upsert: { id: 1, customer_id: 5, region: "east", status: "paid", code: "A" })""")).Should().NotContain("\"errors\"");
        (await host.RowsAsync("SELECT status FROM orders WHERE id = 1")).Should().Equal("paid");
    }

    [Fact]
    public async Task AnEngineThatStoresTheId_InsertsTheRowUnderIt()
    {
        await using var host = await OrdersHost.StartAsync(null, "generated_key");

        (await host.AnswerAsync(Upsert)).Should().NotContain("\"errors\"");

        (await host.RowsAsync("SELECT customer_id FROM orders WHERE id = 500")).Should().Equal("5");
    }
}
