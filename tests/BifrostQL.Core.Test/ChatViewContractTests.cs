using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Chat;
using BifrostQL.Core.QueryModel.TestFixtures;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test;

/// <summary>
/// The client-tools contract in Core: <see cref="ChatViewSpec"/> refuses a view a client could
/// not render safely (unknown kind, a spec that is not an object, a malformed id), previews are
/// capped, and <see cref="ChatConnectorRegistry"/> asks an <see cref="IChatModelConnector"/> for
/// its model-scoped tools once per model, under the same name and uniqueness rules as per-table
/// tools.
/// </summary>
public class ChatViewContractTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static readonly JsonElement ChartSpec =
        Json("""{"kind":"bifrost.chart","version":2,"source":{"kind":"table","table":"orders"}}""");

    // ---- ChatViewSpec ----

    [Fact]
    public void Create_mints_a_fresh_well_formed_view_id_each_time()
    {
        var a = ChatViewSpec.Create(ChatViewKinds.Chart, "Revenue", ChartSpec);
        var b = ChatViewSpec.Create(ChatViewKinds.Chart, "Revenue", ChartSpec);

        a.ViewId.Should().MatchRegex("^v_[0-9a-f]{32}$");
        b.ViewId.Should().NotBe(a.ViewId);
        ChatViewSpec.IsViewId(a.ViewId).Should().BeTrue();
    }

    [Theory]
    [InlineData("grid")]
    [InlineData("chart")]
    [InlineData("pivot")]
    [InlineData("dashboard")]
    public void Every_known_kind_is_accepted(string kind)
    {
        ChatViewSpec.Create(kind, "T", ChartSpec).Kind.Should().Be(kind);
    }

    [Theory]
    [InlineData("sql")]
    [InlineData("Chart")]
    [InlineData("")]
    public void An_unknown_kind_is_refused(string kind)
    {
        var act = () => ChatViewSpec.Create(kind, "T", ChartSpec);
        act.Should().Throw<ArgumentException>().WithParameterName("kind");
    }

    [Theory]
    [InlineData("\"SELECT * FROM orders\"")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    public void A_spec_that_is_not_an_object_is_refused(string spec)
    {
        var act = () => ChatViewSpec.Create(ChatViewKinds.Grid, "T", Json(spec));
        act.Should().Throw<ArgumentException>().WithParameterName("spec");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_blank_title_is_refused(string title)
    {
        var act = () => ChatViewSpec.Create(ChatViewKinds.Grid, title, ChartSpec);
        act.Should().Throw<ArgumentException>().WithParameterName("title");
    }

    [Fact]
    public void A_title_longer_than_the_cap_is_refused_and_one_at_the_cap_is_kept()
    {
        ChatViewSpec.Create(ChatViewKinds.Grid, new string('t', ChatViewSpec.MaxTitleLength), ChartSpec)
            .Title.Should().HaveLength(ChatViewSpec.MaxTitleLength);
        var act = () => ChatViewSpec.Create(ChatViewKinds.Grid, new string('t', ChatViewSpec.MaxTitleLength + 1), ChartSpec);
        act.Should().Throw<ArgumentException>().WithParameterName("title");
    }

    [Theory]
    [InlineData("v_3F2A9C0D1E4B5A6978C0D1E2F3A4B5C6")]
    [InlineData("v_3f2a9c0d1e4b5a6978c0d1e2f3a4b5c")]
    [InlineData("x_3f2a9c0d1e4b5a6978c0d1e2f3a4b5c6")]
    [InlineData("v_3f2a9c0d1e4b5a6978c0d1e2f3a4b5cg")]
    public void A_malformed_view_id_is_refused(string viewId)
    {
        var act = () => new ChatViewSpec(viewId, ChatViewKinds.Grid, "T", ChartSpec);
        act.Should().Throw<ArgumentException>().WithParameterName("viewId");
        var pin = () => new ChatViewPinProposal(viewId, "Q2 review");
        pin.Should().Throw<ArgumentException>().WithParameterName("viewId");
    }

    [Fact]
    public void The_spec_outlives_the_document_it_came_from()
    {
        ChatViewSpec view;
        using (var doc = JsonDocument.Parse("""{"table":"orders"}"""))
            view = ChatViewSpec.Create(ChatViewKinds.Grid, "T", doc.RootElement);

        view.Spec.GetProperty("table").GetString().Should().Be("orders");
    }

    [Fact]
    public void A_preview_holds_at_most_twenty_rows_of_its_own_width()
    {
        IReadOnlyList<object?> Row(int i) => new object?[] { "p" + i, i };
        var columns = new[] { "product", "sum:total" };

        new ChatViewPreview(columns, Enumerable.Range(0, ChatViewPreview.MaxRows).Select(Row).ToList(), true)
            .Rows.Should().HaveCount(20);

        var tooMany = () => new ChatViewPreview(columns, Enumerable.Range(0, 21).Select(Row).ToList(), true);
        tooMany.Should().Throw<ArgumentException>().WithParameterName("rows");

        var ragged = () => new ChatViewPreview(columns, new[] { (IReadOnlyList<object?>)new object?[] { "p" } }, false);
        ragged.Should().Throw<ArgumentException>().WithParameterName("rows");

        var noColumns = () => new ChatViewPreview(Array.Empty<string>(), Array.Empty<IReadOnlyList<object?>>(), false);
        noColumns.Should().Throw<ArgumentException>().WithParameterName("columns");
    }

    [Fact]
    public void A_pin_proposal_needs_a_dashboard_name()
    {
        var viewId = ChatViewSpec.NewViewId();
        new ChatViewPinProposal(viewId, " Q2 review ", "Top").Dashboard.Should().Be("Q2 review");
        var act = () => new ChatViewPinProposal(viewId, "  ");
        act.Should().Throw<ArgumentException>().WithParameterName("dashboard");
    }

    [Fact]
    public void Every_show_tool_maps_to_a_known_kind_and_the_pin_tool_to_none()
    {
        ChatViewTools.KindByTool.Values.Should().BeEquivalentTo(ChatViewKinds.All);
        ChatViewTools.KindByTool.Should().NotContainKey(ChatViewTools.PinToDashboard);
    }

    // ---- IChatModelConnector in the registry ----

    private static IDbModel Model(params string[] exploreTables)
    {
        var fixture = DbModelTestFixture.Create()
            .WithTable("plain", t => t.WithSchema("dbo").WithPrimaryKey("Id"));
        foreach (var name in exploreTables)
            fixture.WithTable(name, t => t
                .WithSchema("dbo").WithPrimaryKey("Id")
                .WithColumn("Name", "nvarchar")
                .WithMetadata(MetadataKeys.ChatConnector.Marker, MetadataKeys.ChatConnector.TypeExplore));
        return fixture.Build();
    }

    private sealed class ViewConnector : IChatModelConnector
    {
        private readonly string[] _names;
        public ViewConnector(int priority, params string[] names) { Priority = priority; _names = names; }
        public int Priority { get; }
        public int ModelCalls;
        public int TableCalls;
        public IReadOnlyList<ChatConnectorBinding>? LastBindings;

        public IReadOnlyList<ChatToolDefinition> GetToolDefinitions(IDbModel model, ChatConnectorBinding binding)
        {
            TableCalls++;
            return Array.Empty<ChatToolDefinition>();
        }

        public IReadOnlyList<ChatToolDefinition> GetModelToolDefinitions(
            IDbModel model, IReadOnlyList<ChatConnectorBinding> bindings)
        {
            ModelCalls++;
            LastBindings = bindings;
            return _names.Select(n => new ChatToolDefinition(n, "Show.", """{"type":"object"}""")).ToList();
        }

        public Task<ChatToolResult> ExecuteAsync(string toolName, string inputJson, string? endpoint,
            IDictionary<string, object?> authContext, CancellationToken cancellationToken)
            => Task.FromResult(new ChatToolResult { TextPayload = toolName });
    }

    [Fact]
    public async Task Model_tools_are_asked_for_once_per_model_with_every_binding_and_dispatch_by_name()
    {
        var views = new ViewConnector(150, ChatViewTools.ShowGrid, ChatViewTools.ShowChart);
        var registry = new ChatConnectorRegistry(new IChatConnector[]
        {
            views, new ExploreChatConnector(NSubstitute.Substitute.For<BifrostQL.Core.Resolvers.IQueryIntentExecutor>()),
        });

        var tools = registry.BuildToolSet(Model("orders", "lines"));

        views.ModelCalls.Should().Be(1, "five view tools, not five per table");
        views.TableCalls.Should().Be(2, "the connector's per-table hook still runs per binding");
        views.LastBindings!.Select(b => b.Table.DbName).Should().Equal("orders", "lines");
        tools.Definitions.Select(d => d.Name).Should().Equal(
            "explore_orders", "explore_lines", ChatViewTools.ShowGrid, ChatViewTools.ShowChart);
        (await tools.ExecuteAsync(ChatViewTools.ShowChart, "{}", null, new Dictionary<string, object?>(), default))
            .TextPayload.Should().Be(ChatViewTools.ShowChart);
    }

    [Fact]
    public void Model_tools_are_asked_for_even_when_the_model_has_no_connector_tables()
    {
        var views = new ViewConnector(150);
        new ChatConnectorRegistry(new IChatConnector[] { views }).BuildToolSet(Model()).IsEmpty.Should().BeTrue();
        views.ModelCalls.Should().Be(1);
        views.LastBindings.Should().BeEmpty();
    }

    [Fact]
    public void A_model_tool_named_like_a_table_tool_fails_the_build_naming_both_connectors()
    {
        var registry = new ChatConnectorRegistry(new IChatConnector[]
        {
            new ExploreChatConnector(NSubstitute.Substitute.For<BifrostQL.Core.Resolvers.IQueryIntentExecutor>()),
            new ViewConnector(150, "explore_orders"),
        });

        var act = () => registry.BuildToolSet(Model("orders"));

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*'explore_orders'*'ExploreChatConnector' and 'ViewConnector'*");
    }

    [Fact]
    public void A_model_tool_with_an_invalid_name_fails_the_build()
    {
        var registry = new ChatConnectorRegistry(new IChatConnector[] { new ViewConnector(150, "show chart") });
        var act = () => registry.BuildToolSet(Model("orders"));
        act.Should().Throw<InvalidOperationException>().WithMessage("*'show chart'*ViewConnector*invalid name*");
    }
}
