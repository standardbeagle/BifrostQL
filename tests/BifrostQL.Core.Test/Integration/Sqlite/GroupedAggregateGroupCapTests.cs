using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// Finding H7, end to end: <c>groupBy: [id]</c> is one group per row, so an
/// unbounded grouped aggregate was a wire-reachable whole-table read that the
/// model's <c>max-query-rows</c> ceiling did not see. The grouped surface now
/// pages like every other read — bounded by the ceiling, with <c>limit</c>/
/// <c>offset</c> arguments that can only NARROW the server's window.
/// </summary>
public sealed class GroupedAggregateGroupCapTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_grouped_aggregate_cap_test;Mode=Memory;Cache=Shared";
    private const int Ceiling = 5;
    private const int RowCount = 40;

    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    private static readonly string[] Rules =
    {
        $":root {{ {MetadataKeys.Model.MaxQueryRows}: {Ceiling} }}",
    };

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        await Exec("DROP TABLE IF EXISTS events");
        await Exec(
            """
            CREATE TABLE events (
                id INTEGER PRIMARY KEY,
                amount REAL NOT NULL
            )
            """);
        for (var i = 1; i <= RowCount; i++)
            await Exec($"INSERT INTO events(id, amount) VALUES ({i}, {i})");

        var loader = new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Rules));
        _model = await loader.LoadAsync();
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<JsonDocument> RunAsync(string query)
    {
        var schema = DbSchema.FromModel(_model);
        var transformerService = new QueryTransformerService(new FilterTransformersWrap
        {
            Transformers = Array.Empty<IFilterTransformer>(),
        });
        var execution = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = query;
            options.UserContext = new Dictionary<string, object?>();
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, transformerService),
            });
        });

        execution.Errors.Should().BeNullOrEmpty();
        return JsonDocument.Parse(new GraphQLSerializer().Serialize(execution));
    }

    private static List<int> Ids(JsonDocument doc)
        => doc.RootElement.GetProperty("data").GetProperty("eventsAggregate")
            .EnumerateArray().Select(g => g.GetProperty("id").GetInt32()).ToList();

    [Fact]
    public async Task GroupByPrimaryKey_ReturnsCeilingGroups_NotEveryRow()
    {
        using var doc = await RunAsync("{ eventsAggregate(groupBy: [id]) { id _count } }");

        Ids(doc).Should().HaveCount(Ceiling,
            "groupBy:[id] is one group per row; unbounded it reads the whole table past max-query-rows");
    }

    [Fact]
    public async Task ClientLimit_MayNarrow_ButNeverRaisesTheCeiling()
    {
        using var narrowed = await RunAsync("{ eventsAggregate(groupBy: [id], limit: 2) { id _count } }");
        Ids(narrowed).Should().HaveCount(2);

        // Both the explicit over-ceiling limit and the no-limit sentinel clamp
        // back to the server ceiling — fail closed, never a wider read.
        using var raised = await RunAsync($"{{ eventsAggregate(groupBy: [id], limit: {RowCount}) {{ id _count }} }}");
        Ids(raised).Should().HaveCount(Ceiling);

        using var sentinel = await RunAsync("{ eventsAggregate(groupBy: [id], limit: -1) { id _count } }");
        Ids(sentinel).Should().HaveCount(Ceiling);
    }

    // Ordering by a measure is a top-N, not a way around the ceiling: the window still
    // holds at most max-query-rows groups, and they are the highest totals.
    [Fact]
    public async Task OrderByMeasure_TakesTheTopGroups_WithinTheCeiling()
    {
        using var unbounded = await RunAsync("{ eventsAggregate(groupBy: [id], orderBy: [{ measure: sum, column: amount, direction: desc }]) { id } }");
        Ids(unbounded).Should().Equal(40, 39, 38, 37, 36);

        using var raised = await RunAsync($"{{ eventsAggregate(groupBy: [id], orderBy: [{{ measure: sum, column: amount, direction: desc }}], limit: {RowCount}) {{ id }} }}");
        Ids(raised).Should().HaveCount(Ceiling);

        using var top3 = await RunAsync("{ eventsAggregate(groupBy: [id], orderBy: [{ measure: sum, column: amount, direction: desc }], limit: 3) { id } }");
        Ids(top3).Should().Equal(40, 39, 38);
    }

    [Fact]
    public async Task OffsetPagesDeterministicallyByGroupKey()
    {
        using var first = await RunAsync("{ eventsAggregate(groupBy: [id], limit: 3) { id _count } }");
        using var second = await RunAsync("{ eventsAggregate(groupBy: [id], limit: 3, offset: 3) { id _count } }");

        // Group-key ordering makes the two windows disjoint and contiguous; an
        // unordered LIMIT could return any qualifying groups on either page.
        Ids(first).Should().Equal(1, 2, 3);
        Ids(second).Should().Equal(4, 5, 6);
    }

    /// <summary>
    /// The contract edit-db's grouped grid reads truncation from
    /// (<c>examples/edit-db/src/lib/grid-grouping.ts</c>, <c>groupingPage</c>): the root
    /// <c>_maxQueryRows</c> field reports the ceiling, the client asks for
    /// <c>min(cap, ceiling - 1) + 1</c> groups, and the extra group is the cut sentinel.
    /// Before the field, the client could not read the ceiling and sent a second aliased
    /// GROUP BY shifted by <c>offset: 1</c> to infer it.
    /// </summary>
    [Fact]
    public async Task MaxQueryRows_ReportsTheCeiling_SoAOnePastPageRequestTellsACutFromACompleteAnswer()
    {
        using var ceiling = await RunAsync("{ _maxQueryRows }");
        var reported = ceiling.RootElement.GetProperty("data").GetProperty("_maxQueryRows").GetInt32();
        reported.Should().Be(Ceiling);

        var page = reported - 1;
        using var cut = await RunAsync($"{{ eventsAggregate(groupBy: [id], limit: {page + 1}) {{ id _count }} }}");
        Ids(cut).Should().HaveCount(page + 1, "the sentinel group fits under the ceiling and says more groups exist");

        using var complete = await RunAsync($"{{ eventsAggregate(filter: {{id: {{_lte: {page}}}}}, groupBy: [id], limit: {page + 1}) {{ id _count }} }}");
        Ids(complete).Should().HaveCount(page, "exactly a page of groups returns no sentinel");
    }

    [Fact]
    public async Task MaxQueryRows_ReportsTheDefaultCeiling_WhenTheModelSetsNone()
    {
        var unconfigured = await new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
        var original = _model;
        _model = unconfigured;
        try
        {
            using var doc = await RunAsync("{ _maxQueryRows }");
            doc.RootElement.GetProperty("data").GetProperty("_maxQueryRows").GetInt32()
                .Should().Be(BifrostQL.Core.QueryModel.GqlObjectQuery.MaxQueryRows(unconfigured))
                .And.Be(10_000);
        }
        finally
        {
            _model = original;
        }
    }
}
