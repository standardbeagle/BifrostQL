using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// The write tools resolve a client-supplied name to one <see cref="IDbTable"/> and must hand the
    /// mutation executor a name that resolves back to that same table. They passed the bare
    /// <see cref="IDbTable.DbName"/>; with <c>sales.orders</c> and <c>hr.orders</c> both present, the
    /// executor's client-name rule (<see cref="IDbModel.TryGetTableFromClientName"/>) finds a bare
    /// <c>orders</c> ambiguous, so neither table could be written even when the caller named it fully.
    /// The model is a real <see cref="DbModel"/>, so the resolution checked is the executor's own.
    /// </summary>
    public sealed class McpWriteToolsTableIdentityTests
    {
        private static DbTable Table(string schema, string name)
        {
            var columns = new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", OrdinalPosition = 1, IsPrimaryKey = true },
                new ColumnDto { ColumnName = "name", GraphQlName = "name", DataType = "nvarchar", OrdinalPosition = 2 },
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
        [InlineData("bifrost_insert", "sales.orders", "sales")]
        [InlineData("bifrost_update", "hr.orders", "hr")]
        [InlineData("bifrost_delete", "HR.ORDERS", "hr")]
        public async Task A_qualified_write_hands_the_executor_a_name_that_resolves_to_that_table(
            string tool, string requested, string schema)
        {
            var sales = Table("sales", "orders");
            var hr = Table("hr", "orders");
            IDbModel model = new DbModel { Tables = [sales, hr], Metadata = new Dictionary<string, object?>() };
            var expected = schema == "sales" ? sales : hr;

            var reads = new ModelOnlyExecutor(model);
            var writes = new CapturingMutationExecutor();

            var args = new Dictionary<string, JsonElement>
            {
                ["table"] = JsonSerializer.SerializeToElement(requested),
                ["id"] = JsonSerializer.SerializeToElement(1),
                ["values"] = JsonSerializer.SerializeToElement(new { id = 1, name = "n" }),
                ["set"] = JsonSerializer.SerializeToElement(new { name = "n" }),
            };

            await WriteTools.ExecuteAsync(
                reads, writes, endpoint: null,
                _ => ValueTask.FromResult<IDictionary<string, object?>>(new Dictionary<string, object?>()),
                new CallToolRequestParams { Name = tool, Arguments = args },
                CancellationToken.None);

            var captured = writes.Intent;
            captured.Should().NotBeNull();
            model.TryGetTableFromClientName(captured!.Table, out var resolved).Should().BeTrue(
                "the executor must be able to resolve the name the tool hands it");
            resolved.Should().BeSameAs(expected);
        }

        private sealed class ModelOnlyExecutor(IDbModel model) : IQueryIntentExecutor
        {
            public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(model);
            public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
                => throw new NotSupportedException("a write tool reads no rows");
        }

        private sealed class CapturingMutationExecutor : IMutationIntentExecutor
        {
            public MutationIntent? Intent { get; private set; }
            public Task<MutationIntentResult> ExecuteAsync(MutationIntent intent, CancellationToken cancellationToken = default)
            {
                Intent = intent;
                return Task.FromResult(new MutationIntentResult { Value = 1, AffectedRows = 1 });
            }
            public Task<MutationBatchIntentResult> ExecuteBatchAsync(MutationBatchIntent intent, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();
        }
    }
}
