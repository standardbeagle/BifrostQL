using System.Text;
using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.MySql;
using BifrostQL.Server;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MySqlConnector;

namespace BifrostQL.Integration.Test;

/// <summary>
/// MySQL's zero date (<c>0000-00-00</c>), which WordPress stores in a NOT NULL column for a draft
/// with no publication time, and a date with a zero month or day. No .NET date holds either, so
/// the driver refused the cell and every read of a page with one draft failed. Such a cell reads
/// as null, and filters, aggregates and retention treat it as no date.
/// </summary>
public sealed class MySqlZeroDateTests : IAsyncLifetime
{
    private const string SkipReason = "BIFROST_TEST_MYSQL environment variable not set";
    private const string Zero = "0000-00-00 00:00:00";

    private TestDatabase? _db;
    private IHost? _host;
    private HttpClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql)) return;
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "zero date");
        // One command, one session: the permissive mode is the one WordPress sets on its own connection.
        await _db.ExecuteAsync($"""
            SET SESSION sql_mode='';
            CREATE TABLE posts (id INT PRIMARY KEY, title VARCHAR(50) NOT NULL, kind VARCHAR(20) NOT NULL DEFAULT 'post', lang VARCHAR(5) NOT NULL DEFAULT 'en',
                posted DATETIME NOT NULL DEFAULT '{Zero}', day DATE NOT NULL DEFAULT '0000-00-00',
                stamped TIMESTAMP NOT NULL DEFAULT '{Zero}', created DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP,
                INDEX (posted));
            INSERT INTO posts (id, title) VALUES (1, 'draft');
            INSERT INTO posts (id, title, posted, day, stamped) VALUES
                (2, 'older', '2026-01-02 03:04:05', '2026-01-02', '2026-01-02 03:04:05'),
                (3, 'newer', '2026-03-02 03:04:05', '2026-03-02', '2026-03-02 03:04:05');
            CREATE TABLE partials (id INT PRIMARY KEY, day DATE NULL, at DATETIME NULL);
            INSERT INTO partials VALUES (1, '2026-00-00', '2026-05-00 00:00:00'), (2, '2026-05-06', '2026-05-06 07:08:09');
            CREATE TABLE undeclared (id INT PRIMARY KEY, seen DATETIME NOT NULL);
            INSERT INTO undeclared VALUES (1, '{Zero}'), (2, '2026-01-02 03:04:05');
            CREATE TABLE sessions (id INT PRIMARY KEY, expires DATETIME NOT NULL DEFAULT '{Zero}');
            INSERT INTO sessions VALUES (1, '{Zero}'), (2, '2020-01-01 00:00:00');
            CREATE TABLE versioned (id INT PRIMARY KEY, title VARCHAR(50) NOT NULL, changed DATETIME NOT NULL DEFAULT '{Zero}');
            INSERT INTO versioned VALUES (1, 'draft', '{Zero}');
            CREATE TABLE versioned_ts (id INT PRIMARY KEY, title VARCHAR(50) NOT NULL, changed TIMESTAMP NOT NULL DEFAULT '{Zero}');
            INSERT INTO versioned_ts VALUES (1, 'draft', '{Zero}');
            {string.Join("\n", new[] { "date", "datetime", "timestamp" }.Select(type => $"""
                CREATE TABLE {type}_days (day {type} NOT NULL DEFAULT '{Zero}' PRIMARY KEY, label VARCHAR(20) NOT NULL);
                INSERT INTO {type}_days VALUES ('{Zero}', 'none'), ('2026-01-02', 'known');
                CREATE TABLE {type}_visits (id INT PRIMARY KEY, day {type} NOT NULL DEFAULT '{Zero}', FOREIGN KEY (day) REFERENCES {type}_days (day));
                INSERT INTO {type}_visits VALUES (1, '{Zero}'), (2, '2026-01-02');
                CREATE TABLE {type}_notes (id INT PRIMARY KEY, visit_id INT NOT NULL, FOREIGN KEY (visit_id) REFERENCES {type}_visits (id));
                INSERT INTO {type}_notes VALUES (11, 1), (12, 2);
                """))}
            SET SESSION sql_mode=DEFAULT;
            """);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Bifrost:DisableAuth"] = "true",
            ["Bifrost:Path"] = "/graphql",
            ["Bifrost:Metadata:0"] = $"{_db.Name}.sessions {{ ttl: 1d after expires }}",
            ["Bifrost:Metadata:1"] = $"{_db.Name}.versioned {{ concurrency-token: changed }}",
            ["Bifrost:Metadata:2"] = $"{_db.Name}.versioned_ts {{ concurrency-token: changed }}",
        }).Build();
        DbConnFactoryResolver.Register(BifrostDbProvider.MySql, cs => new MySqlDbConnFactory(cs));
        _host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddRouting();
                services.AddBifrostQL(o => o
                    .BindConfiguration(config.GetSection("Bifrost"))
                    .BindConnectionString(_db.ConnectionString)
                    .BindProvider("mysql"));
            });
            web.Configure(app => app.UseBifrostQL());
        }).StartAsync();
        _client = _host.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            _client.Dispose();
            await _host.StopAsync();
            _host.Dispose();
            MySqlConnection.ClearAllPools();
        }
        if (_db is not null) await _db.DisposeAsync();
    }

    [Fact]
    public async Task A_page_with_a_draft_reads_and_the_draft_has_no_date()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var rows = await RowsAsync("posts", "{ posts(sort: [id_asc]) { data { id posted day stamped } } }");

        rows.Should().HaveCount(3);
        foreach (var column in new[] { "posted", "day", "stamped" })
        {
            rows[0].GetProperty(column).ValueKind.Should().Be(JsonValueKind.Null, column);
            rows[1].GetProperty(column).GetString().Should().StartWith("2026-01-02", column);
        }
    }

    [Fact]
    public async Task A_date_with_a_zero_month_or_day_reads_as_no_date()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var rows = await RowsAsync("partials", "{ partials(sort: [id_asc]) { data { id day at } } }");

        rows[0].GetProperty("day").ValueKind.Should().Be(JsonValueKind.Null);
        rows[0].GetProperty("at").ValueKind.Should().Be(JsonValueKind.Null);
        rows[1].GetProperty("at").GetString().Should().StartWith("2026-05-06T07:08:09");
    }

    [Fact]
    public async Task Only_a_column_that_defaults_to_the_zero_date_loses_its_non_null_type()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var reply = await PostAsync("""{ __type(name: "posts") { fields { name type { kind } } } }""");

        var kinds = reply.RootElement.GetProperty("data").GetProperty("__type").GetProperty("fields").EnumerateArray()
            .ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("type").GetProperty("kind").GetString());
        kinds["posted"].Should().Be("SCALAR");
        kinds["day"].Should().Be("SCALAR");
        kinds["stamped"].Should().Be("SCALAR");
        kinds["created"].Should().Be("NON_NULL");
        kinds["title"].Should().Be("NON_NULL");
    }

    [Fact]
    public async Task A_zero_date_the_schema_does_not_declare_costs_its_own_row_not_the_page()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var reply = await PostAsync("{ undeclared(sort: [id_asc]) { data { id seen } } }");

        var rows = reply.RootElement.GetProperty("data").GetProperty("undeclared").GetProperty("data");
        rows[0].ValueKind.Should().Be(JsonValueKind.Null);
        rows[1].GetProperty("seen").GetString().Should().StartWith("2026-01-02");
        reply.RootElement.GetProperty("errors").GetArrayLength().Should().Be(1);
        reply.RootElement.GetProperty("errors")[0].GetProperty("path")[3].GetString().Should().Be("seen");

        // Asked for without that column, the row is there.
        (await RowsAsync("undeclared", "{ undeclared { data { id } } }")).Should().HaveCount(2);
    }

    [Theory]
    [InlineData("{ _eq: null }", "1")]
    [InlineData("{ _null: true }", "1")]
    [InlineData("{ _neq: null }", "2,3")]
    [InlineData("{ _null: false }", "2,3")]
    [InlineData("{ _lt: \"2026-02-01T00:00:00\" }", "2")]
    [InlineData("{ _neq: \"2026-07-01T00:00:00\" }", "2,3")]
    [InlineData("{ _gt: \"2026-02-01T00:00:00\" }", "3")]
    [InlineData("{ _nin: [] }", "1,2,3")]
    [InlineData("{ _in: [] }", "")]
    [InlineData("{ _nin: [\"2026-07-01T00:00:00\"] }", "2,3")]
    public async Task A_filter_agrees_with_what_the_row_reads(string filter, string expected)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        foreach (var column in new[] { "posted", "day", "stamped" })
            (await IdsAsync($"{{ posts(filter: {{ {column}: {filter} }}, sort: [id_asc]) {{ data {{ id }} }} }}"))
                .Should().Be(expected, column);
    }

    /// <summary>A null references nothing, and so does a zero date, though the parent table has a row with one.</summary>
    [Theory]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("timestamp")]
    public async Task A_zero_date_key_has_no_linked_rows(string type)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var days = await RowsAsync($"{type}_days", $$"""
            { {{type}}_days(sort: [label_asc]) { data { label {{type}}_visits { total data { id } } } } }
            """);

        days.Select(d => d.GetProperty($"{type}_visits")).Select(v => $"{v.GetProperty("total")}|{Ids(v.GetProperty("data").EnumerateArray())}")
            .Should().Equal("1|2", "0|");
    }

    [Theory]
    [InlineData("date")]
    [InlineData("datetime")]
    [InlineData("timestamp")]
    public async Task A_zero_date_reference_links_to_no_row(string type)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var visits = await RowsAsync($"{type}_visits", $$"""{ {{type}}_visits(sort: [id_asc]) { data { id {{type}}_days { label } } } }""");

        visits[0].GetProperty($"{type}_days").ValueKind.Should().Be(JsonValueKind.Null);
        visits[1].GetProperty($"{type}_days").GetProperty("label").GetString().Should().Be("known");
    }

    [Theory]
    [InlineData("date", "days", "visits", "id")]
    [InlineData("datetime", "days", "visits", "id")]
    [InlineData("timestamp", "days", "visits", "id")]
    [InlineData("date", "visits", "days", "label")]
    [InlineData("timestamp", "visits", "days", "label")]
    public async Task An_aggregate_over_a_link_counts_nothing_for_a_zero_date(string type, string table, string linked, string counted)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var rows = await RowsAsync($"{type}_{table}", $$"""
            { {{type}}_{{table}}(sort: [day_asc]) { data { day n: _agg(operation: Count, value: { {{type}}_{{linked}}: { column: {{counted}} } }) } } }
            """);

        rows.Select(r => r.GetProperty("n").GetInt32()).Should().Equal(0, 1);
    }

    /// <summary>An <c>or</c> renders the link as a membership test, and a filter alone as a join.</summary>
    [Theory]
    [InlineData("date", "{ date_days: { label: { _neq: \"x\" } } }")]
    [InlineData("timestamp", "{ timestamp_days: { label: { _neq: \"x\" } } }")]
    [InlineData("date", "{ or: [{ date_days: { label: { _neq: \"x\" } } }, { id: { _eq: 99 } }] }")]
    [InlineData("timestamp", "{ or: [{ timestamp_days: { label: { _neq: \"x\" } } }, { id: { _eq: 99 } }] }")]
    public async Task A_filter_over_a_link_finds_no_row_for_a_zero_date(string type, string filter)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        Ids(await RowsAsync($"{type}_visits", $$"""{ {{type}}_visits(filter: {{filter}}) { data { id } } }""")).Should().Be("2");
    }

    [Theory]
    [InlineData("date")]
    [InlineData("timestamp")]
    public async Task A_filter_over_two_links_finds_no_row_for_a_zero_date_on_the_second(string type)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        Ids(await RowsAsync($"{type}_notes", $$"""{ {{type}}_notes(filter: { {{type}}_visits: { {{type}}_days: { label: { _neq: "x" } } } }) { data { id } } }"""))
            .Should().Be("12");
    }

    private static string Ids(IEnumerable<JsonElement> rows)
        => string.Join(",", rows.Select(r => r.GetProperty("id").GetInt32()));

    [Theory]
    [InlineData("versioned")]
    [InlineData("versioned_ts")]
    public async Task A_zero_date_version_is_updated_by_the_null_it_reads_once(string table)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        NoErrors(await PostAsync($$"""mutation { {{table}}(update: { id: 1, title: "first", changed: null }) }"""));
        var stale = await PostAsync($$"""mutation { {{table}}(update: { id: 1, title: "stomp", changed: null }) }""");

        stale.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("CONFLICT");
        (await ScalarAsync($"SELECT title FROM {table} WHERE id = 1 AND YEAR(changed) > 2000")).Should().Be("first");
    }

    /// <summary>With the option the driver answers every date in a type of its own, and a zero date without an error.</summary>
    [Theory]
    [InlineData("")]
    [InlineData(";AllowZeroDateTime=True")]
    public async Task A_date_reads_the_same_whatever_the_connection_string_allows(string option)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        await using var connection = new MySqlDbConnFactory(_db!.ConnectionString + option).GetConnection();
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT posted, day, stamped FROM posts WHERE id < 3 UNION ALL SELECT at, day, NULL FROM partials WHERE id = 1";
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[3];
            DbCell.ReadRow(reader, row);
            rows.Add(row);
        }

        rows.Should().HaveCount(3);
        rows[0].Should().OnlyContain(cell => cell is DBNull);
        rows[1].Should().Equal(new DateTime(2026, 1, 2, 3, 4, 5), new DateTime(2026, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5));
        rows[2].Should().OnlyContain(cell => cell is DBNull);
    }

    [Fact]
    public async Task A_sort_puts_no_date_where_null_sorts()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        (await IdsAsync("{ posts(sort: [posted_asc]) { data { id } } }")).Should().Be("1,2,3");
        (await IdsAsync("{ posts(sort: [posted_desc]) { data { id } } }")).Should().Be("3,2,1");
    }

    [Fact]
    public async Task An_update_of_another_column_leaves_the_zero_date()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        NoErrors(await PostAsync("""mutation { posts(update: { id: 1, title: "edited" }) }"""));

        (await ScalarAsync("SELECT CONCAT(title, '|', CAST(posted AS CHAR), '|', CAST(stamped AS CHAR)) FROM posts WHERE id = 1"))
            .Should().Be($"edited|{Zero}|{Zero}");
    }

    [Fact]
    public async Task The_null_a_row_reads_is_refused_when_it_is_written_back()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var reply = await PostAsync("""mutation { posts(update: { id: 1, title: "edited", posted: null }) }""");

        reply.RootElement.GetProperty("errors")[0].GetProperty("message").GetString().Should().Contain("posted is required.");
        (await ScalarAsync("SELECT CONCAT(title, '|', CAST(posted AS CHAR)) FROM posts WHERE id = 1")).Should().Be($"draft|{Zero}");
    }

    /// <summary>
    /// In strict mode the server decides: with its binary log on (MySQL's own default, and CI's
    /// server) it stores the column's zero default, and with the log off (docker-compose.test.yml)
    /// it refuses the row with error 1292.
    /// </summary>
    [Fact]
    public async Task An_insert_that_leaves_the_column_out_is_the_servers_to_take_or_refuse_in_strict_mode()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        var answer = await PostAsync("""mutation { posts(insert: { id: 9, title: "new" }) }""");

        if ((await ScalarAsync("SELECT CAST(@@log_bin AS CHAR)")) == "1")
        {
            NoErrors(answer);
            (await ScalarAsync("SELECT CAST(posted AS CHAR) FROM posts WHERE id = 9")).Should().Be(Zero);
        }
        else
        {
            answer.RootElement.GetProperty("errors")[0].GetProperty("extensions").GetProperty("code").GetString().Should().Be("INVALID_VALUE");
            (await ScalarAsync("SELECT COUNT(*) FROM posts WHERE id = 9")).Should().Be("0");
        }
        NoErrors(await PostAsync("""
            mutation { posts(insert: { id: 10, title: "new", posted: "2026-01-02T00:00:00", day: "2026-01-02T00:00:00", stamped: "2026-01-02T00:00:00" }) }
            """));
    }

    [Theory]
    [InlineData("year")]
    [InlineData("month")]
    [InlineData("week")]
    public async Task A_date_grain_groups_the_zero_date_as_no_date(string grain)
    {
        Assert.SkipWhen(_host is null, SkipReason);

        // MAKEDATE(YEAR('0000-00-00'), 1) is 2000-01-01.
        foreach (var column in new[] { "posted", "day", "stamped" })
        {
            var groups = (await PostAsync($"{{ postsAggregate(groupByGrain: [{{ column: {column}, grain: {grain} }}]) {{ {column} _count }} }}"))
                .RootElement.GetProperty("data").GetProperty("postsAggregate").EnumerateArray().ToList();

            groups.Single(g => g.GetProperty(column).ValueKind == JsonValueKind.Null).GetProperty("_count").GetInt32().Should().Be(1);
            groups.Where(g => g.GetProperty(column).ValueKind != JsonValueKind.Null)
                .Should().OnlyContain(g => !g.GetProperty(column).GetString()!.StartsWith("2000"));
        }
    }

    [Fact]
    public async Task A_pivot_counts_the_zero_date_as_null_and_takes_no_minimum_from_it()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        foreach (var column in new[] { "posted", "stamped" })
        {
            var byDate = await PivotAsync($"rowKeys: [kind], pivotColumn: {column}, valueColumn: id, aggregate: count");
            byDate.GetProperty("columns").GetArrayLength().Should().Be(3);
            byDate.GetProperty("rows")[0].GetProperty("cells").GetProperty(byDate.GetProperty("nullColumn").GetString()!).GetInt32().Should().Be(1);

            var lowest = await PivotAsync($"rowKeys: [kind], pivotColumn: lang, valueColumn: {column}, aggregate: min");
            lowest.GetProperty("rows")[0].GetProperty("cells").EnumerateObject().First().Value.GetString().Should().StartWith("2026-01-02");

            var keyed = await PivotAsync($"rowKeys: [{column}], pivotColumn: kind, valueColumn: id, aggregate: count");
            keyed.GetProperty("rows").EnumerateArray().Count(r => r.GetProperty(column).ValueKind == JsonValueKind.Null).Should().Be(1);
            keyed.GetProperty("rows").GetArrayLength().Should().Be(3);
        }
    }

    [Fact]
    public async Task Retention_does_not_expire_a_row_with_no_date()
    {
        Assert.SkipWhen(_host is null, SkipReason);

        // A sweep covers the endpoints the host has loaded.
        NoErrors(await PostAsync("{ sessions { data { id } } }"));
        await _host!.Services.GetRequiredService<RetentionPurgeEngine>().PurgeEndpointsOnceAsync(CancellationToken.None);

        (await ScalarAsync("SELECT GROUP_CONCAT(id) FROM sessions")).Should().Be("1", "the expired row went, the row with no date stayed");
    }

    private async Task<JsonElement> PivotAsync(string arguments)
        => NoErrors(await PostAsync($"{{ postsPivot({arguments}) }}")).GetProperty("data").GetProperty("postsPivot");

    private async Task<string> IdsAsync(string query)
        => string.Join(",", (await RowsAsync("posts", query)).Select(r => r.GetProperty("id").GetInt32()));

    private async Task<List<JsonElement>> RowsAsync(string table, string query)
        => NoErrors(await PostAsync(query)).GetProperty("data").GetProperty(table).GetProperty("data").EnumerateArray().ToList();

    private static JsonElement NoErrors(JsonDocument reply)
    {
        reply.RootElement.TryGetProperty("errors", out _).Should().BeFalse(reply.RootElement.GetRawText());
        return reply.RootElement;
    }

    private async Task<JsonDocument> PostAsync(string query)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync("/graphql", content);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = new MySqlConnection(_db!.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}
