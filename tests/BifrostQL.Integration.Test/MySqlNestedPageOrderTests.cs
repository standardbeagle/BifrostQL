using System.Text.Json;
using BifrostQL.Integration.Test.FullIntegration;
using BifrostQL.MySql;
using FluentAssertions;
using GraphQL.SystemTextJson;

namespace BifrostQL.Integration.Test;

/// <summary>
/// A nested paged collection comes back in its sort order. Each parent's window is numbered
/// by <c>ROW_NUMBER() OVER (PARTITION BY parent ORDER BY sort)</c> beside a
/// <c>COUNT(*) OVER (PARTITION BY parent)</c>, and the windowed statement has no ORDER BY of
/// its own. MySQL evaluates the COUNT window last, after a filesort on the parent alone, which
/// is not stable: a parent's rows came back the right rows, numbered right, out of order. The
/// reader now orders each parent's rows by their row number.
///
/// <para>Fixture: 22 parents and 21 children (the reply tree of the TangledGraph scenario,
/// where MySQL 8.4's plan reorders); several parents have two children, some none. A small
/// fixture (8 children) came back in order by luck, so the size is part of the repro.</para>
/// </summary>
[Collection("MySqlNestedPageOrder")]
public sealed class MySqlNestedPageOrderTests : FullIntegrationTestBase, IAsyncLifetime
{
    // child id → parent id; each child's seq is its id.
    private static readonly (int Id, int Parent)[] Children =
    [
        (1, 0), (2, 1), (3, 2), (4, 3), (5, 4), (6, 5), (7, 6), (8, 7), (9, 8), (10, 9), (11, 10),
        (12, 11), (13, 12), (14, 0), (15, 14), (16, 14), (17, 3), (18, 5), (19, 2), (20, 19), (21, 4),
    ];

    private TestDatabase? _db;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "nested_order");
        await base.InitializeAsync(new MySqlDbConnFactory(_db.ConnectionString), conn => ExecAsync(conn,
            "CREATE TABLE parents (id INT PRIMARY KEY, name VARCHAR(50) NOT NULL)",
            """
            CREATE TABLE kids (id INT PRIMARY KEY, parent_id INT NOT NULL, seq INT NOT NULL,
                CONSTRAINT fk_kids_parents FOREIGN KEY (parent_id) REFERENCES parents(id))
            """), conn => ExecAsync(conn,
            "INSERT INTO parents VALUES " + string.Join(", ", Enumerable.Range(0, 22).Select(i => $"({i}, 'p{i}')")),
            "INSERT INTO kids VALUES " + string.Join(", ", Children.Select(c => $"({c.Id}, {c.Parent}, {c.Id})"))));
    }

    public async ValueTask DisposeAsync()
    {
        await base.CleanupAsync();
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Theory]
    [InlineData("sort: [seq_asc]", false, 0, -1)]
    [InlineData("sort: [seq_desc]", true, 0, -1)]
    [InlineData("sort: [seq_asc], limit: 5", false, 0, 5)]
    [InlineData("sort: [seq_desc], offset: 0, limit: 2", true, 0, 2)]
    public async Task EachParentsPage_IsInItsSortOrder(string arguments, bool descending, int offset, int limit)
    {
        Assert.SkipWhen(_db is null, "BIFROST_TEST_MYSQL not set");

        var result = await ExecuteQueryAsync(
            $"{{ parents(sort: [id_asc]) {{ data {{ id kids({arguments}) {{ total data {{ id }} }} }} }} }}");
        var json = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement;
        json.TryGetProperty("errors", out var errors).Should().BeFalse(errors.ToString());

        var pages = json.GetProperty("data").GetProperty("parents").GetProperty("data").EnumerateArray()
            .Select(p => p.GetProperty("kids"))
            .ToList();
        var expected = Enumerable.Range(0, 22).Select(parent =>
        {
            var kids = Children.Where(c => c.Parent == parent).Select(c => c.Id);
            kids = descending ? kids.OrderByDescending(i => i) : kids.OrderBy(i => i);
            return kids.Skip(offset).Take(limit < 0 ? int.MaxValue : limit).ToArray();
        }).ToList();
        expected.Should().Contain(k => k.Length == 2, "control: some parents have two children to order");

        JsonSerializer.Serialize(pages.Select(p => p.GetProperty("data").EnumerateArray().Select(o => o.GetProperty("id").GetInt32())))
            .Should().Be(JsonSerializer.Serialize(expected));
        pages.Select(p => p.GetProperty("total").GetInt32())
            .Should().Equal(Enumerable.Range(0, 22).Select(parent => Children.Count(c => c.Parent == parent)));
    }

    private static async Task ExecAsync(System.Data.Common.DbConnection conn, params string[] statements)
    {
        foreach (var sql in statements)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
    }
}
