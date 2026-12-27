using System.Globalization;
using BifrostQL.Integration.Test.Infrastructure;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A pivot label is a key of every row's <c>cells</c>, so it must not depend on the host's
/// culture. Labels were the pivot value's <c>ToString()</c>: a <c>timestamp</c> (and, on SQL
/// Server and MySQL, a <c>date</c>), which the driver hands back as a <see cref="DateTime"/>, came
/// out as <c>3/3/2026 10:15:00 AM</c> on an en-US host and <c>03.03.2026 10:15:00</c> on a de-DE
/// one, and a <c>numeric</c> as <c>1,50</c> under de-DE. A date column's label is now
/// <c>yyyy-MM-dd</c>, a timestamp's is ISO 8601, and a number's uses the invariant separator, on
/// every host. Npgsql reads a <c>date</c> as a <see cref="DateOnly"/>, which the cross-tab bound
/// in its wire form (an ISO string), so a date pivot failed outright with "operator does not
/// exist: date = text"; each value is now bound as the driver read it. The culture is set on the server's
/// request (middleware ahead of BifrostQL), where the label is written; a test thread's culture
/// does not reach a TestServer request.
/// </summary>
public sealed class PostgresPivotLabelCultureTests : IAsyncLifetime
{
    private PostgresGraphQlHost? _host;
    private CultureInfo _serverCulture = CultureInfo.InvariantCulture;

    public async ValueTask InitializeAsync()
    {
        if (PostgresGraphQlHost.Master is null) return;
        _host = await PostgresGraphQlHost.StartAsync(
            "pivot_label_culture",
            """
            CREATE TABLE fills (id INT PRIMARY KEY, region TEXT NOT NULL, trade_day DATE NOT NULL,
                traded_at TIMESTAMP NOT NULL, price NUMERIC(6,2) NOT NULL, qty INT NOT NULL);
            INSERT INTO fills VALUES
                (1, 'east', '2026-03-03', '2026-03-03 10:15:00', 1.50, 10),
                (2, 'east', '2026-03-04', '2026-03-04 16:00:00', 12.25, 20);
            """,
            Array.Empty<string>(),
            beforeBifrost: app => app.Use((context, next) =>
            {
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = _serverCulture;
                return next(context);
            }));
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null) await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public async Task A_date_pivot_column_labels_each_day_as_yyyy_MM_dd(string culture)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var cells = await CellsAsync(culture, "trade_day");
        cells.Should().Equal(new Dictionary<string, int> { ["2026-03-03"] = 10, ["2026-03-04"] = 20 });
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public async Task A_timestamp_pivot_column_labels_each_instant_in_iso_8601(string culture)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var cells = await CellsAsync(culture, "traded_at");
        cells.Should().Equal(new Dictionary<string, int>
        {
            ["2026-03-03T10:15:00.0000000"] = 10,
            ["2026-03-04T16:00:00.0000000"] = 20,
        });
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public async Task A_numeric_pivot_column_labels_use_the_invariant_separator(string culture)
    {
        Assert.SkipWhen(_host is null, PostgresGraphQlHost.SkipReason);
        var cells = await CellsAsync(culture, "price");
        cells.Should().Equal(new Dictionary<string, int> { ["1.50"] = 10, ["12.25"] = 20 });
    }

    private async Task<Dictionary<string, int>> CellsAsync(string culture, string pivotColumn)
    {
        _serverCulture = CultureInfo.GetCultureInfo(culture);
        using var reply = await _host!.PostAsync(
            $"{{ fillsPivot(rowKeys: [region], pivotColumn: {pivotColumn}, valueColumn: qty, aggregate: sum) }}");
        PostgresGraphQlHost.AssertNoErrors(reply);
        return reply.RootElement.GetProperty("data").GetProperty("fillsPivot").GetProperty("rows")[0]
            .GetProperty("cells").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetInt32());
    }
}
