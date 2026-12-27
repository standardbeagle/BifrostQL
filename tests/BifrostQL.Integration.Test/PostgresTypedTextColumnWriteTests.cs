using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;

namespace BifrostQL.Integration.Test;

/// <summary>
/// PostgreSQL columns whose GraphQL type is String but whose SQL type is not text (xml, the
/// geometric types, an enum in the default schema) are written with the client's text. Npgsql
/// binds a string as <c>text</c>, and PostgreSQL assigns a text parameter only to a text column,
/// so the parameter must be cast to the column's own type. Without the cast an insert or update
/// of an xml or point column failed with <c>DATABASE_ERROR</c> ("column is of type xml but
/// expression is of type text").
/// </summary>
public sealed class PostgresTypedTextColumnWriteTests : IAsyncLifetime
{
    private const string Ddl =
        """
        CREATE TYPE mood AS ENUM ('calm', 'café');
        CREATE TABLE exhibits (id INT PRIMARY KEY, doc XML NULL, spot POINT NULL, area BOX NULL, feeling mood NULL);
        INSERT INTO exhibits (id) VALUES (1);
        """;

    private PostgresGraphQlHost? _host;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync("typed_text_writes", Ddl, Array.Empty<string>());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Fact]
    public async Task Insert_writes_xml_point_box_and_enum_text()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(
            """mutation { exhibits(insert: { id: 2, doc: "<m n=\"☃\">x &amp; y</m>", spot: "(1.5,-2.25)", area: "(1,1),(0,0)", feeling: "café" }) }"""));

        var row = (await _host.RowsAsync("SELECT doc::text AS doc, spot::text AS spot, area::text AS area, feeling::text AS feeling FROM exhibits WHERE id = 2")).Single();
        row["doc"].Should().Be("<m n=\"☃\">x &amp; y</m>");
        row["spot"].Should().Be("(1.5,-2.25)");
        row["area"].Should().Be("(1,1),(0,0)");
        row["feeling"].Should().Be("café");
    }

    [Fact]
    public async Task Update_writes_xml_and_point_text()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(
            """mutation { exhibits(update: { id: 1, doc: "<a/>", spot: "(-180,90)" }) }"""));

        var row = (await _host.RowsAsync("SELECT doc::text AS doc, spot::text AS spot FROM exhibits WHERE id = 1")).Single();
        row["doc"].Should().Be("<a/>");
        row["spot"].Should().Be("(-180,90)");
    }

    [Fact]
    public async Task Writing_null_to_xml_and_point_stores_null()
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        PostgresGraphQlHost.AssertNoErrors(await _host!.PostAsync(
            """mutation { exhibits(insert: { id: 3, doc: null, spot: null }) }"""));
        (await _host.CountAsync("SELECT count(*) FROM exhibits WHERE id = 3 AND doc IS NULL AND spot IS NULL")).Should().Be(1);
    }
}
