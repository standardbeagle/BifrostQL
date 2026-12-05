using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// A <c>bifrost_query</c> cursor names the table the next page reads. It carried the bare
    /// <see cref="IDbTable.DbName"/>, so with <c>sales.orders</c> and <c>hr.orders</c> both present a
    /// query the caller named fully (<c>hr.orders</c>) handed back a cursor naming <c>orders</c>, which
    /// is ambiguous: following it failed as an invalid cursor and the second page was unreachable.
    /// The model is a real <see cref="DbModel"/>, so the name resolution checked is the tool's own.
    /// </summary>
    public sealed class McpQueryCursorTableIdentityTests
    {
        private static DbTable Table(string schema, string name)
        {
            var columns = new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", OrdinalPosition = 1, IsPrimaryKey = true },
                new ColumnDto { ColumnName = "name", GraphQlName = "name", DataType = "nvarchar(50)", OrdinalPosition = 2 },
            };
            return new DbTable
            {
                DbName = name,
                GraphQlName = $"{schema}_{name}",
                NormalizedName = name,
                TableSchema = schema,
                TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(c => c.DbName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
                Metadata = new Dictionary<string, object?>(),
            };
        }

        [Theory]
        [InlineData("hr.orders", "hr")]
        [InlineData("SALES.orders", "sales")]
        public async Task A_cursor_from_a_qualified_query_continues_on_that_same_table(string requested, string schema)
        {
            var sales = Table("sales", "orders");
            var hr = Table("hr", "orders");
            IDbModel model = new DbModel { Tables = [sales, hr], Metadata = new Dictionary<string, object?>() };
            var expected = schema == "sales" ? sales : hr;
            var reads = new PagingExecutor(model);

            var first = await QueryAsync(reads, new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement(requested),
                ["page"] = JsonSerializer.SerializeToElement(new { limit = 1 }),
            });
            var cursor = first["nextCursor"]!.GetValue<string>();

            var second = await QueryAsync(reads, new Dictionary<string, JsonElement>
            {
                ["page"] = JsonSerializer.SerializeToElement(new { cursor }),
            });

            second["offset"]!.GetValue<int>().Should().Be(1);
            reads.Tables.Should().HaveCount(2).And.OnlyContain(t => ReferenceEquals(t, expected),
                "both pages read the table the caller named");

            // Naming the table again alongside the cursor, in any accepted form, is consistent.
            var third = await QueryAsync(reads, new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement($"{schema}.orders"),
                ["page"] = JsonSerializer.SerializeToElement(new { cursor }),
            });
            third["offset"]!.GetValue<int>().Should().Be(1);
            reads.Tables.Last().Should().BeSameAs(expected);
        }

        [Fact]
        public async Task A_cursor_names_another_table_than_the_one_requested_is_refused()
        {
            var sales = Table("sales", "orders");
            var hr = Table("hr", "orders");
            IDbModel model = new DbModel { Tables = [sales, hr], Metadata = new Dictionary<string, object?>() };
            var reads = new PagingExecutor(model);

            var first = await QueryAsync(reads, new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement("hr.orders"),
                ["page"] = JsonSerializer.SerializeToElement(new { limit = 1 }),
            });
            var cursor = first["nextCursor"]!.GetValue<string>();

            var act = () => QueryAsync(reads, new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement("sales.orders"),
                ["page"] = JsonSerializer.SerializeToElement(new { cursor }),
            });
            (await act.Should().ThrowAsync<ToolPromptException>()).WithMessage("*continues a query on table*");
        }

        private static async Task<System.Text.Json.Nodes.JsonObject> QueryAsync(
            IQueryIntentExecutor reads, Dictionary<string, JsonElement> args) =>
            await DataTools.ExecuteQueryAsync(
                reads, endpoint: null,
                _ => ValueTask.FromResult<IDictionary<string, object?>>(new Dictionary<string, object?>()),
                new CallToolRequestParams { Name = "bifrost_query", Arguments = args },
                CancellationToken.None);

        /// <summary>Answers one row per page out of three, and records which table each page read.</summary>
        private sealed class PagingExecutor(IDbModel model) : IQueryIntentExecutor
        {
            public List<IDbTable> Tables { get; } = new();
            public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(model);
            public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            {
                Tables.Add(intent.Query.DbTable);
                var offset = intent.Query.Offset ?? 0;
                return Task.FromResult(new QueryIntentResult
                {
                    Rows = new[] { (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["id"] = offset + 1, ["name"] = "n" } },
                    TotalCount = 3,
                    Sql = "",
                });
            }
        }
    }
}
