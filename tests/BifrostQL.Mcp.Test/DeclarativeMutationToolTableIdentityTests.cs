using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Mcp.Test;

/// <summary>
/// A declared write tool names its table schema-qualified. When the same table name
/// exists in two schemas, the tool must write the one it declared, and parse its id
/// with that table's key arity, never the first same-named table in the model.
/// </summary>
public sealed class DeclarativeMutationToolTableIdentityTests
{
    [Fact]
    public async Task Update_TargetsTheDeclaredSchema_AndUsesItsKeyArity()
    {
        // sales.orders (single key) is listed first; archive.orders has a composite key.
        var model = new DbModel
        {
            Tables = [Table("sales", "id"), Table("archive", "region", "id")],
            Metadata = new Dictionary<string, object?>(),
        };
        var mutations = new CapturingMutationExecutor();
        var definition = new DeclarativeToolDefinition
        {
            Name = "close_archived_order",
            Params = new Dictionary<string, DeclarativeToolParameter>
            {
                ["orderKey"] = new() { Type = "id", Table = "archive.orders" },
                ["status"] = new() { Type = "string" },
            },
            Mutation = new DeclarativeToolMutation
            {
                Table = "archive.orders", Action = "update", ById = "orderKey",
                Values = new Dictionary<string, JsonElement> { ["status"] = JsonSerializer.SerializeToElement("$status") },
            },
        };
        var arguments = new Dictionary<string, JsonElement>
        {
            ["orderKey"] = JsonSerializer.SerializeToElement("eu|7"),
            ["status"] = JsonSerializer.SerializeToElement("closed"),
            [DeclarativeMutationTool.ConfirmArgument] = JsonSerializer.SerializeToElement(true),
        };

        await DeclarativeMutationTool.ExecuteAsync(
            mutations, new ModelOnlyExecutor(model), definition, null, arguments,
            new Dictionary<string, object?>(), CancellationToken.None);

        var intent = mutations.Intent!;
        intent.Table.Should().Be("archive.orders", "a bare 'orders' is ambiguous across the two schemas");
        model.TryGetTableFromClientName(intent.Table, out var resolved).Should().BeTrue();
        resolved!.TableSchema.Should().Be("archive");
        intent.PrimaryKey.Should().Equal(new object?[] { "eu", "7" },
            "archive.orders has a two-column key, so 'eu|7' is two key values");
    }

    private static DbTable Table(string schema, params string[] keyColumns)
    {
        var names = keyColumns.Concat(["status"]).ToArray();
        var columns = names.Select((name, i) => new ColumnDto
        {
            TableCatalog = "test", TableSchema = schema, TableName = "orders",
            ColumnName = name, GraphQlName = name, NormalizedName = name,
            ColumnRef = new ColumnRef("test", schema, "orders", name), DataType = "nvarchar(50)",
            IsPrimaryKey = keyColumns.Contains(name), OrdinalPosition = i + 1,
        }).ToArray();
        return new DbTable
        {
            DbName = "orders", GraphQlName = $"{schema}_orders", NormalizedName = $"{schema}_orders",
            TableSchema = schema, TableType = "BASE TABLE",
            ColumnLookup = columns.ToDictionary(column => column.DbName, StringComparer.OrdinalIgnoreCase),
            GraphQlLookup = columns.ToDictionary(column => column.GraphQlName, StringComparer.OrdinalIgnoreCase),
        };
    }

    private sealed class ModelOnlyExecutor(IDbModel model) : IQueryIntentExecutor
    {
        public Task<IDbModel> GetModelAsync(string? endpoint = null) => Task.FromResult(model);
        public Task<QueryIntentResult> ExecuteAsync(QueryIntent intent, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("a declared write tool reads no rows");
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
