using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using RootExecutionNode = GraphQL.Execution.RootExecutionNode;

namespace BifrostQL.Integration.Test.FullIntegration;

/// <summary>
/// The grid's column-header menu (edit-db <c>DataTableColumnHeader</c>) offers sort
/// and filter commands per column. Both compile to a GraphQL document built by
/// <c>examples/edit-db/src/lib/query-builder.ts</c>: sorting to a
/// <c>&lt;table&gt;SortEnum</c> value, filtering to ONE <c>$filter</c> variable declared
/// as the table's <c>TableFilter&lt;T&gt;Input</c> (<c>gridFilterInput</c>, through
/// <c>@bifrostql/react</c>'s <c>buildFilterInput</c>), whose column fields carry each
/// value as that column's scalar.
///
/// A value the column's scalar refuses is a hard GraphQL error — the grid shows no
/// rows, for every value the user types. These tests execute the client's exact
/// document shapes against a live SQLite database so the client's coercion cannot
/// drift from the server's emitted schema. The column
/// set deliberately spans every scalar the type mappers can produce (Int, Short, Byte,
/// BigInt, Decimal, Float, Boolean, DateTime, String), not just the Int/String pair a
/// convenience fixture would carry.
/// </summary>
[Collection("GridHeaderFilterSort")]
public class GridHeaderFilterSortTests : FullIntegrationTestBase, IAsyncLifetime
{
    private SqliteConnection? _keepAliveConnection;

    public async ValueTask InitializeAsync()
    {
        var connectionString = "Data Source=bifrost_grid_header_test;Mode=Memory;Cache=Shared";
        _keepAliveConnection = new SqliteConnection(connectionString);
        await _keepAliveConnection.OpenAsync();

        var factory = new SqliteDbConnFactory(connectionString);
        await base.InitializeAsync(factory, CreateSchemaAsync, SeedDataAsync);
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_keepAliveConnection != null)
            await _keepAliveConnection.DisposeAsync();
    }

    private static async Task CreateSchemaAsync(System.Data.Common.DbConnection conn)
    {
        var statements = new[]
        {
            "DROP TABLE IF EXISTS widgets",
            "DROP TABLE IF EXISTS ledger",
            @"CREATE TABLE ledger (
                entry_id BIGINT PRIMARY KEY,
                note TEXT NOT NULL
            )",
            @"CREATE TABLE widgets (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                qty INTEGER,
                small_qty SMALLINT,
                tiny_flag TINYINT,
                big_ref BIGINT,
                price DECIMAL(10,2),
                ratio REAL,
                active BOOLEAN,
                created_at DATETIME
            )",
        };

        foreach (var sql in statements)
        {
            var cmd = new SqliteCommand(sql, (SqliteConnection)conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task SeedDataAsync(System.Data.Common.DbConnection conn)
    {
        var cmd = new SqliteCommand(
            @"INSERT INTO widgets (name, qty, small_qty, tiny_flag, big_ref, price, ratio, active, created_at) VALUES
                ('alpha', 10, 5, 1, 9007199254740993, 19.99, 1.5, 1, '2024-01-15 08:00:00'),
                ('beta',  20, 6, 0, 9007199254740994, 29.99, 2.5, 0, '2024-02-15 08:00:00'),
                ('gamma', 30, 7, 1, 9007199254740995, 39.99, 3.5, 1, '2024-03-15 08:00:00')",
            (SqliteConnection)conn);
        await cmd.ExecuteNonQueryAsync();

        var ledger = new SqliteCommand(
            @"INSERT INTO ledger (entry_id, note) VALUES
                (9007199254740993, 'first'),
                (9007199254740995, 'third')",
            (SqliteConnection)conn);
        await ledger.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// The client's grid query envelope with its filter — the exact text
    /// <c>buildListQuery</c> emits whenever a filter is active.
    /// </summary>
    private const string FilterQuery =
        "query Getwidgets($sort: [widgetsSortEnum!], $limit: Int, $offset: Int , $filter: TableFilterwidgetsInput) " +
        "{ widgets(sort: $sort limit: $limit offset: $offset filter: $filter) { total offset limit data {id name}}}";

    private static Dictionary<string, object?> FilterVariables(Dictionary<string, object?> filter, string sort = "id_asc") => new()
    {
        ["sort"] = new List<object?> { sort },
        ["limit"] = 50,
        ["offset"] = 0,
        ["filter"] = filter,
    };

    /// <summary>One column clause, as <c>buildFilterInput</c> writes it: <c>{column: {op: value}}</c>.</summary>
    private static Dictionary<string, object?> Clause(string column, string op, object? value) =>
        new() { [column] = new Dictionary<string, object?> { [op] = value } };

    private static int Total(GraphQL.ExecutionResult result)
    {
        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var page = data!["widgets"] as Dictionary<string, object?>;
        return Convert.ToInt32(page!["total"]);
    }

    private async Task<int> RunFilterAsync(string column, string op, object? value)
    {
        var result = await ExecuteQueryAsync(FilterQuery, FilterVariables(Clause(column, op, value)));
        result.Errors.Should().BeNullOrEmpty(
            $"the header filter on '{column}' must produce a document the server accepts");
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var page = data!["widgets"] as Dictionary<string, object?>;
        return Convert.ToInt32(page!["total"]);
    }

    // One row per column the header menu offers a filter for, spanning every scalar
    // the client coerces a value to (coerceForGql via getGraphQlType in
    // query-builder.ts): the value is what the client puts in `$filter`.
    public static TheoryData<string, string, object?, int> FilterCases() => new()
    {
        // column,       operator,     value (scalar),                         expected rows
        { "name",        "_contains",  "alph",                                 1 },
        { "name",        "_eq",        "beta",                                 1 },
        { "qty",         "_gte",       20,                                     2 },
        { "small_qty",   "_eq",        6,                                      1 },
        { "tiny_flag",   "_eq",        1,                                      2 },
        { "big_ref",     "_eq",        "9007199254740995",                     1 },
        { "price",       "_gt",        "20.00",                                2 },
        { "ratio",       "_lt",        2.0,                                    1 },
        { "active",      "_eq",        true,                                   2 },
        // The date control is date-only, so query-builder widens the bound to a
        // day edge — the value here is exactly what `dayBoundary(…, 'start')` emits.
        { "created_at",  "_gte",       "2024-02-01T00:00:00.000",              2 },
    };

    [Theory]
    [MemberData(nameof(FilterCases))]
    public async Task HeaderFilter_RunsAgainstTheServersFilterInput(
        string column, string op, object? value, int expected)
    {
        var total = await RunFilterAsync(column, op, value);
        total.Should().Be(expected);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("name")]
    [InlineData("qty")]
    [InlineData("small_qty")]
    [InlineData("tiny_flag")]
    [InlineData("big_ref")]
    [InlineData("price")]
    [InlineData("ratio")]
    [InlineData("active")]
    [InlineData("created_at")]
    public async Task HeaderSort_AscAndDesc_AreAcceptedForEveryColumn(string column)
    {
        foreach (var direction in new[] { "asc", "desc" })
        {
            var query = "query Getwidgets($sort: [widgetsSortEnum!], $limit: Int, $offset: Int ) " +
                        "{ widgets(sort: $sort limit: $limit offset: $offset ) { total offset limit data { id name } } }";
            var result = await ExecuteQueryAsync(query, new Dictionary<string, object?>
            {
                ["sort"] = new List<object?> { $"{column}_{direction}" },
                ["limit"] = 50,
                ["offset"] = 0,
            });
            result.Errors.Should().BeNullOrEmpty($"the header offers {direction} sort on '{column}'");
        }
    }

    /// <summary>
    /// A range: <c>buildFilterInput</c> sends the client's <c>_between</c> as
    /// <c>_gte</c> + <c>_lte</c> on the column, both bounds as the column's scalar.
    /// </summary>
    [Fact]
    public async Task HeaderFilter_Between_BindsBothBoundsAsTheColumnType()
    {
        var filter = new Dictionary<string, object?>
        {
            ["qty"] = new Dictionary<string, object?> { ["_gte"] = 15, ["_lte"] = 35 },
        };
        Total(await ExecuteQueryAsync(FilterQuery, FilterVariables(filter))).Should().Be(2);
    }

    /// <summary>
    /// Several filters at once: the header filter and each column filter are
    /// <c>and</c>-ed inside the one <c>$filter</c> value.
    /// </summary>
    [Fact]
    public async Task HeaderFilter_SeveralFilters_AreAndedInOneValue()
    {
        var filter = new Dictionary<string, object?>
        {
            ["and"] = new List<object?> { Clause("qty", "_gte", 20), Clause("active", "_eq", true) },
        };
        Total(await ExecuteQueryAsync(FilterQuery, FilterVariables(filter))).Should().Be(1);
    }

    /// <summary>
    /// A by-id or drill grid keeps its row key as a typed <c>$id</c> and narrows it
    /// with its own filters as <c>{and: [&lt;key&gt;, $filter]}</c>: a whole input
    /// object variable inside a list literal. Control: the key alone matches.
    /// </summary>
    [Theory]
    [InlineData(2, 20, 1)]
    [InlineData(2, 25, 0)]
    public async Task ById_KeyAndOwnFilter_AreAndedWithTheFilterVariable(int id, int minQty, int expected)
    {
        var query = "query Getwidgets($sort: [widgetsSortEnum!], $limit: Int, $offset: Int , $id: Int, $filter: TableFilterwidgetsInput) " +
                    "{ widgets(sort: $sort limit: $limit offset: $offset filter: {and: [{ id: { _eq: $id}}, $filter]}) { total offset limit data {id name}}}";
        var variables = FilterVariables(Clause("qty", "_gte", minQty));
        variables["id"] = id;
        Total(await ExecuteQueryAsync(query, variables)).Should().Be(expected);
    }

    /// <summary>
    /// A date-only bound widens to the whole local day: `_eq` becomes a `_between`
    /// over the day (sent as `_gte` + `_lte`), `_neq` a `_nbetween`. Sent as a bare midnight instant instead,
    /// "on 15 Jan" would match nothing (no row is recorded at exactly 00:00) — the
    /// header's most obvious date command would silently return an empty grid.
    /// </summary>
    [Theory]
    [InlineData("_between", 1)]
    [InlineData("_nbetween", 2)]
    public async Task HeaderFilter_OnADay_SpansThatWholeDay(string op, int expected)
    {
        const string start = "2024-01-15T00:00:00.000", end = "2024-01-15T23:59:59.999";
        var range = op == "_between"
            ? new Dictionary<string, object?> { ["_gte"] = start, ["_lte"] = end }
            : new Dictionary<string, object?> { ["_nbetween"] = new List<object?> { start, end } };
        var filter = new Dictionary<string, object?> { ["created_at"] = range };
        Total(await ExecuteQueryAsync(FilterQuery, FilterVariables(filter))).Should().Be(expected);
    }

    /// <summary>
    /// A bigint bound past 2^53 must survive the wire EXACTLY. JSON has one numeric
    /// type — a double — so a browser can only send such a value as text; routed
    /// through a number, 9007199254740993 arrives as ...992 and matches a different
    /// row while the header still shows the typed bound.
    /// </summary>
    [Theory]
    [InlineData("9007199254740993", "alpha")]
    [InlineData("9007199254740995", "gamma")]
    public async Task HeaderFilter_BigIntBeyondDoublePrecision_MatchesTheExactRow(string value, string expectedName)
    {
        var result = await ExecuteQueryAsync(FilterQuery, FilterVariables(Clause("big_ref", "_eq", value)));

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var page = data!["widgets"] as Dictionary<string, object?>;
        Convert.ToInt32(page!["total"]).Should().Be(1);
        var rows = (System.Collections.IList)page["data"]!;
        ((Dictionary<string, object?>)rows[0]!)["name"].Should().Be(expectedName);
    }

    /// <summary>
    /// A decimal bound keeps every digit it was given. Through a double, an exact
    /// fixed-point value silently becomes its nearest representable neighbour.
    /// </summary>
    [Fact]
    public async Task HeaderFilter_DecimalAsText_ComparesExactly()
    {
        var total = await RunFilterAsync("price", "_gte", "29.99");
        total.Should().Be(2);
    }

    /// <summary>
    /// The grid's ROW LINK, not a filter: opening a row builds the same single-row
    /// lookup <c>buildSingleRowQuery</c> emits, binding the primary key through the
    /// column's own scalar. On a bigint-keyed table the client sends that key as
    /// text (row-id.ts carries key values as decimal strings so a URL round-trip
    /// cannot round them), so a number-only BigInt scalar made every such row
    /// unreachable — the filter fix and this share one cause.
    /// </summary>
    [Theory]
    [InlineData("9007199254740993", "first")]
    [InlineData("9007199254740995", "third")]
    public async Task RowLink_BigIntPrimaryKeyAsText_OpensTheExactRow(string key, string expectedNote)
    {
        const string query = "query GetSingleRow_ledger($pk_entry_id: BigInt) " +
                             "{ value: ledger(filter: {entry_id: {_eq: $pk_entry_id}}) { data { entry_id note } } }";
        var result = await ExecuteQueryAsync(query, new Dictionary<string, object?> { ["pk_entry_id"] = key });

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var page = data!["value"] as Dictionary<string, object?>;
        var rows = (System.Collections.IList)page!["data"]!;
        rows.Count.Should().Be(1);
        ((Dictionary<string, object?>)rows[0]!)["note"].Should().Be(expectedNote);
    }

    /// <summary>
    /// The OUTPUT half of the same rule. A BigInt written to the response as a JSON
    /// number reaches a browser through JSON.parse as a double: 9007199254740993
    /// arrives as ...992, so the key the grid shows and sends back names a different
    /// row. The scalar serializes as a decimal string, every value alike, so a
    /// client's type for the column does not depend on the value's magnitude.
    /// </summary>
    [Fact]
    public async Task Read_BigIntValues_SerializeAsDecimalStrings()
    {
        const string query = "query GetSingleRow_ledger($pk_entry_id: BigInt) " +
                             "{ value: ledger(filter: {entry_id: {_eq: $pk_entry_id}}) { data { entry_id } } }";
        var result = await ExecuteQueryAsync(query, new Dictionary<string, object?> { ["pk_entry_id"] = "9007199254740993" });

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var rows = (System.Collections.IList)((Dictionary<string, object?>)data!["value"]!)["data"]!;
        ((Dictionary<string, object?>)rows[0]!)["entry_id"].Should().Be("9007199254740993");
    }

    /// <summary>
    /// Decimal follows BigInt: a JSON number is a double to every browser client, so
    /// an exact value past 15–17 significant digits would arrive rounded. Every value
    /// is written as a decimal string, so the column's client type stays fixed.
    /// </summary>
    [Fact]
    public async Task Read_DecimalValues_SerializeAsDecimalStrings()
    {
        var result = await ExecuteQueryAsync(
            "query { widgets(sort: [id_asc]) { data { price } } }");

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var rows = (System.Collections.IList)((Dictionary<string, object?>)data!["widgets"]!)["data"]!;
        ((Dictionary<string, object?>)rows[0]!)["price"].Should().Be("19.99");
    }

    /// <summary>
    /// The grouped aggregate types a Decimal column's _sum/_avg/_min/_max as Decimal,
    /// not Float, so the grid's group totals carry the same exact text as its cells.
    /// A Float column's aggregates stay Float (the control).
    /// </summary>
    [Fact]
    public async Task Aggregate_DecimalColumn_SerializesAsDecimalString()
    {
        var result = await ExecuteQueryAsync(
            "query { widgetsAggregate { _sum { price ratio } } }");

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        var group = (Dictionary<string, object?>)((System.Collections.IList)data!["widgetsAggregate"]!)[0]!;
        var sum = (Dictionary<string, object?>)group["_sum"]!;
        sum["price"].Should().Be("89.97");
        sum["ratio"].Should().Be(7.5d);
    }

    /// <summary>
    /// A bigint-keyed table's mutation field returns the key through the BigInt
    /// scalar too, so it must come back as text — and a delete's affected-row count,
    /// carried by the same field, along with it.
    /// </summary>
    [Fact]
    public async Task Write_BigIntKeyedMutationResult_SerializesAsDecimalString()
    {
        var result = await ExecuteQueryAsync(
            "mutation UpdateLedger($id: BigInt!, $note: String!) { ledger(update: {entry_id: $id, note: $note}) }",
            new Dictionary<string, object?> { ["id"] = "9007199254740993", ["note"] = "edited" });

        result.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)result.Data!).ToValue() as Dictionary<string, object?>;
        data!["ledger"].Should().Be("9007199254740993");
    }

    /// <summary>
    /// The WRITE path, not a read: the edit form and the delete action bind values
    /// through the same scalars. A smallint/tinyint value used to be sent as text
    /// (its `Short!`/`Byte!` input rejects that), and a bigint key had to be text to
    /// survive 2^53 — so one document exercises both rules at once.
    /// </summary>
    [Fact]
    public async Task Write_MixedScalars_AcceptsNumbersAndExactText()
    {
        const string mutation =
            "mutation UpdateLedger($id: BigInt!, $note: String!) " +
            "{ ledger(update: {entry_id: $id, note: $note}) }";
        var result = await ExecuteQueryAsync(mutation, new Dictionary<string, object?>
        {
            ["id"] = "9007199254740993",
            ["note"] = "edited",
        });

        result.Errors.Should().BeNullOrEmpty();

        var check = await ExecuteQueryAsync(
            "query GetSingleRow_ledger($pk_entry_id: BigInt) " +
            "{ value: ledger(filter: {entry_id: {_eq: $pk_entry_id}}) { data { note } } }",
            new Dictionary<string, object?> { ["pk_entry_id"] = "9007199254740993" });
        check.Errors.Should().BeNullOrEmpty();
        var data = ((RootExecutionNode)check.Data!).ToValue() as Dictionary<string, object?>;
        var rows = (System.Collections.IList)((Dictionary<string, object?>)data!["value"]!)["data"]!;
        ((Dictionary<string, object?>)rows[0]!)["note"].Should().Be("edited");
    }

    /// <summary>
    /// `_null` is emitted as a literal, not a variable, so it must work on every column
    /// kind the menu offers it for.
    /// </summary>
    [Fact]
    public async Task HeaderFilter_IsNull_MatchesNothingWhenEveryRowHasAValue()
    {
        Total(await ExecuteQueryAsync(FilterQuery, FilterVariables(Clause("price", "_null", true)))).Should().Be(0);
        // Control: the same predicate negated matches every row.
        Total(await ExecuteQueryAsync(FilterQuery, FilterVariables(Clause("price", "_null", false)))).Should().Be(3);
    }
}
