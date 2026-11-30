using BifrostQL.Core.Forms;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Views;

namespace BifrostQL.Core.Test.Views;

/// <summary>
/// The row URLs the server-side HTML builders emit must address a composite-key row by every
/// key column, and must percent-encode table names and key values so a <c>/</c> or <c>?</c>
/// inside one cannot change the route. Regression: all three builders keyed rows by
/// <c>KeyColumns.FirstOrDefault()</c>, and the form action was not URL-encoded at all.
/// </summary>
public class RowKeyRouteTests
{
    // Composite key whose first column is shared by two rows, so a first-column URL
    // addresses the wrong row; a table name with a space; a key value with '/' and '?'.
    private static IDbModel Model() => DbModelTestFixture.Create()
        .WithTable("order lines", t => t
            .WithColumn("order_id", "nvarchar", isPrimaryKey: true)
            .WithColumn("line_no", "int", isPrimaryKey: true)
            .WithColumn("sku", "nvarchar"))
        .Build();

    private static readonly Dictionary<string, object?> Row = new()
    {
        ["order_id"] = "A/1?x",
        ["line_no"] = 2,
        ["sku"] = "widget",
    };

    private const string RowPath = "order%20lines/A%2F1%3Fx/2";

    [Fact]
    public void The_list_view_links_every_key_column_encoded()
    {
        var html = new ListViewBuilder(Model())
            .GenerateListView("order lines", new[] { (IReadOnlyDictionary<string, object?>)Row }, new PaginationInfo(1, 25, 1));

        Assert.Contains($"href=\"/bifrost/edit/{RowPath}\"", html);
        Assert.Contains($"href=\"/bifrost/delete/{RowPath}\"", html);
        Assert.DoesNotContain("/edit/order lines/", html);
    }

    [Fact]
    public void The_detail_view_links_every_key_column_encoded()
    {
        var html = new DetailViewBuilder(Model()).GenerateDetailView("order lines", Row);

        Assert.Contains($"href=\"/bifrost/edit/{RowPath}\"", html);
        Assert.Contains($"href=\"/bifrost/delete/{RowPath}\"", html);
    }

    [Theory]
    [InlineData(FormMode.Update, "update")]
    [InlineData(FormMode.Delete, "delete")]
    public void The_form_action_carries_every_key_column_encoded(FormMode mode, string verb)
    {
        var values = new Dictionary<string, string?> { ["order_id"] = "A/1?x", ["line_no"] = "2", ["sku"] = "widget" };

        var html = new BifrostFormBuilder(Model()).GenerateForm("order lines", mode, values);

        Assert.Contains($"action=\"/bifrost/form/order%20lines/{verb}/A%2F1%3Fx/2\"", html);
    }

    [Fact]
    public void A_partial_key_emits_no_row_link()
    {
        // A row missing one key column must not be addressed by the columns it has.
        var partial = new Dictionary<string, object?> { ["order_id"] = "A", ["sku"] = "widget" };

        var html = new DetailViewBuilder(Model()).GenerateDetailView("order lines", partial);

        Assert.DoesNotContain("/edit/", html);
        Assert.Contains("/list/order%20lines", html); // control: the action block still renders
    }
}
