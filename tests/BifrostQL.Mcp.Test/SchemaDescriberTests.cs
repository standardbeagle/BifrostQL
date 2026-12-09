using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Mcp.Test
{
    /// <summary>
    /// Unit tests for <see cref="SchemaDescriber"/> edge cases that the
    /// end-to-end fixture (which always has tables) cannot reach.
    /// </summary>
    public sealed class SchemaDescriberTests
    {
        [Fact]
        public void UnknownTableMessage_NoVisibleTables_ReturnsPromptStyleErrorWithoutThrowing()
        {
            // Arrange: no table is visible to this caller — an empty database, or a
            // schema in which policy denies the caller every table. Both collapse to the
            // same projection, which is the point: the message cannot distinguish them.
            var visible = Array.Empty<VisibleTable>();

            // Act
            var message = SchemaDescriber.UnknownTableMessage(visible, "orders");

            // Assert: prompt-style error, no did-you-mean suggestion, states
            // that no tables are available.
            message.Should().Contain("Unknown table 'orders'");
            message.Should().Contain("No tables are available");
            message.Should().NotContain("Did you mean");
        }

        [Fact]
        public void BuildTableDescription_CarriesTheTableAndColumnDescriptions_AndOmitsThemWhenUnset()
        {
            static ColumnDto Column(string name, int position, Dictionary<string, object?> metadata) => new()
            {
                ColumnName = name, GraphQlName = name, DataType = "nvarchar", OrdinalPosition = position,
                IsPrimaryKey = position == 1, Metadata = metadata,
            };
            var columns = new[]
            {
                Column("id", 1, new()),
                Column("order_date", 2, new()
                {
                    [MetadataKeys.Ui.Label] = "Order date",
                    [MetadataKeys.Ui.Description] = "When the customer placed the order",
                }),
                Column("total", 3, new() { [MetadataKeys.Ui.Description] = "Revenue in USD" }),
            };
            var table = new DbTable
            {
                DbName = "orders", GraphQlName = "orders", NormalizedName = "orders", TableSchema = "main",
                TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(c => c.DbName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
                Metadata = new Dictionary<string, object?> { [MetadataKeys.Ui.Description] = "One row per order" },
            };
            var model = new DbModel { Tables = [table], Metadata = new Dictionary<string, object?>() };
            var visible = SchemaReadVisibility.Project(model, new Dictionary<string, object?>());

            var payload = SchemaDescriber.BuildTableDescription(visible.Single(), visible);

            payload["description"]!.GetValue<string>().Should().Be("One row per order");
            var byName = payload["columns"]!.AsArray().ToDictionary(c => c!["name"]!.GetValue<string>());
            byName["order_date"]!["description"]!.GetValue<string>()
                .Should().Be("Order date — When the customer placed the order");
            byName["total"]!["description"]!.GetValue<string>().Should().Be("Revenue in USD");
            byName["id"]!.AsObject().ContainsKey("description").Should().BeFalse();
        }
    }
}
