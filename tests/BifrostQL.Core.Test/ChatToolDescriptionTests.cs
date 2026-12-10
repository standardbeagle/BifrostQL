using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// The <c>description</c> metadata key (and a column's <c>label</c>) reach the tool definitions
/// the chat model receives: a table's description joins the tool description, and a column's
/// <c>label — description</c> rides its property schema in the explore filters and the plan rows.
/// A hidden column's description never appears, and a column with neither key keeps a schema
/// with no description.
/// </summary>
public class ChatToolDescriptionTests
{
    private const string LineDescription = "One row per product on an order, line_total is the revenue";
    private const string TotalDescription = "Revenue for the line in USD";
    private const string SecretDescription = "Unit cost, never for the assistant";

    private static IDbModel Model() => DbModelTestFixture.Create()
        .WithTable("order_lines", t => t
            .WithSchema("main").WithPrimaryKey("id")
            .WithColumn("order_date", "datetime")
            .WithColumn("line_total", "decimal")
            .WithColumn("product", "nvarchar")
            .WithColumn("sku", "nvarchar")
            .WithColumn("unit_cost", "decimal")
            .WithMetadata(MetadataKeys.ChatConnector.Marker, "explore,plan")
            .WithMetadata(MetadataKeys.ChatConnector.PlanOperations, "insert")
            .WithMetadata(MetadataKeys.ChatConnector.ToolDescription, "Steer text.")
            .WithMetadata(MetadataKeys.Ui.Description, LineDescription)
            .WithColumnMetadata("order_date", MetadataKeys.Ui.Label, "Order date")
            .WithColumnMetadata("order_date", MetadataKeys.Ui.Description, "When the customer placed the order")
            .WithColumnMetadata("line_total", MetadataKeys.Ui.Description, TotalDescription)
            .WithColumnMetadata("product", MetadataKeys.Ui.Label, "Product name")
            .WithColumnMetadata("unit_cost", MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden)
            .WithColumnMetadata("unit_cost", MetadataKeys.Ui.Description, SecretDescription))
        .Build();

    private static IReadOnlyList<ChatToolDefinition> Tools(IDbModel model)
    {
        var reads = Substitute.For<IQueryIntentExecutor>();
        var registry = new ChatConnectorRegistry(new IChatConnector[]
        {
            new ExploreChatConnector(reads),
            new PlanChatConnector(reads, Substitute.For<IMutationIntentExecutor>(), new ChatPlanConfirmationRegistry()),
        });
        return registry.BuildToolSet(model).Definitions;
    }

    private static string? Description(JsonElement property) =>
        property.TryGetProperty("description", out var d) ? d.GetString() : null;

    [Fact]
    public void Explore_tool_carries_the_table_description_and_column_notes_before_the_steer_text()
    {
        var explore = Tools(Model()).Single(t => t.Name == "explore_order_lines");

        explore.Description.Should().EndWith(
            $"{LineDescription} Columns: order_date: Order date — When the customer placed the order; " +
            $"line_total: {TotalDescription}; product: Product name. Steer text.");
        explore.Description.Should().NotContain(SecretDescription, "a hidden column is on no tool surface");
    }

    [Fact]
    public void Explore_filter_properties_carry_label_dash_description()
    {
        var explore = Tools(Model()).Single(t => t.Name == "explore_order_lines");
        using var schema = JsonDocument.Parse(explore.InputSchemaJson);
        var filters = schema.RootElement.GetProperty("properties").GetProperty("filters").GetProperty("properties");

        Description(filters.GetProperty("order_date")).Should().Be("Order date — When the customer placed the order");
        Description(filters.GetProperty("line_total")).Should().Be(TotalDescription);
        Description(filters.GetProperty("product")).Should().Be("Product name");
        Description(filters.GetProperty("sku")).Should().BeNull("a column with neither key keeps its old schema");
        filters.TryGetProperty("unit_cost", out _).Should().BeFalse();
        explore.InputSchemaJson.Should().NotContain(SecretDescription);
    }

    [Fact]
    public void Aggregate_tool_carries_the_descriptions_and_its_filter_properties_label_dash_description()
    {
        var model = Model();
        var binding = ChatConnectorConfig.FromModel(model).Should().ContainSingle().Subject;
        var aggregate = new AggregateChatConnector(Substitute.For<IQueryIntentExecutor>())
            .GetToolDefinitions(model, binding).Should().ContainSingle().Subject;
        using var schema = JsonDocument.Parse(aggregate.InputSchemaJson);
        var filters = schema.RootElement.GetProperty("properties").GetProperty("filters").GetProperty("properties");

        aggregate.Name.Should().Be("aggregate_order_lines");
        aggregate.Description.Should().EndWith(
            $"{LineDescription} Columns: order_date: Order date — When the customer placed the order; " +
            $"line_total: {TotalDescription}; product: Product name. Steer text.");
        Description(filters.GetProperty("order_date")).Should().Be("Order date — When the customer placed the order");
        Description(filters.GetProperty("line_total")).Should().Be(TotalDescription);
        aggregate.InputSchemaJson.Should().NotContain(SecretDescription).And.NotContain("unit_cost");
    }

    [Fact]
    public void Plan_rows_carry_column_descriptions_and_the_tool_the_table_description()
    {
        var insert = Tools(Model()).Single(t => t.Name.StartsWith("plan_insert_", StringComparison.Ordinal));
        using var schema = JsonDocument.Parse(insert.InputSchemaJson);
        var row = schema.RootElement.GetProperty("properties").GetProperty("rows")
            .GetProperty("items").GetProperty("properties");

        Description(row.GetProperty("line_total")).Should().Be(TotalDescription);
        Description(row.GetProperty("order_date")).Should().Be("Order date — When the customer placed the order");
        insert.Description.Should().EndWith($"{LineDescription} Steer text.");
        insert.InputSchemaJson.Should().NotContain(SecretDescription);
    }

    [Fact]
    public void A_model_without_descriptions_keeps_the_tool_text_it_had()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("order_lines", t => t
                .WithSchema("main").WithPrimaryKey("id")
                .WithColumn("line_total", "decimal")
                .WithMetadata(MetadataKeys.ChatConnector.Marker, MetadataKeys.ChatConnector.TypeExplore))
            .Build();

        var explore = Tools(model).Single();

        explore.Description.Should().Be(
            "Call this when the user asks about order_lines (table main.order_lines). Runs a read-only query " +
            "and returns matching rows as JSON; supports per-column filters, sorting, limit/offset paging, " +
            "and a columns projection.");
        explore.InputSchemaJson.Should().NotContain("\"description\"");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_blank_description_fails_model_load(bool onColumn)
    {
        var model = DbModelTestFixture.Create()
            .WithTable("order_lines", t =>
            {
                t.WithSchema("main").WithPrimaryKey("id").WithColumn("line_total", "decimal");
                if (onColumn) t.WithColumnMetadata("line_total", MetadataKeys.Ui.Description, "  ");
                else t.WithMetadata(MetadataKeys.Ui.Description, "");
            })
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<ModelConfigValidationException>()
            .WithMessage(onColumn
                ? "*main.order_lines.line_total [description]: 'description' is set but empty*"
                : "*main.order_lines [description]: 'description' is set but empty*");
    }

    [Fact]
    public void A_set_description_passes_model_load()
    {
        var act = () => ModelConfigValidator.Validate(Model());
        act.Should().NotThrow();
    }
}
